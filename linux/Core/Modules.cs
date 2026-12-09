// Premade modules: small, working groups of nodes offered by "Premade modules…". Picking one adds its nodes next to
// the layout that is already there. Each is an ordinary layout file (.atm) in the "modules" folder next to the
// program, plus any in your own modules folder (settings folder/modules). A number at the start of a file name only
// sorts the list ("1 Clean mic for calls.atm" is listed as "Clean mic for calls"). The first note in a module, if
// it has one, describes it in the list. (Identical file in the Windows and Linux versions.)
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AppToMic
{
    static class Modules
    {
        public class Module { public string Name, About, Path; }

        public static string Shipped { get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "modules"); } }

        public static List<Module> All(string ownFolder)
        {
            var list = new List<Module>();
            foreach (var dir in new[] { Shipped, ownFolder })
            {
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
                foreach (var f in Directory.GetFiles(dir, "*.atm").OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
                {
                    string name = System.IO.Path.GetFileNameWithoutExtension(f);
                    string shown = name.TrimStart("0123456789".ToCharArray()).TrimStart(' ', '.', '-', '_');
                    if (shown.Length == 0) shown = name;
                    list.RemoveAll(m => m.Name.Equals(shown, StringComparison.OrdinalIgnoreCase));   // your own one with the same name wins
                    list.Add(new Module { Name = shown, About = AboutOf(f), Path = f });
                }
            }
            return list;
        }

        // the first note's text after its first line (that is usually the module's name again), shortened
        static string AboutOf(string file)
        {
            try
            {
                foreach (var line in File.ReadLines(file))
                {
                    if (!line.StartsWith("node\t")) continue;
                    var parts = line.Split('\t');
                    if (parts.Length < 3 || parts[2] != "note") continue;
                    var note = parts.FirstOrDefault(p => p.StartsWith("Note="));
                    if (note == null) return "";
                    var lines = note.Substring(5).Split('\u001e').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                    string text = lines.Count > 1 ? string.Join(" ", lines.Skip(1)) : lines.FirstOrDefault() ?? "";
                    return text.Length > 140 ? text.Substring(0, 140).TrimEnd() + "…" : text;
                }
            }
            catch { }
            return "";
        }
    }
}
