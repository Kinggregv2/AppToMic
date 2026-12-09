// Installs what a node needs the moment it's needed (Windows), so there are no install buttons:
//   vbcable         the free VB-CABLE driver (the virtual microphone), installed silently; Windows asks once
//                   whether Audio Nodes may make changes (the driver needs administrator rights)
//   yt-dlp          tools\yt-dlp.exe from yt-dlp's GitHub releases, when it isn't next to the program
//   ffmpeg          ffmpeg.exe (for recording), from the FFmpeg builds on GitHub
//   obs             OBS Studio, whose virtual camera the Virtual camera node feeds (winget, else OBS's installer)
//   speech          the offline speech engine (engine\setup.ps1)
//   speech-extras   the same with translation and voices
// Each thing is tried once per run; a failure shows on the node that needs it, with the reason.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Threading;

namespace AppToMic
{
    static class Installer
    {
        // downloaded tools: next to the program if that folder can be written to, else in %LOCALAPPDATA%
        public static readonly string Tools = PickTools();
        static readonly Dictionary<string, string> state = new Dictionary<string, string>();
        static readonly HashSet<string> busy = new HashSet<string>(), failed = new HashSet<string>();
        public static event Action<string> Installed;   // (any thread) something finished installing

        static string PickTools()
        {
            string mine = Path.Combine(AppHome.Dir, "tools");
            try { Directory.CreateDirectory(mine); string t = Path.Combine(mine, ".write-test"); File.WriteAllText(t, ""); File.Delete(t); return mine; }
            catch { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioNodes", "tools"); }
        }

        // a downloaded tool, wherever it is (null if it isn't there)
        public static string Tool(string exe)
        {
            foreach (var dir in new[] { Path.Combine(AppHome.Dir, "tools"), Tools })
            {
                string p = Path.Combine(dir, exe);
                if (File.Exists(p)) return p;
            }
            return null;
        }

        public static string FfmpegExe { get { return Tool("ffmpeg.exe") ?? "ffmpeg.exe"; } }

        static string Label(string need)
        {
            switch (need)
            {
                case "vbcable": return "the virtual microphone (VB-CABLE)";
                case "obs": return "OBS Studio (for its virtual camera)";
                case "speech": return "the speech engine (about 5 GB)";
                case "speech-extras": return "translation and voices (about 4 GB more)";
            }
            return need;
        }

        public static string StatusFor(Node n)
        {
            var needs = n.Needs;
            if (needs == null) return null;
            lock (state)
                foreach (var need in needs) { string s; if (state.TryGetValue(need, out s)) return s; }
            return null;
        }

        static string Model(string name) { return Path.Combine(SpeechEngine.Dir, "models", name, "model.bin"); }

        static readonly Dictionary<string, long> haveUntil = new Dictionary<string, long>();   // found: not checked again for a minute

        public static bool Have(string need)
        {
            long now = Environment.TickCount;
            lock (haveUntil) { long until; if (haveUntil.TryGetValue(need, out until) && now - until < 0) return true; }
            bool have = Check(need);
            if (have) lock (haveUntil) haveUntil[need] = now + 60000;
            return have;
        }

        static bool Check(string need)
        {
            switch (need)
            {
                case "vbcable": return Audio.FindCableInput() != null;
                case "yt-dlp": return Tool("yt-dlp.exe") != null;
                case "ffmpeg": return Tool("ffmpeg.exe") != null;
                case "obs": return VirtualCamNode.ObsInstalled;
                case "speech": return SpeechEngine.Installed && File.Exists(Model("whisper-large-v3"));
                case "speech-extras": return SpeechEngine.Installed && File.Exists(Model("nllb-200-3.3B"));
            }
            return true;
        }

        public static void EnsureFor(IEnumerable<Node> nodes)
        {
            var needs = new List<string>();
            foreach (var n in nodes) { var ns = n.Needs; if (ns != null) foreach (var x in ns) if (!needs.Contains(x)) needs.Add(x); }
            if (needs.Contains("speech-extras")) needs.Remove("speech");
            foreach (var need in needs) Ensure(need);
        }

        public static void Ensure(string need)
        {
            lock (state) { if (busy.Contains(need) || failed.Contains(need)) return; }
            ThreadPool.QueueUserWorkItem(delegate
            {
                if (Have(need)) return;
                lock (state) { if (busy.Contains(need) || failed.Contains(need)) return; busy.Add(need); state[need] = "Installing " + Label(need) + "…"; }
                string err = null;
                try { err = Run(need); }
                catch (Win32Exception e) { err = e.NativeErrorCode == 1223 ? "Windows' permission question was answered No" : e.Message; }
                catch (Exception e) { err = e.Message; }
                if (err == null && !Have(need)) err = need == "vbcable" ? "it isn't showing up yet; restart the PC to finish installing the driver" : "it still isn't there after installing";
                lock (state)
                {
                    busy.Remove(need);
                    if (err == null) state.Remove(need);
                    else { failed.Add(need); state[need] = "Couldn't install " + Label(need) + ": " + err; }
                }
                if (err == null) { var h = Installed; if (h != null) h(need); }
            });
        }

        static void Progress(string need, string text) { lock (state) if (busy.Contains(need)) state[need] = "Installing " + Label(need) + ": " + text; }

        static string Run(string need)
        {
            ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072;   // TLS 1.2
            switch (need)
            {
                case "vbcable": return VbCable();
                case "yt-dlp": return YtDlp();
                case "ffmpeg": return Ffmpeg();
                case "obs": return Obs();
                case "speech": return SpeechSetupWindow.RunInstall(false, delegate(string t) { Progress(need, t); });
                case "speech-extras": return SpeechSetupWindow.RunInstall(true, delegate(string t) { Progress(need, t); });
            }
            return "unknown";
        }

        public static void Download(string need, string url, string dest)
        {
            string part = dest + ".part";
            using (var wc = new WebClient())
            {
                wc.Headers[HttpRequestHeader.UserAgent] = "AudioNodes";
                long shown = 0;
                wc.DownloadProgressChanged += (s, e) =>
                {
                    if (e.BytesReceived - shown < (1 << 20)) return;
                    shown = e.BytesReceived;
                    Progress(need, "downloading " + (e.TotalBytesToReceive > 0 ? e.ProgressPercentage + " %" : (e.BytesReceived >> 20) + " MB"));
                };
                var done = new ManualResetEvent(false); Exception error = null;
                wc.DownloadFileCompleted += (s, e) => { error = e.Error; done.Set(); };
                wc.DownloadFileAsync(new Uri(url), part);
                done.WaitOne();
                if (error != null) throw error;
            }
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
        }

        static string Temp() { string d = Path.Combine(Path.GetTempPath(), "AudioNodes_" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d); return d; }

        // ---- VB-CABLE: the newest driver pack from vb-audio.com, the installer that fits this Windows, run silently
        const string FallbackPack = "46";
        static string VbCable()
        {
            string dir = Temp(), zip = Path.Combine(dir, "VBCABLE.zip");
            string pack = FallbackPack;
            try
            {
                using (var wc = new WebClient())
                {
                    string html = wc.DownloadString("https://vb-audio.com/Cable/");
                    int best = 0;
                    foreach (Match m in Regex.Matches(html, @"VBCABLE_Driver_Pack(\d+)\.zip")) best = Math.Max(best, int.Parse(m.Groups[1].Value));
                    if (best > 0) pack = best.ToString();
                }
            }
            catch { }
            Download("vbcable", "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack" + pack + ".zip", zip);
            string files = Path.Combine(dir, "files");
            ZipFile.ExtractToDirectory(zip, files);
            string setup = Machine.PickSetup(Directory.GetFiles(files, "VBCABLE_Setup*.exe", SearchOption.AllDirectories));
            if (setup == null) return "the setup program wasn't in the download";
            Progress("vbcable", "Windows asks whether Audio Nodes may make changes: answer Yes");
            // -i install, -h without its own window
            var p = Process.Start(new ProcessStartInfo(setup, "-i -h") { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(setup) });
            if (p != null) p.WaitForExit();
            // Windows takes a moment to add the new device
            for (int i = 0; i < 15 && !Have("vbcable"); i++) { Progress("vbcable", "waiting for Windows to add the virtual microphone…"); Thread.Sleep(2000); }
            try { Directory.Delete(dir, true); } catch { }
            return null;
        }

        // ---- yt-dlp: the program for this Windows (the 32-bit one on 32-bit Windows)
        static string YtDlp()
        {
            Directory.CreateDirectory(Tools);
            string file = Machine.Arch == "X86" ? "yt-dlp_x86.exe" : "yt-dlp.exe";
            Download("yt-dlp", "https://github.com/yt-dlp/yt-dlp/releases/latest/download/" + file, Path.Combine(Tools, "yt-dlp.exe"));
            return null;
        }

        // ---- OBS Studio: winget where Windows has it, else the newest installer from OBS's GitHub releases
        static string Obs()
        {
            try
            {
                Progress("obs", "Windows asks whether it may make changes: answer Yes");
                var w = Process.Start(new ProcessStartInfo("winget", "install --id OBSProject.OBSStudio -e --silent --accept-package-agreements --accept-source-agreements") { UseShellExecute = false, CreateNoWindow = true });
                if (w != null) { w.WaitForExit(); if (Have("obs")) return null; }
            }
            catch (Win32Exception) { }   // no winget
            string json;
            using (var wc = new WebClient()) { wc.Headers[HttpRequestHeader.UserAgent] = "AudioNodes"; json = wc.DownloadString("https://api.github.com/repos/obsproject/obs-studio/releases/latest"); }
            var urls = Regex.Matches(json, "\"browser_download_url\"\\s*:\\s*\"([^\"]+\\.exe)\"").Cast<Match>().Select(m => m.Groups[1].Value).ToList();
            string want = Machine.Arch == "ARM64" ? "arm64" : "x64";
            string url = urls.FirstOrDefault(u => u.IndexOf(want, StringComparison.OrdinalIgnoreCase) >= 0 && u.IndexOf("Installer", StringComparison.OrdinalIgnoreCase) >= 0)
                         ?? urls.FirstOrDefault(u => u.IndexOf("Installer", StringComparison.OrdinalIgnoreCase) >= 0 && (want == "arm64") == (u.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) >= 0));
            if (url == null) return "OBS's installer wasn't found on its download page";
            if (Machine.Arch == "X86") return "OBS Studio needs 64-bit Windows";
            string dir = Temp(), exe = Path.Combine(dir, "obs-setup.exe");
            Download("obs", url, exe);
            Progress("obs", "Windows asks whether it may make changes: answer Yes");
            var p = Process.Start(new ProcessStartInfo(exe, "/S") { UseShellExecute = true, Verb = "runas" });
            if (p != null) p.WaitForExit();
            try { Directory.Delete(dir, true); } catch { }
            return null;
        }

