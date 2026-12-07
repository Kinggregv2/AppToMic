// The languages the speech engine knows (engine\languages.tsv): NLLB key, name, Whisper code, voice source.
// Nodes store the NLLB key (e.g. "ces_Latn"); "" means "not set / detect it".
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace AppToMic
{
    static class Languages
    {
        public class Lang { public string Key, Name, Whisper, Voice; }

        static List<Lang> all;
        static readonly string[] First = { "eng_Latn", "ces_Latn" };   // shown at the top of every list

        public static List<Lang> All
        {
            get
            {
                if (all != null) return all;
                var list = new List<Lang>();
                try
                {
                    // the list that ships with the program (the installed engine gets a copy of the same file)
                    string file = Path.Combine(SpeechEngine.Shipped, "languages.tsv");
                    if (!File.Exists(file)) file = Path.Combine(SpeechEngine.Dir, "languages.tsv");
                    foreach (var line in File.ReadAllLines(file, Encoding.UTF8))
                    {
                        if (line.StartsWith("#") || line.Trim().Length == 0) continue;
                        var p = line.Split('\t');
                        if (p.Length < 2) continue;
                        list.Add(new Lang { Key = p[0], Name = p[1], Whisper = p.Length > 2 ? p[2] : "", Voice = p.Length > 3 ? p[3] : "" });
                    }
                }
                catch { }
                if (list.Count == 0) list.Add(new Lang { Key = "eng_Latn", Name = "English", Whisper = "en", Voice = "piper:en" });
                all = list.OrderBy(l => { int i = Array.IndexOf(First, l.Key); return i < 0 ? First.Length : i; })
                          .ThenBy(l => l.Name, StringComparer.OrdinalIgnoreCase).ToList();
                return all;
            }
        }

        public static string Name(string key)
        {
            if (string.IsNullOrEmpty(key)) return "";
            var l = All.FirstOrDefault(x => x.Key == key);
            return l == null ? key : l.Name;
        }

        public static bool HasVoice(string key)
        {
            var l = All.FirstOrDefault(x => x.Key == key);
            return l != null && l.Voice.Length > 0 && l.Voice != "none";
        }

        static List<Option> Make(IEnumerable<Lang> langs, string firstKey, string firstLabel)
        {
            var o = new List<Option>();
            if (firstLabel != null) o.Add(new Option(firstKey, firstLabel));
            o.AddRange(langs.Select(l => new Option(l.Key, l.Name)));
            return o;
        }

        // languages speech to text can hear
        public static List<Option> Heard() { return Make(All.Where(l => l.Whisper.Length > 0), "", "Auto-detect"); }
        // every language (translation)
        public static List<Option> Any(string firstKey, string firstLabel) { return Make(All, firstKey, firstLabel); }
        // languages with an offline voice
        public static List<Option> Voiced() { return All.Where(l => l.Voice.Length > 0 && l.Voice != "none").Select(l => new Option(l.Key, l.Name)).ToList(); }
    }
}
