// Bridge to the offline speech engine (engine/server.py, run by the private Python in engine/venv).
// One engine process is shared by every node. It's started on first use and stopped when Audio Nodes exits;
// it also exits by itself if Audio Nodes dies, because its input pipe closes.
// Protocol: one JSON object per line each way; replies carry the request's id.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AppToMic
{
    static class SpeechEngine
    {
        // Installed engine (Python environment, models): $APPTOMIC_ENGINE, else ~/.local/share/AudioNodes/engine.
        // engine/setup.sh (next to the program) puts it there.
        public static readonly string Dir = FindDir();
        // what ships with the program: server.py, languages.tsv, setup.sh
        public static readonly string Shipped = Path.Combine(AppPaths.Program, "engine");
        public const string SetupHint = "Speech engine isn't installed yet (it installs by itself; \"Speech engine\" at the top shows how far it is)";
        static readonly object l = new object();
        static readonly Dictionary<long, Action<Dictionary<string, object>>> pending = new Dictionary<long, Action<Dictionary<string, object>>>();
        static Process proc;
        static StreamWriter stdin;   // plain UTF-8, no byte-order mark: the engine can't parse one
        static long nextId = 1;
        public static volatile string LastLog = "", LastError = "";
        public static volatile bool Ready;

        static string FindDir()
        {
            string env = Environment.GetEnvironmentVariable("APPTOMIC_ENGINE");
            if (!string.IsNullOrEmpty(env)) return env;
            return Path.Combine(AppPaths.Data, "engine");
        }

        // A newer program brings a newer server.py / languages.tsv: copy them over the installed ones.
        static void SyncShipped()
        {
            foreach (var name in new[] { "server.py", "languages.tsv" })
            {
                try
                {
                    string src = Path.Combine(Shipped, name), dst = Path.Combine(Dir, name);
                    if (!File.Exists(src)) continue;
                    if (!File.Exists(dst) || !File.ReadAllBytes(src).AsSpan().SequenceEqual(File.ReadAllBytes(dst))) File.Copy(src, dst, true);
                }
                catch { }
            }
        }

        // NVIDIA's CUDA libraries installed by pip sit in venv/lib/python3.x/site-packages/nvidia/*/lib;
        // the loader only finds them through LD_LIBRARY_PATH, which must be set before Python starts.
        static string CudaPath()
        {
            var dirs = new List<string>();
            try
            {
                foreach (var py in Directory.GetDirectories(Path.Combine(Dir, "venv", "lib"), "python3*"))
                {
                    string nv = Path.Combine(py, "site-packages", "nvidia");
                    if (!Directory.Exists(nv)) continue;
                    foreach (var pkg in Directory.GetDirectories(nv))
                        if (Directory.Exists(Path.Combine(pkg, "lib"))) dirs.Add(Path.Combine(pkg, "lib"));
                }
            }
            catch { }
            return string.Join(":", dirs);
        }

        static string Python { get { return Path.Combine(Dir, "venv", "bin", "python"); } }

        public static bool Installed
        {
            get { return File.Exists(Python) && (File.Exists(Path.Combine(Dir, "server.py")) || File.Exists(Path.Combine(Shipped, "server.py"))); }
        }

        // Send a request; the callback runs on a background thread with the reply (or {"error": ...}).
        public static void Send(Dictionary<string, object> req, Action<Dictionary<string, object>> reply)
        {
            string line;
            lock (l)
            {
                if (!EnsureRunning())
                {
                    if (reply != null) ThreadPool.QueueUserWorkItem(_ => reply(new Dictionary<string, object> { { "error", "speech engine isn't installed" } }));
                    return;
                }
                long id = nextId++;
                req["id"] = id;
                if (reply != null) pending[id] = reply;
                line = JsonSerializer.Serialize(req);
                try { stdin.WriteLine(line); stdin.Flush(); }
                catch (Exception e)
                {
                    pending.Remove(id);
                    if (reply != null) ThreadPool.QueueUserWorkItem(_ => reply(new Dictionary<string, object> { { "error", "speech engine stopped: " + e.Message } }));
                }
            }
        }

        static bool EnsureRunning()   // call with l held
        {
            if (proc != null && !proc.HasExited) return true;
            if (!File.Exists(Python)) return false;
            SyncShipped();
            if (!File.Exists(Path.Combine(Dir, "server.py"))) return false;
            Ready = false;
            var psi = new ProcessStartInfo(Python)
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add(Path.Combine(Dir, "server.py"));
            psi.Environment["PYTHONIOENCODING"] = "utf-8";
            string cuda = CudaPath();
            if (cuda.Length > 0)
            {
                string old = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
                psi.Environment["LD_LIBRARY_PATH"] = string.IsNullOrEmpty(old) ? cuda : cuda + ":" + old;
            }
            proc = Process.Start(psi);
            stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            var p = proc;
            new Thread(() => ReadLoop(p)) { IsBackground = true, Name = "speech-engine-out" }.Start();
            new Thread(() => { try { string e; while ((e = p.StandardError.ReadLine()) != null) if (e.Trim().Length > 0) LastError = e.Trim(); } catch { } }) { IsBackground = true, Name = "speech-engine-err" }.Start();
            return true;
        }

        // A reply as plain values: text, whole numbers (long), other numbers (double), true/false; anything nested stays JSON text.
        static Dictionary<string, object> Parse(string line)
        {
            var msg = new Dictionary<string, object>();
            using (var doc = JsonDocument.Parse(line))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    var v = p.Value; long n;
                    switch (v.ValueKind)
                    {
                        case JsonValueKind.String: msg[p.Name] = v.GetString(); break;
                        case JsonValueKind.Number: if (v.TryGetInt64(out n)) msg[p.Name] = n; else msg[p.Name] = v.GetDouble(); break;
                        case JsonValueKind.True: msg[p.Name] = true; break;
                        case JsonValueKind.False: msg[p.Name] = false; break;
                        case JsonValueKind.Null: msg[p.Name] = null; break;
                        default: msg[p.Name] = v.GetRawText(); break;
                    }
                }
            }
            return msg;
        }

        static void ReadLoop(Process p)
        {
            try
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    Dictionary<string, object> msg;
                    try { msg = Parse(line); } catch { continue; }
                    if (msg == null) continue;
                    object op; msg.TryGetValue("op", out op);
                    if ("log".Equals(op)) { LastLog = Str(msg, "msg"); continue; }
                    if ("ready".Equals(op)) { Ready = true; continue; }
                    object idObj;
                    if (!msg.TryGetValue("id", out idObj) || idObj == null) continue;
                    long id = Convert.ToInt64(idObj);
                    Action<Dictionary<string, object>> cb;
                    lock (l) { if (pending.TryGetValue(id, out cb)) pending.Remove(id); }
                    if (cb != null) try { cb(msg); } catch { }
                }
            }
            catch { }
            // engine exited: fail whatever was still waiting
            List<Action<Dictionary<string, object>>> left;
            lock (l) { left = new List<Action<Dictionary<string, object>>>(pending.Values); pending.Clear(); Ready = false; }
            foreach (var cb in left) try { cb(new Dictionary<string, object> { { "error", "speech engine stopped" } }); } catch { }
        }

        public static void Shutdown()
        {
            Process p;
            lock (l) { p = proc; proc = null; }
            if (p == null) return;
            try { stdin.WriteLine("{\"op\":\"quit\"}"); stdin.Close(); } catch { }
            try { if (!p.WaitForExit(3000)) p.Kill(); } catch { }
        }

        public static string Str(Dictionary<string, object> m, string key)
        {
            object v; return m != null && m.TryGetValue(key, out v) && v != null ? Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture) : "";
        }
    }
}
