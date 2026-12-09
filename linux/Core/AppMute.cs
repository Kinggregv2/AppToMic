// Keeps apps that are used as "App audio" inputs out of your headphones (Linux; on macOS the process tap does it).
// Muting an app would also silence its capture, so instead the volume of the app's own streams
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
        // PipeWire/PulseAudio volumes are cubic: 65536 is 100 %, and -80 dB comes out as this raw value.
        static readonly int LevelRaw = (int)Math.Round(65536 * Math.Pow(Level, 1.0 / 3));
        static readonly object l = new object();
        static readonly Dictionary<string, int> holds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string, int> original = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);   // raw volumes
        static readonly string StateFile = Path.Combine(AppPaths.Config, "muted-apps.txt");
        // Volumes still to be put back: the app wasn't running when its capture stopped (or after a crash), and the
        // audio server remembers an app's volume, so it would come back nearly silent. Put back when it plays again.
        static readonly Dictionary<string, int> pending = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        static Thread watcher;

        static void EnsureWatcher()   // call with l held
        {
            if (watcher != null) return;
            watcher = new Thread(Watch) { IsBackground = true, Name = "app-mute" };
            watcher.Start();
        }

        public static void Hold(string exe)
        {
            if (OperatingSystem.IsMacOS()) return;   // macOS: the app capture itself mutes the app (see Platform/Mac/Audio.cs)
            if (string.IsNullOrEmpty(exe)) return;
            lock (l)
            {
                int n; holds.TryGetValue(exe, out n); holds[exe] = n + 1;
                int was;   // captured again before its volume could be put back: that volume is still the original one
                if (pending.TryGetValue(exe, out was)) { pending.Remove(exe); if (!original.ContainsKey(exe)) original[exe] = was; }
                EnsureWatcher();
            }
            Refresh();
        }

        public static void Release(string exe)
        {
            if (OperatingSystem.IsMacOS()) return;   // macOS: the app capture itself mutes the app (see Platform/Mac/Audio.cs)
            if (string.IsNullOrEmpty(exe)) return;
            int vol = -1;
            lock (l)
            {
                int n; if (!holds.TryGetValue(exe, out n)) return;
                if (n > 1) { holds[exe] = n - 1; return; }
                holds.Remove(exe);
                if (original.TryGetValue(exe, out vol)) original.Remove(exe); else vol = -1;
                SaveState();
            }
            if (vol >= 0 && !SetVolume(new[] { exe }, vol, false)) Later(exe, vol);
        }

        static void Later(string exe, int vol)
        {
            lock (l) { pending[exe] = vol; SaveState(); EnsureWatcher(); }
        }

        public static void ReleaseAll()
        {
            List<string> all; lock (l) all = holds.Keys.ToList();
            foreach (var e in all) { lock (l) if (holds.ContainsKey(e)) holds[e] = 1; Release(e); }
        }

        // Turn down any stream of a held app that isn't down yet (new streams, the app restarted, …).
        public static void Refresh()
        {
            if (OperatingSystem.IsMacOS()) return;   // macOS: the app capture itself mutes the app (see Platform/Mac/Audio.cs)
            List<string> exes; lock (l) exes = holds.Keys.ToList();
            if (exes.Count > 0) SetVolume(exes, LevelRaw, true);
        }

        // Returns whether any of those apps had a stream to set (false: none is playing right now).
        static bool SetVolume(ICollection<string> exes, int raw, bool remember)
        {
            List<Audio.AppStream> streams;
            try { streams = Audio.GetAppStreams(); } catch { return false; }
            bool found = false;
            foreach (var s in streams)
            {
                string exe = exes.FirstOrDefault(x => string.Equals(x, s.Binary, StringComparison.OrdinalIgnoreCase));
                if (exe == null || s.Volume < 0) continue;
                found = true;
                if (Math.Abs(s.Volume - raw) <= 1) continue;
                if (remember)
                    lock (l)
                        if (!original.ContainsKey(exe) && s.Volume > LevelRaw * 2) { original[exe] = s.Volume; SaveState(); }
                Audio.SetStreamVolume(s.Index, raw);
            }
            return found;
        }

        static void Watch()
        {
            int tick = 0;
            while (true)
            {
                Thread.Sleep(300);
                bool any; List<KeyValuePair<string, int>> waiting;
                lock (l) { any = holds.Count > 0; waiting = pending.ToList(); }
                if (any) try { Refresh(); } catch { }
                if (waiting.Count == 0 || ++tick % 7 != 0) continue;   // about every 2 s: has an app we owe a volume started playing?
                foreach (var w in waiting)
                    try
                    {
                        lock (l) if (holds.ContainsKey(w.Key)) continue;
                        if (SetVolume(new[] { w.Key }, w.Value, false)) lock (l) { pending.Remove(w.Key); SaveState(); }
                    }
                    catch { }
            }
        }

        static void SaveState()   // call with l held
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StateFile));
                var all = original.Concat(pending.Where(p => !original.ContainsKey(p.Key))).ToList();
                if (all.Count == 0) { if (File.Exists(StateFile)) File.Delete(StateFile); return; }
                File.WriteAllLines(StateFile, all.Select(kv => kv.Key + "\t" + kv.Value));
            }
            catch { }
        }

        // After a crash: put back volumes that were left turned down.
        public static void RestoreLeftovers()
        {
            if (OperatingSystem.IsMacOS()) return;   // macOS: the app capture itself mutes the app (see Platform/Mac/Audio.cs)
            try
            {
                if (!File.Exists(StateFile)) return;
                foreach (var line in File.ReadAllLines(StateFile))
                {
                    var p = line.Split('\t'); int v;
                    if (p.Length == 2 && int.TryParse(p[1], out v) && !SetVolume(new[] { p[0] }, v, false))
                        lock (l) { pending[p[0]] = v; EnsureWatcher(); }   // not running now: put back when it plays again
                }
                lock (l) SaveState();
            }
            catch { }
        }
    }
}
