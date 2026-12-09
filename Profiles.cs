// Undo/redo history and profiles (the same file on Windows: Profiles.cs in the repo root; keep it C# 5).
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace AppToMic
{
    // The layout as text after each change has settled (the autosave moment); undo/redo step through them.
    class History
    {
        readonly List<string> states = new List<string>();
        int pos = -1;
        const int Max = 100;

        public bool CanUndo { get { return pos > 0; } }
        public bool CanRedo { get { return pos >= 0 && pos < states.Count - 1; } }

        // a new state (ignored when it's the one already current, e.g. right after an undo)
        public void Record(string text)
        {
            if (pos >= 0 && states[pos] == text) return;
            if (pos < states.Count - 1) states.RemoveRange(pos + 1, states.Count - pos - 1);   // redo is gone after a new change
            states.Add(text);
            if (states.Count > Max) states.RemoveAt(0);
            pos = states.Count - 1;
        }

        public string Undo() { if (!CanUndo) return null; pos--; return states[pos]; }
        public string Redo() { if (!CanRedo) return null; pos++; return states[pos]; }
        public void Clear() { states.Clear(); pos = -1; }
    }

    // Profiles: whole layouts kept under a name (profiles/<name>.atm), one of them in use. A profile can switch
    // in by itself while a certain app runs (profiles/auto.txt: app name, tab, profile), and the one that was
    // in use before comes back when the app closes.
    static class Profiles
    {
        public static string Dir;   // set by the window at start: <settings folder>/profiles

        static string CurrentFile { get { return Path.Combine(Dir, "current.txt"); } }
        static string AutoFile { get { return Path.Combine(Dir, "auto.txt"); } }

        public static string Clean(string name)
        {
            name = (name ?? "").Trim();
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, ' ');
            return name.Replace('\t', ' ').Trim();
        }

        public static string PathOf(string name) { return Path.Combine(Dir, Clean(name) + ".atm"); }

        public static List<string> All()
        {
            try { Directory.CreateDirectory(Dir); return Directory.GetFiles(Dir, "*.atm").Select(f => Path.GetFileNameWithoutExtension(f)).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(); }
            catch { return new List<string>(); }
        }

        public static string Current
        {
            get { try { var s = File.ReadAllText(CurrentFile).Trim(); return s.Length > 0 ? s : "Default"; } catch { return "Default"; } }
            set { try { Directory.CreateDirectory(Dir); File.WriteAllText(CurrentFile, Clean(value)); } catch { } }
        }

        public static void Delete(string name)
        {
            try { File.Delete(PathOf(name)); } catch { }
            var a = Auto(); foreach (var k in a.Where(kv => kv.Value == name).Select(kv => kv.Key).ToList()) a.Remove(k); SaveAuto(a);
        }

        public static void Rename(string from, string to)
        {
            to = Clean(to);
            if (to.Length == 0 || File.Exists(PathOf(to))) return;
            try { File.Move(PathOf(from), PathOf(to)); } catch { }
            var a = Auto(); foreach (var k in a.Where(kv => kv.Value == from).Select(kv => kv.Key).ToList()) a[k] = to; SaveAuto(a);
            if (Current == from) Current = to;
        }

        // app name (as the system lists the program, e.g. "discord" or "obs64") → profile
        public static Dictionary<string, string> Auto()
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var l in File.ReadAllLines(AutoFile))
                {
                    var p = l.Split('\t');
                    if (p.Length == 2 && p[0].Trim().Length > 0 && p[1].Trim().Length > 0) d[p[0].Trim()] = p[1].Trim();
                }
            }
            catch { }
            return d;
        }

        public static void SaveAuto(Dictionary<string, string> d)
        {
            try { Directory.CreateDirectory(Dir); File.WriteAllLines(AutoFile, d.Select(kv => kv.Key + "\t" + kv.Value)); } catch { }
        }

        // the apps a profile switches in for (comma separated, for showing and editing)
        public static string AppsFor(string profile) { return string.Join(", ", Auto().Where(kv => kv.Value == profile).Select(kv => kv.Key)); }

        public static void SetAppsFor(string profile, string apps)
        {
            var a = Auto();
            foreach (var k in a.Where(kv => kv.Value == profile).Select(kv => kv.Key).ToList()) a.Remove(k);
            foreach (var app in (apps ?? "").Split(',').Select(x => x.Trim()).Where(x => x.Length > 0)) a[NormaliseApp(app)] = profile;
            SaveAuto(a);
        }

        static string NormaliseApp(string app)
        {
            app = app.Trim();
            if (app.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) app = app.Substring(0, app.Length - 4);
            return Path.GetFileName(app);
        }

        // the profile a running app asks for (null: none of them is running)
        public static string Wanted()
        {
            var a = Auto();
            if (a.Count == 0) return null;
            var running = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try { foreach (var p in Process.GetProcesses()) { try { running.Add(p.ProcessName); } catch { } p.Dispose(); } } catch { }
            foreach (var kv in a) if (running.Contains(kv.Key) && File.Exists(PathOf(kv.Value))) return kv.Value;
            return null;
        }
    }
}
