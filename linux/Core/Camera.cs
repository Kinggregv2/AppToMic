// Camera input: any camera Linux knows (V4L2: USB webcams, built-in cameras, phones acting as a webcam,
// other programs' virtual cameras), read by an ffmpeg child process.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AppToMic
{
    static class Cameras
    {
        public class Device { public string Name, Path; }

        // /sys/class/video4linux/videoN: "name" is the camera's name; a camera often has a second node for
        // metadata only (index 1), which is skipped.
        // macOS: what ffmpeg's AVFoundation input sees: cameras, and "Capture screen N" for each screen.
        // Path = its number there.
        public static List<Device> AvFoundation(bool screens)
        {
            var list = new List<Device>();
            string text = Sh.RunErr("ffmpeg", "-hide_banner", "-f", "avfoundation", "-list_devices", "true", "-i", "") ?? "";
            bool video = false;
            foreach (var line in text.Split('\n'))
            {
                if (line.Contains("AVFoundation video devices")) { video = true; continue; }
                if (line.Contains("AVFoundation audio devices")) { video = false; continue; }
                var m = Regex.Match(line, @"\]\s*\[(\d+)\]\s*(.+?)\s*$");
                if (!video || !m.Success) continue;
                bool screen = m.Groups[2].Value.StartsWith("Capture screen", StringComparison.OrdinalIgnoreCase);
                if (screen == screens) list.Add(new Device { Name = m.Groups[2].Value, Path = m.Groups[1].Value });
            }
            return list;
        }

        public static List<Device> List()
        {
            if (OperatingSystem.IsMacOS()) return AvFoundation(false);
            var list = new List<Device>();
            try
            {
                foreach (var d in Directory.GetDirectories("/sys/class/video4linux", "video*").OrderBy(x => x.Length).ThenBy(x => x))
                {
                    string name = "", index = "0";
                    try { name = File.ReadAllText(System.IO.Path.Combine(d, "name")).Trim(); } catch { }
                    try { index = File.ReadAllText(System.IO.Path.Combine(d, "index")).Trim(); } catch { }
                    if (index != "0") continue;
                    string dev = "/dev/" + System.IO.Path.GetFileName(d);
                    if (name.Length == 0) name = dev;
                    if (list.Any(x => x.Name == name)) name += " (" + System.IO.Path.GetFileName(d) + ")";
                    list.Add(new Device { Name = name, Path = dev });
                }
            }
            catch { }
            return list;
        }

        public class Mode { public string Format; public bool Compressed; public int W, H; }

        // the picture sizes a camera offers, from "ffmpeg -f v4l2 -list_formats all"
        public static List<Mode> Modes(string device)
        {
            var modes = new List<Mode>();
            if (OperatingSystem.IsMacOS()) return modes;   // AVFoundation picks the camera's mode itself
            string text = Sh.RunErr("ffmpeg", "-hide_banner", "-f", "v4l2", "-list_formats", "all", "-i", device) ?? "";
            foreach (var line in text.Split('\n'))
            {
                var m = Regex.Match(line, @"(Compressed|Raw)\s*:\s*(\S+)\s*:.*:\s*((?:\d+x\d+\s*)+)$");
                if (!m.Success) continue;
                foreach (Match s in Regex.Matches(m.Groups[3].Value, @"(\d+)x(\d+)"))
                    modes.Add(new Mode { Compressed = m.Groups[1].Value == "Compressed", Format = m.Groups[2].Value, W = int.Parse(s.Groups[1].Value), H = int.Parse(s.Groups[2].Value) });
            }
            return modes;
        }
    }

    // ================================================================== camera input
    class CameraNode : Node
    {
        public override string[] Needs { get { return new[] { "ffmpeg" }; } }
        readonly Param cam, quality, mirror;
        Thread thread; volatile bool stop;
        volatile FrameStream live;
        readonly VideoFrame[] pool = new VideoFrame[4]; int next;

        public CameraNode()
        {
            HasInput = false; OutKind = PortKind.Video;
            cam = Choice("Camera", CameraList, "", "(click to pick a camera)");
            cam.OnChanged = Restart;
            quality = Choice("Quality", () => new List<Option> {
                new Option("0", "Best the camera has"), new Option("2160", "Up to 4K"), new Option("1080", "Up to 1080p"),
                new Option("720", "Up to 720p"), new Option("480", "Up to 480p") }, "1080", "Up to 1080p");
            quality.OnChanged = Restart;
            mirror = Toggle("Mirror (flip left/right)", false);
        }

        public override string SourceMeta { get { return "Camera: " + cam.Label; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        static List<Option> CameraList()
        {
            var o = Cameras.List().Select(d => new Option(d.Name, d.Name)).ToList();
            if (o.Count == 0) o.Add(new Option("", "(no camera found: plug one in)"));
            return o;
        }

        public override void Start() { Restart(); }
        public override void Stop()
        {
            stop = true;
            var t = thread; thread = null;
            var l = live; if (l != null) l.Dispose();   // unblocks a read that's waiting for the camera
            if (t != null) t.Join(2000);
        }

        void Restart()
        {
            Stop();
            if (!Engine.Running) return;
            if (cam.Key == "") { Error = "Pick a camera"; return; }
            Error = null; Info = "Opening the camera…"; stop = false;
            thread = new Thread(Run) { IsBackground = true, Name = "camera" };
            thread.Start();
        }

        void Run()
        {
            while (!stop)
            {
                string problem = RunOnce();
                if (stop) break;
                Error = problem;
                for (int i = 0; i < 30 && !stop; i++) Thread.Sleep(100);   // unplugged or busy: try again in 3 s
            }
        }

        // opens the camera and reads until stopped; returns why it stopped
        string RunOnce()
        {
            FrameStream fs = null;
            try
            {
                var devs = Cameras.List();
                // layouts made on Windows hold Windows' device address as the key: fall back to the name
                var dev = devs.FirstOrDefault(d => d.Name == cam.Key) ?? devs.FirstOrDefault(d => d.Name == cam.Label);
                if (dev == null) return "Camera not connected: " + cam.Label;

                // the camera's own mode: biggest picture within the quality limit; MJPEG first, because cameras
                // only reach full speed at big sizes with it
                int limit = int.Parse(quality.Key);
                var best = Cameras.Modes(dev.Path).Where(m => limit <= 0 || m.H <= limit)
                    .OrderByDescending(m => (long)m.W * m.H).ThenByDescending(m => m.Compressed).FirstOrDefault();

                var a = new List<string> { "-v", "error", "-nostdin", "-fflags", "nobuffer" };
                if (OperatingSystem.IsMacOS())
                {   // AVFoundation: camera number N, no sound; 30 fps (its default 29.97 is refused by most Mac cameras)
                    a.AddRange(new[] { "-f", "avfoundation", "-framerate", "30" });
                    if (limit > 0) a.AddRange(new[] { "-video_size", (limit >= 1080 ? "1920x1080" : limit >= 720 ? "1280x720" : "640x480") });
                    a.AddRange(new[] { "-i", dev.Path + ":none" });
                }
                else
                {
                    a.AddRange(new[] { "-f", "v4l2" });
                    if (best != null) a.AddRange(new[] { "-input_format", best.Format, "-video_size", best.W + "x" + best.H });
                    a.AddRange(new[] { "-i", dev.Path });
                }
                a.AddRange(new[] { "-an", "-fps_mode", "passthrough", "-pix_fmt", "yuv420p", "-f", "yuv4mpegpipe", "-" });
                fs = FrameStream.Start("ffmpeg", a); live = fs;
                if (!fs.ReadHeader())
                {
                    if (stop) return null;
                    if (fs.ToolMissing) return "ffmpeg isn't installed";
                    string why = fs.LastError;
                    if (why.IndexOf("busy", StringComparison.OrdinalIgnoreCase) >= 0) return "Can't open the camera (in use by another app)";
                    if (why.IndexOf("ermission", StringComparison.Ordinal) >= 0) return "No permission for the camera (add yourself to the \"video\" group)";
                    return "Camera: " + (why.Length > 0 ? why : "can't open it");
                }

                Error = null;
                var clock = System.Diagnostics.Stopwatch.StartNew(); int count = 0; double fpsShown = 0;
                while (!stop)
                {
                    VideoFrame f = null;
                    if (Enabled)
                    {
                        f = pool[next];
                        if (f == null || f.W != fs.W || f.H != fs.H) pool[next] = f = new VideoFrame(fs.W, fs.H);
                        next = (next + 1) % pool.Length;
                    }
                    if (fs.Next(f) == FrameStream.End) return stop ? null : "The camera stopped (unplugged?)";
                    if (f == null) continue;
                    if (mirror.On) Frames.FlipH(f);
                    EmitFrame(f, SourceMeta);
                    count++;
                    if (clock.ElapsedMilliseconds >= 1000) { fpsShown = count * 1000.0 / clock.ElapsedMilliseconds; count = 0; clock.Restart(); }
                    Info = fs.W + "×" + fs.H + " · " + fpsShown.ToString("0") + " fps";
                }
                return null;
            }
            catch (Exception e) { return stop ? null : "Camera: " + e.Message.Trim(); }
            finally { live = null; if (fs != null) fs.Dispose(); }
        }
    }
}
