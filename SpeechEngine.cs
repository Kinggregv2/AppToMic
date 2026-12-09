// Bridge to the offline speech engine (engine\server.py, run by the private Python in engine\python).
// One engine process is shared by every node. It's started on first use and stopped when Audio Nodes exits;
// it also exits by itself if Audio Nodes dies, because its input pipe closes.
// Protocol: one JSON object per line each way; replies carry the request's id.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace AppToMic
{
    static class SpeechEngine
    {
        public const string SetupHint = "Speech engine isn't installed yet (it installs by itself; \"Speech engine\" at the top shows how far it is)";
        public static readonly string Dir = Environment.GetEnvironmentVariable("APPTOMIC_ENGINE")
            ?? Path.Combine(Path.GetDirectoryName(System.Windows.Forms.Application.ExecutablePath), "engine");
        static readonly object l = new object();
        static readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        static readonly Dictionary<long, Action<Dictionary<string, object>>> pending = new Dictionary<long, Action<Dictionary<string, object>>>();
        static Process proc;
        static StreamWriter stdin;   // plain UTF-8: .NET's default writer would start with a byte-order mark the engine can't parse
        static long nextId = 1;
        public static volatile string LastLog = "", LastError = "";
        public static volatile bool Ready;

        public static bool Installed
        {
            get { return File.Exists(Path.Combine(Dir, "python", "python.exe")) && File.Exists(Path.Combine(Dir, "server.py")); }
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
                line = json.Serialize(req);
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
            if (!Installed) return false;
            Ready = false;
            var psi = new ProcessStartInfo(Path.Combine(Dir, "python", "python.exe"), "-u \"" + Path.Combine(Dir, "server.py") + "\"")
            {
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Dir,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            psi.EnvironmentVariables["PYTHONIOENCODING"] = "utf-8";
            proc = Process.Start(psi);
            stdin = new StreamWriter(proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
            var p = proc;
            new Thread(() => ReadLoop(p)) { IsBackground = true, Name = "speech-engine-out" }.Start();
            new Thread(() => { try { string e; while ((e = p.StandardError.ReadLine()) != null) if (e.Trim().Length > 0) LastError = e.Trim(); } catch { } }) { IsBackground = true, Name = "speech-engine-err" }.Start();
            return true;
        }

        static void ReadLoop(Process p)
        {
            try
            {
                string line;
                while ((line = p.StandardOutput.ReadLine()) != null)
                {
                    Dictionary<string, object> msg;
                    try { msg = json.Deserialize<Dictionary<string, object>>(line); } catch { continue; }
                    object op; msg.TryGetValue("op", out op);
                    if ("log".Equals(op)) { LastLog = Convert.ToString(msg["msg"]); continue; }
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
