// Screen input: a monitor or a window as video.
//   Wayland (KDE Plasma, GNOME, …): the desktop asks which screen or window to share (Platform/ScreenCast.cs),
//             and GStreamer reads the PipeWire stream it hands out. Pictures arrive only when the screen changes.
//   X11:      ffmpeg's x11grab reads the chosen monitor or window directly.
// Either way a child process writes the pictures to a pipe (FrameStream in Video.cs).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace AppToMic
{
    class ScreenNode : Node
    {
        public override string[] Needs { get { return new[] { "ffmpeg", "gstreamer" }; } }
        // APPTOMIC_SCREEN=x11 forces the X11 method (it sees only X11 apps when the desktop is Wayland)
        static bool UsePortal
        {
            get
            {
                if (Environment.GetEnvironmentVariable("APPTOMIC_SCREEN") == "x11") return false;
                return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
                    || Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland";
            }
        }

        const string PortalKey = "portal";

        readonly Param what, fps, maxH, cursor;
        Thread thread; volatile bool stop;
        volatile FrameStream live;
        readonly VideoFrame[] outPool = new VideoFrame[6]; int outNext;

        public ScreenNode()
        {
            HasInput = false; OutKind = PortKind.Video;
            what = Choice("Capture", Targets, "", "(click to pick a screen or window)");
            what.OnChanged = Restart;
            if (UsePortal) Button("Pick a screen or window…", () => { ScreenCast.ForgetChoice(); what.Key = PortalKey; what.Label = PortalLabel; Restart(); });
            fps = F("Frames per second", 1, 240, 30, "fps");
            maxH = Choice("Max size", () => new List<Option> { new Option("720", "720p"), new Option("1080", "1080p"), new Option("0", "Full size") }, "1080", "1080p");
            cursor = Toggle("Show mouse pointer", true);
            cursor.OnChanged = Restart;
        }

        const string PortalLabel = "Screen or window (your desktop asks which)";

        public override string SourceMeta { get { return "Screen: " + what.Label; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }

        // ---------------------------------------------------------------- what can be captured
        class Monitor { public string Name; public int W, H, X, Y; public bool Primary; }

        static List<Monitor> Monitors()
        {
            var list = new List<Monitor>();
            foreach (var line in (Sh.Run("xrandr", "--listmonitors") ?? "").Split('\n'))
            {
                // " 0: +*DP-1 2560/597x1440/336+0+0  DP-1"
                var m = Regex.Match(line, @"^\s*\d+:\s+\+(\*?)(\S+)\s+(\d+)/\d+x(\d+)/\d+\+(\d+)\+(\d+)");
                if (!m.Success) continue;
                list.Add(new Monitor { Primary = m.Groups[1].Value == "*", Name = m.Groups[2].Value, W = int.Parse(m.Groups[3].Value), H = int.Parse(m.Groups[4].Value), X = int.Parse(m.Groups[5].Value), Y = int.Parse(m.Groups[6].Value) });
            }
            return list;
        }

        class Win { public string Id, Class, Title; }

        static List<Win> Windows()
        {
            var list = new List<Win>();
            foreach (var line in (Sh.Run("wmctrl", "-lx") ?? "").Split('\n'))
            {
                // "0x03a00003  0 Navigator.firefox  hostname Title of the window"
                var m = Regex.Match(line, @"^(0x[0-9a-fA-F]+)\s+(-?\d+)\s+(\S+)\s+\S+\s*(.*)$");
                if (!m.Success || m.Groups[2].Value == "-1" && m.Groups[3].Value.StartsWith("plasmashell")) continue;
                list.Add(new Win { Id = m.Groups[1].Value, Class = m.Groups[3].Value, Title = m.Groups[4].Value.Trim() });
            }
            return list;
        }

        static List<Option> Targets()
        {
            var list = new List<Option>();
            if (OperatingSystem.IsMacOS())
            {   // macOS: whole screens (ffmpeg's AVFoundation input can't capture a single window)
                int n = 1;
                foreach (var d in Cameras.AvFoundation(true)) list.Add(new Option("mac:" + d.Path, "Screen " + n++ + " (" + d.Name + ")"));
                if (list.Count == 0) list.Add(new Option("mac:", "The main screen"));
                return list;
            }
            if (UsePortal) { list.Add(new Option(PortalKey, PortalLabel)); return list; }
            int i = 1;
            foreach (var s in Monitors())
                list.Add(new Option("screen:" + s.Name, "Screen " + i++ + " (" + s.W + "×" + s.H + (s.Primary ? ", main" : "") + ")"));
            if (list.Count == 0) list.Add(new Option("screen:", "The whole desktop"));
            foreach (var w in Windows().GroupBy(x => x.Class).Select(g => g.First()).OrderBy(x => x.Class))
            {
                string app = w.Class.Split('.').Last();
                string t = w.Title.Length > 50 ? w.Title.Substring(0, 50) + "…" : w.Title;
                list.Add(new Option("win:" + w.Class, "Window: " + app + " — " + t));
            }
            return list;
        }

        // ---------------------------------------------------------------- running
        public override void Start() { Restart(); }
        public override void Stop()
        {
            stop = true;
            var t = thread; thread = null;
            var l = live; if (l != null) l.Dispose();   // unblocks a read that's waiting for a picture
            lock (sendLock) held = null;
            if (t != null) t.Join(2500);
        }

        void Restart()
        {
            Stop();
            if (!Engine.Running) return;
            if (what.Key == "") { Error = UsePortal ? "Click \"Pick a screen or window…\"" : "Pick a screen or window"; return; }
            Error = null; stop = false;
            thread = new Thread(OperatingSystem.IsMacOS() ? (ThreadStart)RunMac : UsePortal ? RunPortal : RunX11) { IsBackground = true, Name = "screen" };
            thread.Start();
        }

        VideoFrame Buf(int w, int h)   // rotating output frames, so frames still being shown elsewhere aren't overwritten
        {
            var f = outPool[outNext];
            if (f == null || f.W != w || f.H != h) outPool[outNext] = f = new VideoFrame(w, h);
            outNext = (outNext + 1) % outPool.Length;
            return f;
        }

        void Pause(int ms) { for (int i = 0; i < ms / 50 && !stop; i++) Thread.Sleep(50); }

        // ---- sending pictures on, at most `fps` a second. A picture that comes too soon after the last one is
        // held back and sent when its time comes (unless a newer one replaces it), so the last change always arrives.
        readonly object sendLock = new object();
        readonly Stopwatch sendClock = Stopwatch.StartNew();
        readonly VideoFrame[] smallPool = new VideoFrame[4]; int smallNext;
        VideoFrame held; Timer holdTimer; long lastSent = -10000;
        int fpsCount; double shownFps; long fpsSince;
        const string sendNote = " (only when the screen changes)";

        void Send(VideoFrame f, bool limitRate)
        {
            lock (sendLock)
            {
                long now = sendClock.ElapsedMilliseconds;
                double gap = limitRate ? 850.0 / Math.Max(1, fps.Value) : 0;   // a little slack, so 60 fps passes a 60 Hz screen whole
                if (now - lastSent >= gap) { held = null; SendNow(f); return; }
                held = f;
                if (holdTimer == null) holdTimer = new Timer(_ => { lock (sendLock) { var h = held; held = null; if (h != null && !stop) SendNow(h); } });
                holdTimer.Change((long)Math.Max(1, gap - (now - lastSent)), Timeout.Infinite);
            }
        }

        void SendNow(VideoFrame f)   // inside sendLock
        {
            lastSent = sendClock.ElapsedMilliseconds;
            // Max size: shrink with the sharp scaler
            int limit = int.Parse(maxH.Key);
            if (limit > 0 && f.H > limit)
            {
                int w = Math.Max(2, (int)Math.Round(f.W * (limit / (double)f.H)) & ~1);
                var small = smallPool[smallNext];
                if (small == null || small.W != w || small.H != limit) smallPool[smallNext] = small = new VideoFrame(w, limit);
                smallNext = (smallNext + 1) % smallPool.Length;
                Frames.Place(f, small, "stretch");
                f = small;
            }
            EmitFrame(f, SourceMeta);
            fpsCount++;
            if (lastSent - fpsSince >= 1000) { shownFps = fpsCount * 1000.0 / (lastSent - fpsSince); fpsCount = 0; fpsSince = lastSent; }
            Info = f.W + "×" + f.H + " · " + shownFps.ToString("0") + " fps" + sendNote;
        }

        // Reads pictures from a started grabber until it ends (or, when the grabber itself sets the pace, until
        // the frame rate setting changes). Returns null when it should simply be started again, else what went
        // wrong. `got` = it delivered pictures.
        string Pump(FrameStream fs, int rate, bool grabberPaces, out bool got)
        {
            got = false;
            live = fs;
            try
            {
                if (!fs.ReadHeader())
                {
                    if (stop) return null;
                    return fs.ToolMissing ? fs.LastError : "Capture failed: " + (fs.LastError.Length > 0 ? fs.LastError : "no picture arrived");
                }
                Error = null;
                var changed = Stopwatch.StartNew(); int wanted = rate;
                while (!stop)
                {
                    var f = Enabled ? Buf(fs.W, fs.H) : null;
                    int r = fs.Next(f);
                    if (r == FrameStream.End) return stop || got ? null : "Capture failed: " + (fs.LastError.Length > 0 ? fs.LastError : "it stopped");
                    got = true;
                    if (grabberPaces)
                    {
                        // a new frame rate: restart the grabber once the slider has rested for a moment
                        int now = (int)Math.Round(Math.Max(1, fps.Value));
                        if (now != wanted) { wanted = now; changed.Restart(); }
                        if (wanted != rate && changed.ElapsedMilliseconds > 600) return null;
                    }
                    if (r == FrameStream.Same || f == null) continue;   // same picture: nothing to send (cameras and previews keep showing the last one)
                    Send(f, !grabberPaces);
                }
                return null;
            }
            finally { live = null; fs.Dispose(); }
        }

        // ---------------------------------------------------------------- X11
        void RunX11()
        {
            int failures = 0;
            while (!stop)
            {
                int rate = (int)Math.Round(Math.Max(1, fps.Value));
                string display = Environment.GetEnvironmentVariable("DISPLAY");
                if (string.IsNullOrEmpty(display)) { Error = "No display to capture"; return; }
                var a = new List<string> { "-v", "error", "-nostdin", "-f", "x11grab", "-framerate", rate.ToString(), "-draw_mouse", cursor.On ? "1" : "0" };
                if (what.Key.StartsWith("win:"))
                {
                    string cls = what.Key.Substring(4);
                    var w = Windows().FirstOrDefault(x => x.Class == cls) ?? Windows().FirstOrDefault(x => x.Class.EndsWith("." + cls, StringComparison.OrdinalIgnoreCase));
                    if (w == null) { Info = "Window not found or minimised"; Pause(1000); continue; }
                    a.AddRange(new[] { "-window_id", w.Id, "-i", display });
                }
                else
                {
                    var mons = Monitors();
                    var m = mons.FirstOrDefault(x => "screen:" + x.Name == what.Key) ?? mons.FirstOrDefault(x => x.Primary) ?? mons.FirstOrDefault();
                    if (m == null) a.AddRange(new[] { "-i", display });   // no xrandr: the whole desktop
                    else a.AddRange(new[] { "-video_size", m.W + "x" + m.H, "-i", display + "+" + m.X + "," + m.Y });
                }
                // every pixel's own colour is kept (4:4:4); ffmpeg turns RGB into YUV with the BT.601 numbers
                a.AddRange(new[] { "-fps_mode", "passthrough", "-pix_fmt", "yuv444p", "-strict", "-1", "-f", "yuv4mpegpipe", "-" });
                var fs = FrameStream.Start("ffmpeg", a);
                fs.Matrix = 601; fs.SkipSame = true;
                bool got;
                string problem = Pump(fs, rate, true, out got);
                if (stop) break;
                if (problem == null) { failures = 0; continue; }
                Error = problem;
                if (fs.ToolMissing) return;
                Pause(++failures > 5 ? 5000 : 1000);
            }
        }

        // ---------------------------------------------------------------- macOS
        // ffmpeg's AVFoundation input ("Capture screen N"). The first time, macOS asks to allow Audio Nodes under
        // System Settings → Privacy & Security → Screen & System Audio Recording.
        void RunMac()
        {
            int failures = 0;
            while (!stop)
            {
                int rate = (int)Math.Round(Math.Max(1, fps.Value));
                string index = what.Key.StartsWith("mac:") ? what.Key.Substring(4) : "";
                if (index.Length == 0)
                {
                    var first = Cameras.AvFoundation(true).FirstOrDefault();
                    if (first == null) { Error = "No screen to capture (is ffmpeg installed? brew install ffmpeg)"; return; }
                    index = first.Path;
                }
                var a = new List<string> { "-v", "error", "-nostdin", "-f", "avfoundation", "-capture_cursor", cursor.On ? "1" : "0",
                    "-framerate", rate.ToString(), "-i", index + ":none",
                    "-fps_mode", "passthrough", "-pix_fmt", "yuv444p", "-strict", "-1", "-f", "yuv4mpegpipe", "-" };
                var fs = FrameStream.Start("ffmpeg", a);
                fs.Matrix = 601;
                bool got;
                string problem = Pump(fs, rate, true, out got);
                if (stop) break;
                if (problem == null) { failures = 0; continue; }
                Error = fs.ToolMissing ? "ffmpeg isn't installed (brew install ffmpeg)" : problem + " (is Audio Nodes allowed to record the screen? System Settings → Privacy & Security)";
                if (fs.ToolMissing) return;
                Pause(++failures > 5 ? 5000 : 1000);
            }
        }

        // ---------------------------------------------------------------- Wayland
        const string GstHint = "Screen capture on Wayland needs GStreamer with its PipeWire plugin (installed by itself; if that failed, the reason is shown here)";

        void RunPortal()
        {
            ScreenCast cast = null;
            try
            {
                int failures = 0;
                while (!stop)
                {
                    if (cast == null)
                    {
                        Info = "Choose what to share in your desktop's dialog…";
                        string why; bool cancelled;
                        cast = ScreenCast.Open(cursor.On, () => stop, out why, out cancelled);
                        if (cast == null)
                        {
                            if (stop) break;
                            Error = why; Info = null;
                            return;   // don't keep popping the dialog up; "Pick a screen or window…" tries again
                        }
                        Info = "Starting…";
                    }
                    int rate = (int)Math.Round(Math.Max(1, fps.Value));
                    var a = new List<string> { "-q", "pipewiresrc", "path=" + cast.Node, "do-timestamp=true", "!" };
                    string chain = Environment.GetEnvironmentVariable("APPTOMIC_GST")   // for trying other pipelines
                        // every pixel keeps its own colour (4:4:4); y4menc refuses that unless both colour hints are given
                        ?? "videoconvert ! video/x-raw,format=Y444,colorimetry=bt709,chroma-site=jpeg ! y4menc";
                    a.AddRange(chain.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
                    a.AddRange(new[] { "!", "fdsink", "fd=1" });
                    var fs = FrameStream.Start("gst-launch-1.0", a);
                    fs.Matrix = 709; fs.SkipSame = true;
                    bool got;
                    string problem = Pump(fs, rate, false, out got);
                    if (stop) break;
                    if (fs.ToolMissing || (problem != null && problem.Contains("no element"))) { Error = GstHint; return; }
                    if (cast.Closed) { Error = "Screen sharing was stopped. Use \"Pick a screen or window…\" to share again."; return; }
                    if (got) { failures = 0; continue; }       // e.g. the shared window changed size: read on with a fresh reader
                    if (problem != null) Error = problem;
                    if (++failures >= 3) { ScreenCast.ForgetChoice(); return; }
                    Pause(1000);
                }
            }
            finally { if (cast != null) cast.Dispose(); }
        }
    }
}
