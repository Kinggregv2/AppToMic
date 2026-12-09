// Entry point. "--selftest" exercises the audio backend without opening a window.
using System;
using System.Linq;
using System.Threading;

namespace AppToMic
{
    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            AppPaths.AddToolFolders();
            if (args.Contains("--selftest")) return SelfTest.Run(args);
            if (args.Contains("--videotest")) return VideoTest.Run(args);
            int mg = Array.IndexOf(args, "--makegraph");   // testing aid: write a layout with the listed node types
            if (mg >= 0 && mg + 2 < args.Length)
            {
                var g = new Graph(); int i = 0; Node prev = null;
                foreach (var type in args[mg + 2].Split(','))
                {
                    var n = NodeTypes.Create(type); n.X = 30 + (i % 4) * 290; n.Y = 30 + (i / 4) * 230; i++;
                    g.Add(n);
                    if (prev != null) g.Connect(prev, n);   // refused when the kinds don't match
                    prev = n;
                }
                g.Save(args[mg + 1]);
                return 0;
            }
            int s = Array.IndexOf(args, "--screenshot");
            if (s >= 0 && s + 1 < args.Length) App.ScreenshotPath = args[s + 1];
            int pg = Array.IndexOf(args, "--page");
            if (pg >= 0 && pg + 1 < args.Length) App.ScreenshotPage = args[pg + 1];
            return Avalonia.ClassicDesktopStyleApplicationLifetimeExtensions.StartWithClassicDesktopLifetime(App.Build(), args);
        }
    }

    // "--videotest [file-or-address] [--screen] [--youtube link]": exercises the video nodes without a window.
    class ProbeNode : Node
    {
        public int Frames; public volatile VideoFrame Last;
        public ProbeNode() { InKind = PortKind.Video; HasOutput = false; }
        public override bool BypassWhenOff { get { return false; } }
        public override void Process(float[] input, float[] output) { Array.Clear(output, 0, output.Length); }
        public override void OnFrame(VideoFrame f, string meta) { Frames++; Last = f; }
    }

    static class VideoTest
    {
        static void Say(string s) { Console.WriteLine(s); }
        static string Px(VideoFrame f, int x, int y) { int i = (y * f.W + x) * 4; return "R" + f.Px[i + 2] + " G" + f.Px[i + 1] + " B" + f.Px[i]; }
        static Param P(Node n, string name) { return n.Params.First(p => p.Name == name); }
        static string State(Node n) { return n.Error != null ? "ERROR: " + n.Error : "ok  [" + n.Status + "]"; }

        public static int Run(string[] args)
        {
            // 1. colours: a plain 0x336699 picture through ffmpeg and back must come out as R51 G102 B153
            foreach (var fmt in new[] { "yuv444p", "yuv420p" })
            {
                var fs = FrameStream.Start("ffmpeg", new[] { "-v", "error", "-nostdin", "-f", "lavfi", "-i", "color=c=0x336699:size=64x48:rate=5", "-frames:v", "2", "-pix_fmt", fmt, "-strict", "-1", "-f", "yuv4mpegpipe", "-" });
                fs.Matrix = 601;
                if (!fs.ReadHeader()) { Say("colour test: FAILED to start (" + fs.LastError + ")"); return 1; }
                var f = new VideoFrame(fs.W, fs.H);
                int r = fs.Next(f);
                Say("colour test " + fmt + ": " + fs.W + "x" + fs.H + " @" + fs.Fps + "  pixel " + Px(f, 10, 10) + "  (want R51 G102 B153)" + (r == FrameStream.New ? "" : "  NO FRAME"));
                fs.Dispose();
            }

            int vi = Array.IndexOf(args, "--videotest");
            string media = vi + 1 < args.Length && !args[vi + 1].StartsWith("--") ? args[vi + 1] : null;
            var g = new Graph();
            var engine = new Engine();
            Node file = null, yt = null, screen = null; ProbeNode pFile = null, pSmall = null, pYt = null, pScreen = null;
            Node resize = null, crop = null, cam = null, vcam = null;
            if (media != null)
            {
                file = NodeTypes.Create("videofile"); P(file, "File").Key = media; P(file, "Loop").On = false;
                resize = NodeTypes.Create("resize"); crop = NodeTypes.Create("crop"); P(crop, "Left").Value = 25;
                vcam = NodeTypes.Create("vcam");
                pFile = new ProbeNode(); pSmall = new ProbeNode();
                foreach (var n in new[] { file, resize, crop, vcam, pFile, pSmall }) g.Add(n);
                g.Connect(file, pFile); g.Connect(file, resize); g.Connect(resize, crop); g.Connect(crop, pSmall); g.Connect(crop, vcam);
                var outp = NodeTypes.Create("out"); g.Add(outp); g.Connect(file, outp, 0, 1);   // the file's sound → virtual mic
            }
            int yi = Array.IndexOf(args, "--youtube");
            if (yi >= 0 && yi + 1 < args.Length)
            {
                yt = NodeTypes.Create("youtube"); P(yt, "Link").Key = args[yi + 1]; P(yt, "Quality").Key = "360";
                pYt = new ProbeNode(); g.Add(yt); g.Add(pYt); g.Connect(yt, pYt);
            }
            if (args.Contains("--screen"))
            {
                screen = NodeTypes.Create("screen");
                var targets = P(screen, "Capture").Options();
                foreach (var o in targets) Say("  screen target: " + o.Key + "  |  " + o.Label);
                if (targets.Count > 0) { P(screen, "Capture").Key = targets[0].Key; P(screen, "Capture").Label = targets[0].Label; }
                pScreen = new ProbeNode(); g.Add(screen); g.Add(pScreen); g.Connect(screen, pScreen);
            }
            cam = NodeTypes.Create("camera");
            foreach (var o in P(cam, "Camera").Options()) Say("  camera: " + o.Key + "  |  " + o.Label);
            foreach (var d in VirtualCamNode.Devices()) Say("  virtual camera device: " + d.Key + "  |  " + d.Value);

            foreach (var n in g.Nodes) n.Loaded();
            engine.Start(g);
            CaptureWorker cap = null;
            if (media != null) { cap = new CaptureWorker(0, Audio.CableSource); cap.Start(); }
            int secs = 6; int hi = Array.IndexOf(args, "--hold"); if (hi >= 0 && hi + 1 < args.Length) secs = int.Parse(args[hi + 1]);
            double peak = 0; var buf = new float[Engine.BLOCK * 2];
            for (int t = 0; t < secs * 10; t++)
            {
                Thread.Sleep(100);
                if (cap != null) { int n; while ((n = cap.Ring.Read(buf, Engine.BLOCK)) > 0) for (int k = 0; k < n * 2; k++) peak = Math.Max(peak, Math.Abs(buf[k])); }
                if (t % 10 == 9)
                    Say("t=" + (t + 1) / 10 + "s" + (pFile != null ? "  file frames " + pFile.Frames + ", resized+cropped " + pSmall.Frames : "") +
                        (pYt != null ? "  youtube frames " + pYt.Frames : "") + (pScreen != null ? "  screen frames " + pScreen.Frames : ""));
            }
            if (file != null)
            {
                Say("video file:  " + State(file) + "   frames " + pFile.Frames + (pFile.Last != null ? "  " + pFile.Last.W + "x" + pFile.Last.H + "  centre " + Px(pFile.Last, pFile.Last.W / 2, pFile.Last.H / 2) : ""));
                Say("resize:      " + State(resize));
                Say("crop:        " + State(crop) + (pSmall.Last != null ? "   out " + pSmall.Last.W + "x" + pSmall.Last.H : ""));
                Say("virtual cam: " + State(vcam));
                Say("its sound through the virtual mic: peak " + peak.ToString("F4") + (peak > 0.01 ? "  OK" : "  NOTHING HEARD"));
            }
            if (yt != null) Say("youtube:     " + State(yt) + "   frames " + pYt.Frames + (pYt.Last != null ? "  " + pYt.Last.W + "x" + pYt.Last.H : ""));
            if (screen != null) Say("screen:      " + State(screen) + "   frames " + pScreen.Frames + (pScreen.Last != null ? "  " + pScreen.Last.W + "x" + pScreen.Last.H + "  centre " + Px(pScreen.Last, pScreen.Last.W / 2, pScreen.Last.H / 2) : ""));
            if (cap != null) cap.Stop();
            engine.Stop();
            return 0;
        }
    }

    static class SelfTest
    {
        static void Say(string s) { Console.WriteLine(s); }

        public static int Run(string[] args)
        {
            Say("system: " + System.Runtime.InteropServices.RuntimeInformation.OSDescription + "  " + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture);
            if (OperatingSystem.IsMacOS())
            {
                Say("app capture available (macOS 14.4+): " + Audio.CanCaptureApps);
                foreach (var c in Audio.CablePairs()) Say("  virtual cable: " + c.Label + "  [" + c.Key + "]");
                foreach (var d in Cameras.AvFoundation(false)) Say("  camera: [" + d.Path + "] " + d.Name);
                foreach (var d in Cameras.AvFoundation(true)) Say("  screen: [" + d.Path + "] " + d.Name);
            }
            if (args.Contains("--voice"))   // the system voice (espeak-ng / macOS "say") through a Text to speech node
            {
                var vg = new Graph(); var tts = NodeTypes.Create("tts"); vg.Add(tts);
                Say("  voices: " + tts.Params.First(p => p.Name == "Voice").Options().Count);
                tts.Params.First(p => p.Name == "Text").Key = "Hello from Audio Nodes.";
                var ve = new Engine(); ve.Start(vg);
                tts.OnText("Hello from Audio Nodes.", "", "");
                double vp = 0; var buf = new float[Engine.BLOCK * 2];
                for (int k = 0; k < 300; k++) { Thread.Sleep(10); foreach (var x in tts.Out) vp = Math.Max(vp, Math.Abs(x)); }
                Say("system voice: peak " + vp.ToString("F3") + (vp > 0.01 ? "  OK" : "  NOTHING") + (tts.Status != null ? "  [" + tts.Status + "]" : ""));
                ve.Stop();
            }
            Say("default sink:   " + Audio.GetDefaultDeviceId(Audio.RENDER));
            Say("default source: " + Audio.GetDefaultDeviceId(Audio.CAPTURE));
            foreach (var d in Audio.GetDevices(Audio.RENDER)) Say("  out: " + d.Id + "  |  " + d.Name);
            foreach (var d in Audio.GetDevices(Audio.CAPTURE)) Say("  in:  " + d.Id + "  |  " + d.Name);

            var cable = Audio.FindCableInput();
            Say("virtual mic sink: " + (cable == null ? "FAILED" : cable.Id + "  |  " + cable.Name));
            foreach (var d in Audio.GetDevices(Audio.CAPTURE)) Say("  in now: " + d.Id + "  |  " + d.Name);

            foreach (var a in Audio.FindApps()) Say("  app: " + a.ExeName + " pid " + a.Pid + "  |  " + a);

            // tone -> virtual mic, and read it back from the virtual mic's source: proves playback, the cable and capture
            var g = new Graph();
            var tone = NodeTypes.Create("tone");
            var outp = NodeTypes.Create("out");
            g.Add(tone); g.Add(outp); g.Connect(tone, outp);
            var engine = new Engine();
            engine.Start(g);
            var cap = new CaptureWorker(0, Audio.CableSource);
            cap.Start();
            Thread.Sleep(1500);
            double peak = Peak(cap, 0.5);
            Say("tone through the virtual mic: peak " + peak.ToString("F4") + (peak > 0.05 ? "  OK" : "  NOTHING HEARD") +
                (outp.Status != null ? "  [output: " + outp.Status + "]" : "") + (cap.Error != null ? "  [capture: " + cap.Error + "]" : ""));
            cap.Stop();

            // per-app capture: pass --app <binary> while that program is playing something
            int i = Array.IndexOf(args, "--app");
            if (i >= 0 && i + 1 < args.Length)
            {
                string bin = args[i + 1];
                var item = Audio.FindApps().FirstOrDefault(a => string.Equals(a.ExeName, bin, StringComparison.OrdinalIgnoreCase));
                if (item == null) Say("app capture: '" + bin + "' has no audio stream");
                else
                {
                    var w = new CaptureWorker(item.Pid, null) { Binary = bin };
                    w.Start();
                    Thread.Sleep(2500);
                    double p = Peak(w, 0.5);
                    Say("app capture of " + bin + ": peak " + p.ToString("F4") + (p > 0.001 ? "  OK" : "  NOTHING HEARD") + (w.Error != null ? "  [" + w.Error + "]" : ""));
                    w.Stop();
                }
            }
            // "--mute <binary>": mute a playing app's own output (what "Mute in my headphones" does), then restore it
            int mi = Array.IndexOf(args, "--mute");
            if (mi >= 0 && mi + 1 < args.Length)
            {
                string bin = args[mi + 1];
                Func<string> vols = () => string.Join(",", Audio.GetAppStreams().Where(s => string.Equals(s.Binary, bin, StringComparison.OrdinalIgnoreCase)).Select(s => s.Volume));
                Say("mute test for " + bin + ": volume before " + vols());
                AppMute.Hold(bin); Thread.Sleep(500);
                Say("  while held: " + vols());
                AppMute.Release(bin); Thread.Sleep(500);
                Say("  after release: " + vols());
            }
            // "--asmic <binary>": move a recording app onto the virtual microphone (what "App output" does), then back
            int ai = Array.IndexOf(args, "--asmic");
            if (ai >= 0 && ai + 1 < args.Length)
            {
                string bin = args[ai + 1];
                Func<string> srcs = () => string.Join(",", Audio.GetRecorders().Where(r => string.Equals(r.Binary, bin, StringComparison.OrdinalIgnoreCase)).Select(r => r.SourceIndex));
                foreach (var r in Audio.GetRecorders()) Say("  recorder: " + r.Binary + " pid " + r.Pid + " on source #" + r.SourceIndex);
                Say("mic routing test for " + bin + ": source before #" + srcs());
                int moved = Audio.SetAppMicrophone(bin, Audio.CableSource); Thread.Sleep(500);
                Say("  moved " + moved + " stream(s); source now #" + srcs());
                Audio.SetAppMicrophone(bin, null); Thread.Sleep(500);
                Say("  after release: #" + srcs());
            }
            // speech engine round trip: pass --engine (a reply of any kind, even an error from Python, proves the link)
            if (args.Contains("--engine"))
            {
                Say("speech engine folder: " + SpeechEngine.Dir + (SpeechEngine.Installed ? "" : "  (NOT INSTALLED)"));
                Say("languages listed: " + Languages.All.Count);
                var done = new ManualResetEvent(false); string answer = "no reply";
                SpeechEngine.Send(new System.Collections.Generic.Dictionary<string, object> { { "op", "translate" }, { "text", "Good morning." }, { "src", "eng_Latn" }, { "tgt", "ces_Latn" } },
                    r => { answer = SpeechEngine.Str(r, "text").Length > 0 ? "translated: " + SpeechEngine.Str(r, "text") : "error from the engine: " + SpeechEngine.Str(r, "error"); done.Set(); });
                done.WaitOne(120000);
                Say("speech engine: ready=" + SpeechEngine.Ready + "  " + answer + (SpeechEngine.LastLog.Length > 0 ? "  [log: " + SpeechEngine.LastLog + "]" : ""));
                SpeechEngine.Shutdown();
            }
            int h = Array.IndexOf(args, "--hold");   // keep the tone running so other tools can record it
            if (h >= 0 && h + 1 < args.Length) Thread.Sleep(int.Parse(args[h + 1]) * 1000);
            engine.Stop();
            return 0;
        }

        static double Peak(CaptureWorker w, double seconds)
        {
            var f = new float[Engine.BLOCK * 2];
            double peak = 0; int frames = (int)(seconds * Audio.RATE), got = 0;
            for (int guard = 0; got < frames && guard < 400; guard++)
            {
                int n = w.Ring.Read(f, Engine.BLOCK);
                if (n == 0) { Thread.Sleep(5); continue; }
                got += n;
                for (int k = 0; k < n * 2; k++) peak = Math.Max(peak, Math.Abs(f[k]));
            }
            return peak;
        }
    }
}