        // ---- ffmpeg: BtbN's builds (64-bit Intel/AMD and ARM64 Windows); there are none for 32-bit Windows
        static string Ffmpeg()
        {
            string arch = Machine.Arch;
            if (arch == "X86") return "there's no ffmpeg for 32-bit Windows";
            string name = arch == "ARM64" ? "ffmpeg-master-latest-winarm64-gpl" : "ffmpeg-master-latest-win64-gpl";
            string dir = Temp(), zip = Path.Combine(dir, "ffmpeg.zip");
            Download("ffmpeg", "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/" + name + ".zip", zip);
            Progress("ffmpeg", "unpacking");
            string files = Path.Combine(dir, "files");
            ZipFile.ExtractToDirectory(zip, files);
            string exe = Directory.GetFiles(files, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
            if (exe == null) return "ffmpeg.exe wasn't in the download";
            Directory.CreateDirectory(Tools);
            string dest = Path.Combine(Tools, "ffmpeg.exe");
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(exe, dest);
            try { Directory.Delete(dir, true); } catch { }
            return null;
        }
    }

    // The program used to be called App to Mic. Its folders are moved to the new names on the first start:
    // %APPDATA%\AppToMic (settings, layout, profiles), %LOCALAPPDATA%\AppToMic (tools), and the speech engine
    // (several GB) from an "AppToMic" folder next to this program's folder, so nothing is downloaded again.
    static class Renamed
    {
        public static void MoveOldFolders()
        {
            foreach (var root in new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData })
            {
                try
                {
                    string b = Environment.GetFolderPath(root), old = Path.Combine(b, "AppToMic"), now = Path.Combine(b, "AudioNodes");
                    if (!Directory.Exists(now) && Directory.Exists(old)) Directory.Move(old, now);
                }
                catch { }
            }
            try
            {
                string engine = Path.Combine(AppHome.Dir, "engine");
                if (Directory.Exists(Path.Combine(engine, "python"))) return;   // this copy has its own engine already
                string parent = Path.GetDirectoryName(AppHome.Dir);
                if (parent == null) return;
                foreach (var oldDir in new[] { Path.Combine(parent, "AppToMic"), Path.Combine(parent, "App to Mic") })
                {
                    string oldEngine = Path.Combine(oldDir, "engine");
                    if (!Directory.Exists(Path.Combine(oldEngine, "python")) || string.Equals(Path.GetFullPath(oldEngine), Path.GetFullPath(engine), StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(engine);
                    foreach (var sub in new[] { "python", "models", "downloads" })
                    {
                        string from = Path.Combine(oldEngine, sub), to = Path.Combine(engine, sub);
                        if (Directory.Exists(from) && !Directory.Exists(to)) Directory.Move(from, to);
                    }
                    return;
                }
            }
            catch { }
        }
    }
}
