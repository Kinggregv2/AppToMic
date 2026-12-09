// Helpers both audio backends use (Linux: Platform/Audio.cs, macOS: Platform/Mac/Audio.cs): what a device and an app
// are, and running command-line tools.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text.Json;

namespace AppToMic
{
    class DeviceInfo
    {
        public string Id, Name;
        public override string ToString() { return Name; }
    }

    class AppItem
    {
        public string ExeName, Label, Title;
        public int Pid;
        public bool Playing;
        public override string ToString()
        {
            string s = (Playing ? "♪  " : "") + Label;
            if (!string.IsNullOrEmpty(Title) && Title != Label)
                s += "  —  " + (Title.Length > 40 ? Title.Substring(0, 40) + "…" : Title);
            return s;
        }
    }

    // ------------------------------------------------------------------ running command-line tools
    static class Sh
    {
        // Runs a tool and returns what it printed (null if it isn't installed or failed).
        // LC_ALL=C: pactl's JSON is invalid under locales that write decimals with a comma (Czech, German, …).
        public static string Run(string file, params string[] args)
        {
            int code; return Run(out code, file, args);
        }

        public static string Run(out int exitCode, string file, params string[] args)
        {
            exitCode = -1;
            try
            {
                var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.Environment["LC_ALL"] = "C";
                using (var p = Process.Start(psi))
                {
                    p.ErrorDataReceived += (s, e) => { };
                    p.BeginErrorReadLine();
                    // read in the background: reading here would wait for as long as the tool hangs
                    var read = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } return null; }
                    if (!read.Wait(2000)) return null;
                    exitCode = p.ExitCode;
                    return read.Result;
                }
            }
            catch { return null; }
        }

        // Same, but returns what the tool wrote to its error output (ffmpeg prints its listings there).
        public static string RunErr(string file, params string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.Environment["LC_ALL"] = "C";
                using (var p = Process.Start(psi))
                {
                    p.OutputDataReceived += (s, e) => { };
                    p.BeginOutputReadLine();
                    var read = p.StandardError.ReadToEndAsync();
                    if (!p.WaitForExit(5000)) { try { p.Kill(true); } catch { } }
                    return read.Wait(2000) ? read.Result : null;
                }
            }
            catch { return null; }
        }

        public static JsonDocument Json(string file, params string[] args)
        {
            string o = Run(file, args);
            if (string.IsNullOrWhiteSpace(o)) return null;
            try { return JsonDocument.Parse(o); } catch { return null; }
        }

        public static string Str(this JsonElement e, string name)
        {
            JsonElement v;
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out v)) return null;
            return v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Null ? null : v.ToString();
        }

        public static int Int(this JsonElement e, string name, int def = -1)
        {
            string s = e.Str(name); int i;
            return s != null && int.TryParse(s, out i) ? i : def;
        }

        public static JsonElement Obj(this JsonElement e, string name)
        {
            JsonElement v;
            return e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) ? v : default(JsonElement);
        }
    }
}
