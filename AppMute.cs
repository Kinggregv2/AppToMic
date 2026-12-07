// Keeps apps that are used as "App audio" inputs out of your headphones.
// Muting an app would also silence its capture, so instead the app's own volume (Windows volume mixer)
// is turned down to -80 dB while it's captured, and the capture is boosted back up by the same amount.
// Original volumes are saved to disk and put back when capture stops (or on the next launch after a crash).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AppToMic
{
    static class AppMute
    {
        public const float Level = 0.0001f;            // -80 dB
        public const float Boost = 1f / Level;
        static readonly object l = new object();
        static readonly Dictionary<string, int> holds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, float> original = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase);
        static readonly string StateFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AppToMic", "muted-apps.txt");
        static Thread watcher;

        public static void Hold(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return;
            lock (l)
            {
                int n; holds.TryGetValue(exe, out n); holds[exe] = n + 1;
                if (watcher == null)
                {
                    watcher = new Thread(Watch) { IsBackground = true, Name = "app-mute" };
                    watcher.SetApartmentState(ApartmentState.MTA);
                    watcher.Start();
                }
            }
            Refresh();
        }

        public static void Release(string exe)
        {
            if (string.IsNullOrEmpty(exe)) return;
            float vol = -1;
            lock (l)
            {
                int n; if (!holds.TryGetValue(exe, out n)) return;
                if (n > 1) { holds[exe] = n - 1; return; }
                holds.Remove(exe);
                if (original.TryGetValue(exe, out vol)) original.Remove(exe);
                SaveState();
            }
            if (vol >= 0) SetVolume(new[] { exe }, vol, false);
        }

        public static void ReleaseAll()
        {
            List<string> all; lock (l) all = holds.Keys.ToList();
            foreach (var e in all) { lock (l) if (holds.ContainsKey(e)) holds[e] = 1; Release(e); }
        }

        // Turn down any session of a held app that isn't down yet (new streams, the app restarted, …).
        public static void Refresh()
        {
            List<string> exes; lock (l) exes = holds.Keys.ToList();
            if (exes.Count > 0) SetVolume(exes, Level, true);
        }

        static void SetVolume(ICollection<string> exes, float level, bool remember)
        {
            Guid ctx = Guid.Empty;
            foreach (var exe in exes)
            {
                List<ISimpleAudioVolume> sessions;
                try { sessions = Audio.SessionsOf(new[] { exe }); } catch { continue; }
                foreach (var s in sessions)
                {
                    try
                    {
                        float v; s.GetMasterVolume(out v);
                        if (Math.Abs(v - level) < 1e-6f) continue;
                        if (remember)
                            lock (l)
                                if (!original.ContainsKey(exe) && v > Level * 2) { original[exe] = v; SaveState(); }
                        s.SetMasterVolume(level, ref ctx);
                    }
                    catch { }
                }
            }
        }

        static void Watch()
        {
            while (true)
            {
                Thread.Sleep(300);
                bool any; lock (l) any = holds.Count > 0;
                if (any) try { Refresh(); } catch { }
            }
        }

        static void SaveState()   // call with l held
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StateFile));
                if (original.Count == 0) { if (File.Exists(StateFile)) File.Delete(StateFile); return; }
                File.WriteAllLines(StateFile, original.Select(kv => kv.Key + "\t" + kv.Value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)));
            }
            catch { }
        }

        // After a crash: put back volumes that were left turned down.
        public static void RestoreLeftovers()
        {
            try
            {
                if (!File.Exists(StateFile)) return;
                foreach (var line in File.ReadAllLines(StateFile))
                {
                    var p = line.Split('\t'); float v;
                    if (p.Length == 2 && float.TryParse(p[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out v))
                        SetVolume(new[] { p[0] }, v, false);
                }
                File.Delete(StateFile);
            }
            catch { }
        }
    }
}
