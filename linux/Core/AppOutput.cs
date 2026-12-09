// App output: sends audio to one app as its microphone. The audio goes into a virtual cable, and the app's
// recording streams are moved onto that cable (the same thing as picking the device for that app in the
// desktop's sound settings), so nothing has to be changed in the app.
// Each app needs its own cable for separate audio (add them in "Virtual cables"). Off (green input) or removing
// the node puts the app's microphone back to normal; so does the next start after a crash.
using System;
using System.Collections.Generic;
using System.Linq;

namespace AppToMic
{
    class AppOutputNode : Node
    {
        static readonly string StateFile = System.IO.Path.Combine(AppPaths.Config, "app-mics.txt");
        static readonly object fileLock = new object();
        static readonly List<AppOutputNode> live = new List<AppOutputNode>();
        readonly Param app, cable, vol;
        volatile RenderWorker worker;
        string appliedExe;      // app whose microphone we switched
        float g = 1;

        public AppOutputNode()
        {
            HasOutput = false;
            app = Choice("App", Apps, "", "(click to pick an app)");
            cable = Choice("Through", Cables, "", "(click to pick a virtual cable)");
            vol = F("Volume", -60, 12, 0, "dB", 1);
            app.OnChanged = Restart; cable.OnChanged = Restart;
            var first = Cables().FirstOrDefault();
            if (first != null) { cable.Key = first.Key; cable.Label = first.Label; }
        }

        // apps that are recording or playing, one entry per program (an app shows up once it opens an audio stream)
        static List<Option> Apps()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<Option>();
            foreach (var r in Audio.GetRecorders())
                if (seen.Add(r.Binary)) list.Add(new Option(r.Binary, (r.Name.Length > 0 && r.Name != r.Binary ? r.Name + "  —  " + r.Binary : r.Binary) + "  (using a mic)"));
            foreach (var a in Audio.FindApps()) if (seen.Add(a.ExeName)) list.Add(new Option(a.ExeName, a.ToString()));
            return list;
        }

        public static List<Option> CableList() { return Cables(); }
        static List<Option> Cables() { return Audio.CablePairs(); }

        string RenderId { get { int b = cable.Key.IndexOf('|'); return b < 0 ? "" : cable.Key.Substring(0, b); } }
        string CaptureId { get { int b = cable.Key.IndexOf('|'); return b < 0 ? "" : cable.Key.Substring(b + 1); } }

        public override bool BypassWhenOff { get { return false; } }
        public override void Start() { Restart(); }
        public override void Stop() { lock (live) live.Remove(this); var w = worker; worker = null; if (w != null) w.Stop(); Release(); }

        // layouts made on Windows name a Windows cable: fall back to the first cable here
        public override void Loaded()
        {
            var cables = Cables();
            if (cable.Key != "" && !cables.Any(c => c.Key == cable.Key))
            {
                var first = cables.FirstOrDefault();
                cable.Key = first != null ? first.Key : ""; cable.Label = first != null ? first.Label : "(click to pick a virtual cable)";
            }
        }

        void Restart()
        {
            Stop();
            if (!Engine.Running) return;
            if (cable.Key == "") { Error = Cables().Count == 0 ? (OperatingSystem.IsMacOS() ? Audio.CableHint : "No virtual cable (is PipeWire running?)") : "Pick a virtual cable"; return; }
            if (app.Key == "") { Error = "Pick an app"; return; }
            Error = null;
            lock (live) live.Add(this);
            var w = new RenderWorker(RenderId); w.Start(); worker = w;
            if (Enabled) Apply();
        }

        void Apply()
        {
            if (app.Key == "" || CaptureId == "") return;
            lock (switching)
            try
            {
                int n = Audio.SetAppMicrophone(app.Key, CaptureId);
                if (n < 0)
                {   // macOS: an app's microphone can only be chosen in the app itself
                    Info = "In " + AppName() + ", pick \"" + cable.Label + "\" as the microphone";
                    return;
                }
                appliedExe = app.Key; Remember(app.Key, true);
                Info = n > 0 ? app.Key + "'s mic → " + cable.Label : "Waiting for " + app.Key + " to use a microphone…";
                lock (live)
                    if (live.Any(o => o != this && o.cable.Key == cable.Key && o.app.Key != app.Key))
                        Info = "Warning: another App output uses " + cable.Label + " too (both apps hear both)";
            }
            catch (Exception e) { Error = "Can't set " + app.Key + "'s mic: " + e.Message; }
        }

        string AppName()
        {
            if (app.Key == "") return "the app";
            int dash = app.Label.IndexOf("  —", StringComparison.Ordinal), paren = app.Label.IndexOf("  (", StringComparison.Ordinal);
            int cut = new[] { dash, paren }.Where(i => i > 0).DefaultIfEmpty(app.Label.Length).Min();
            return app.Label.Substring(0, cut);
        }

        void Release()
        {
            lock (switching)
            {
                var exe = appliedExe; appliedExe = null;
                if (exe == null) return;
                try { Audio.SetAppMicrophone(exe, null); } catch { }
                Remember(exe, false);
            }
        }

        // Called on the sound thread: switching an app's microphone runs pactl, which would make the sound stutter
        // there, so it is done on a worker thread (whatever the green input says by then).
        public override void OnEnableChanged(bool on)
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (switching)
                {
                    if (worker == null) return;   // stopped meanwhile
                    if (Enabled) Apply(); else { Release(); Info = "Off: " + app.Key + " uses its normal mic"; }
                }
            });
        }
        readonly object switching = new object();

        public override void Watch()
        {
            var w = worker;
            if (w != null && w.Error != null) Error = w.Error;
            if (Enabled && worker != null) Apply();   // the app may have (re)started or opened a new stream: switch that too
            // a cable renamed in "Virtual cables" shows its new name here too
            string name = RenderId.Length > 0 ? Audio.LabelOf(RenderId) : null;
            if (name != null && name != cable.Label) cable.Label = name;
        }

        public override void Process(float[] input, float[] output)
        {
            float target = Enabled ? Db(vol.Value) : 0, step = (target - g) / B;
            for (int i = 0; i < B; i++)
            {
                g += step;
                output[2 * i] = input[2 * i] * g; output[2 * i + 1] = input[2 * i + 1] * g;
            }
            g = target;
            var wk = worker;
            if (wk != null) wk.Ring.Write(output, B);
        }

        // apps whose mic we switched, so a crash doesn't leave them stuck on the cable
        static void Remember(string exe, bool add)
        {
            lock (fileLock)
            {
                try
                {
                    var set = new HashSet<string>(System.IO.File.Exists(StateFile) ? System.IO.File.ReadAllLines(StateFile) : new string[0], StringComparer.OrdinalIgnoreCase);
                    if (add ? set.Add(exe) : set.Remove(exe))
                    {
                        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(StateFile));
                        if (set.Count == 0) System.IO.File.Delete(StateFile); else System.IO.File.WriteAllLines(StateFile, set);
                    }
                }
                catch { }
            }
        }

        public static void RestoreLeftovers()
        {
            try
            {
                if (!System.IO.File.Exists(StateFile)) return;
                foreach (var exe in System.IO.File.ReadAllLines(StateFile)) try { Audio.SetAppMicrophone(exe, null); } catch { }
                System.IO.File.Delete(StateFile);
            }
            catch { }
        }
    }
}
