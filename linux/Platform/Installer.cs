// Installs what a node needs the moment it's needed (Linux and macOS), so there are no install buttons:
//   ffmpeg          the distribution's package (Linux, asks for the password once) / Homebrew (macOS)
//   yt-dlp          the latest standalone program from yt-dlp's GitHub releases, into our own tools folder
//                   (no password; the distributions' copies are often too old for YouTube)
//   v4l2loopback    the virtual camera's kernel module (Linux): package + loading it with our camera's name,
//                   also on every start of the computer
//   gstreamer       screen capture on Wayland: GStreamer with its PipeWire plugin, and the desktop portal
//   speech          the offline speech engine (engine/setup.sh), first its own needs (python venv, curl)
//   speech-extras   the same with translation and voices
// Each thing is tried once per run; a failure shows on the node that needs it, with the reason.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;

namespace AppToMic
{
    static class Installer
    {
        public static readonly string Tools = Path.Combine(AppPaths.Data, "tools");
        public static string FfmpegExe { get { return "ffmpeg"; } }
        static readonly Dictionary<string, string> state = new Dictionary<string, string>();   // need → "Installing …" / failure text
        static readonly HashSet<string> busy = new HashSet<string>(), failed = new HashSet<string>();
        static readonly Dictionary<string, KeyValuePair<long, bool>> haveCache = new Dictionary<string, KeyValuePair<long, bool>>();
        public static event Action<string> Installed;   // (any thread) something finished installing: nodes should start again

        static string Label(string need)
        {
            switch (need)
            {
                case "ffmpeg": return "ffmpeg";
                case "yt-dlp": return "yt-dlp";
                case "v4l2loopback": return "the virtual camera (v4l2loopback)";
                case "gstreamer": return "screen capture for Wayland (GStreamer)";
                case "speech": return "the speech engine (about 5 GB)";
                case "speech-extras": return "translation and voices (about 4 GB more)";
            }
            return need;
        }

        // what to show on a node instead of its own message while something it needs is being installed / failed
        public static string StatusFor(Node n)
        {
            var needs = n.Needs;
            if (needs == null) return null;
            lock (state)
                foreach (var need in needs) { string s; if (state.TryGetValue(need, out s)) return s; }
            return null;
        }

        static bool Wayland
        {
            get
            {
                return Environment.GetEnvironmentVariable("APPTOMIC_SCREEN") != "x11"
                    && (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) || Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland");
            }
        }

        static bool OnPath(string tool) { var o = Sh.Run("sh", "-c", "command -v " + tool); return o != null && o.Trim().Length > 0; }
        static string Model(string name) { return Path.Combine(SpeechEngine.Dir, "models", name, "model.bin"); }

        public static bool Have(string need)
        {
            lock (haveCache)
            {
                KeyValuePair<long, bool> c;
                if (haveCache.TryGetValue(need, out c) && c.Value && Fx.Ms() - c.Key < 60000) return true;
            }
            bool have;
            switch (need)
            {
                case "ffmpeg": have = OnPath("ffmpeg"); break;
                case "yt-dlp": have = OnPath("yt-dlp"); break;
                case "v4l2loopback": have = OperatingSystem.IsMacOS() || VirtualCamNode.Devices().Count > 0; break;
                // every element the Wayland capture pipeline uses (Screen.cs): pipewiresrc (PipeWire plugin),
                // videoconvert (plugins-base), y4menc (plugins-good)
                case "gstreamer": have = OperatingSystem.IsMacOS() || !Wayland
                                        || (OnPath("gst-launch-1.0") && Sh.Run("sh", "-c", "gst-inspect-1.0 pipewiresrc >/dev/null 2>&1 && gst-inspect-1.0 videoconvert >/dev/null 2>&1 && gst-inspect-1.0 y4menc >/dev/null 2>&1 && echo yes") is string g && g.Contains("yes")); break;
                case "speech": have = SpeechEngine.Installed && File.Exists(Model("whisper-large-v3")); break;
                case "speech-extras": have = SpeechEngine.Installed && File.Exists(Model("nllb-200-3.3B")); break;
                default: have = true; break;
            }
            lock (haveCache) haveCache[need] = new KeyValuePair<long, bool>(Fx.Ms(), have);
            return have;
        }

        // Starts installing everything the nodes need that's missing (called when the layout loads or changes).
        public static void EnsureFor(IEnumerable<Node> nodes)
        {
            var needs = new List<string>();
            foreach (var n in nodes) { var ns = n.Needs; if (ns != null) foreach (var x in ns) if (!needs.Contains(x)) needs.Add(x); }
            if (needs.Contains("speech-extras")) needs.Remove("speech");   // the extras install includes it
            foreach (var need in needs) Ensure(need);
        }

        public static void Ensure(string need)
        {
            lock (state) { if (busy.Contains(need) || failed.Contains(need)) return; }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (Have(need)) return;
                lock (state) { if (busy.Contains(need) || failed.Contains(need)) return; busy.Add(need); state[need] = "Installing " + Label(need) + "…"; }
                string err = null;
                try { err = Run(need); }
                catch (Exception e) { err = e.Message; }
                lock (haveCache) haveCache.Remove(need);
                if (err == null && !Have(need)) err = "it still isn't there after installing";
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
            switch (need)
            {
                case "yt-dlp": return YtDlp();
                case "ffmpeg": return Packages(need, Pkg("ffmpeg"));
                case "gstreamer": return Packages(need, Pkg("gstreamer"));
                case "v4l2loopback": return VirtualCamera(VirtualCamNode.WantedName);
                case "speech": return Speech(false);
                case "speech-extras": return Speech(true);
            }
            return "unknown";
        }

        // ---- package managers
        static string Manager()
        {
            if (OperatingSystem.IsMacOS()) return OnPath("brew") ? "brew" : null;
            foreach (var m in new[] { "apt-get", "dnf", "pacman", "zypper" }) if (OnPath(m)) return m;
            return null;
        }

        // package names per manager for what we need
        static string[] Pkg(string what)
        {
            string m = Manager();
            switch (what)
            {
                case "ffmpeg": return new[] { m == "dnf" ? "ffmpeg-free" : "ffmpeg" };
                case "gstreamer":
                    if (m == "apt-get") return new[] { "gstreamer1.0-tools", "gstreamer1.0-plugins-base", "gstreamer1.0-plugins-good", "gstreamer1.0-pipewire", "xdg-desktop-portal" };
                    if (m == "dnf") return new[] { "gstreamer1", "gstreamer1-plugins-base", "gstreamer1-plugins-good", "pipewire-gstreamer", "xdg-desktop-portal" };
                    if (m == "pacman") return new[] { "gstreamer", "gst-plugins-base", "gst-plugins-good", "gst-plugin-pipewire", "xdg-desktop-portal" };
                    return new[] { "gstreamer-plugins-base", "gstreamer-plugins-good", "pipewire-gstreamer", "xdg-desktop-portal" };
                case "python": return m == "apt-get" ? new[] { "python3", "python3-venv", "curl" } : m == "pacman" ? new[] { "python", "curl" } : m == "brew" ? new[] { "python" } : new[] { "python3", "curl" };
            }
            return new[] { what };
        }

        static string InstallCommand(string m, string[] pkgs)
        {
            string list = string.Join(" ", pkgs);
            switch (m)
            {
                case "apt-get": return "export DEBIAN_FRONTEND=noninteractive; apt-get install -y " + list + " || { apt-get update && apt-get install -y " + list + "; }";
                case "dnf": return "dnf install -y " + list;
                case "pacman": return "pacman -S --needed --noconfirm " + list;
                case "zypper": return "zypper --non-interactive install " + list;
            }
            return null;
        }

        // installs distribution packages; on Linux this asks for the password (pkexec), on macOS Homebrew needs none
        static string Packages(string need, string[] pkgs)
        {
            string m = Manager();
            if (m == null) return OperatingSystem.IsMacOS() ? "Homebrew isn't installed (brew.sh), so " + string.Join(", ", pkgs) + " can't be added automatically" : "no known package manager (apt, dnf, pacman, zypper) found";
            if (m == "brew") return Exec(need, "brew", new[] { "install" }.Concat(pkgs).ToArray());
            return AsRoot(need, InstallCommand(m, pkgs));
        }

        // a shell script as root: pkexec shows the desktop's password prompt
        static string AsRoot(string need, string script)
        {
            if (!OnPath("pkexec")) return "pkexec (polkit) isn't installed, so the password can't be asked for. Run as root:  " + script;
            Progress(need, "waiting for your password…");
            string err = Exec(need, "pkexec", new[] { "/bin/sh", "-c", script });
            if (err != null && (err.Contains("126") || err.Contains("127") || err.Contains("ot authorized") || err.Contains("ismissed"))) return "the password prompt was cancelled";
            return err;
        }

        // runs a program, showing its last line as progress; null when it worked, else what went wrong
        static string Exec(string need, string exe, string[] args)
        {
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            Process p;
            try { p = Process.Start(psi); } catch (Exception e) { return exe + " couldn't start: " + e.Message; }
            string last = "";
            DataReceivedEventHandler take = (s, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                last = e.Data.Trim(); if (last.Length > 100) last = last.Substring(0, 100) + "…";
                Progress(need, last);
            };
            p.OutputDataReceived += take; p.ErrorDataReceived += take;
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            p.WaitForExit();
            int code = p.ExitCode; p.Dispose();
            return code == 0 ? null : "exit code " + code + (last.Length > 0 ? " (" + last + ")" : "");
        }

        // ---- yt-dlp: the standalone build for this machine, kept up to date by yt-dlp itself ("-U")
        static string YtDlp()
        {
            string file;
            if (OperatingSystem.IsMacOS()) file = "yt-dlp_macos";
            else switch (RuntimeInformation.OSArchitecture)
                {
                    case Architecture.X64: file = "yt-dlp_linux"; break;
                    case Architecture.Arm64: file = "yt-dlp_linux_aarch64"; break;
                    case Architecture.Arm: file = "yt-dlp_linux_armv7l"; break;
                    default: return Packages("yt-dlp", new[] { "yt-dlp" });   // no standalone build: the distribution's
                }
            Directory.CreateDirectory(Tools);
            string dest = Path.Combine(Tools, "yt-dlp");
            Download("yt-dlp", "https://github.com/yt-dlp/yt-dlp/releases/latest/download/" + file, dest);
            Sh.Run("chmod", "+x", dest);
            return null;
        }

        public static void Download(string need, string url, string dest)
        {
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(30) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd("AudioNodes");
                using (var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).Result)
                {
                    resp.EnsureSuccessStatusCode();
                    long total = resp.Content.Headers.ContentLength ?? -1, got = 0, shown = 0;
                    string part = dest + ".part";
                    using (var src = resp.Content.ReadAsStreamAsync().Result)
                    using (var f = File.Create(part))
                    {
                        var buf = new byte[1 << 16]; int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            f.Write(buf, 0, n); got += n;
                            if (got - shown > (1 << 20)) { shown = got; Progress(need, "downloading " + (total > 0 ? (got * 100 / total) + " %" : (got >> 20) + " MB")); }
                        }
                    }
                    if (File.Exists(dest)) File.Delete(dest);
                    File.Move(part, dest);
                }
            }
        }

        // ---- the virtual camera: v4l2loopback, loaded now and on every start, under the name the user picked.
        // Also used to rename it (the module is loaded again with the new name).
        public static string VirtualCamera(string name)
        {
            if (OperatingSystem.IsMacOS()) return null;
            string m = Manager();
            string label = (name ?? "").Replace("\"", "").Replace("'", "").Replace("\\", "").Trim();
            if (label.Length == 0) label = "Audio Nodes Camera";
            var script = new List<string>();
            bool hasModule = Sh.Run("sh", "-c", "modinfo v4l2loopback >/dev/null 2>&1 && echo yes") is string o && o.Contains("yes");
            if (!hasModule)
            {
                string[] pkgs;
                if (m == "pacman")
                {   // the module is built for the running kernel: its headers are needed too (linux, linux-lts, linux-zen…)
                    string kpkg = (Sh.Run("sh", "-c", "pacman -Qoq /usr/lib/modules/$(uname -r)/vmlinuz 2>/dev/null") ?? "linux").Trim();
                    pkgs = new[] { "v4l2loopback-dkms", (kpkg.Length > 0 ? kpkg : "linux") + "-headers" };
                }
                else if (m == "apt-get") pkgs = new[] { "v4l2loopback-dkms", "linux-headers-$(uname -r)" };
                else if (m == "dnf") pkgs = new[] { "v4l2loopback" };
                else pkgs = new[] { "v4l2loopback-kmp-default" };
                string cmd = InstallCommand(m, pkgs);
                if (cmd == null) return "no known package manager found";
                if (m == "dnf") cmd = "dnf install -y v4l2loopback || dnf install -y akmod-v4l2loopback";   // official repos, else RPM Fusion
                script.Add(cmd);
            }
            string opts = "options v4l2loopback devices=1 exclusive_caps=1 card_label=\"" + label + "\"";
            script.Add("echo '" + opts + "' > /etc/modprobe.d/audionodes-camera.conf");
            script.Add("echo v4l2loopback > /etc/modules-load.d/audionodes-camera.conf");
            script.Add("modprobe -r v4l2loopback 2>/dev/null; modprobe v4l2loopback devices=1 exclusive_caps=1 card_label=\"" + label + "\"");
            return AsRoot("v4l2loopback", string.Join(" && ", script));
        }

        // gives the virtual camera another name (busy and failure messages show like an install's)
        public static void RenameCamera(string name, Action done)
        {
            lock (state) { if (busy.Contains("v4l2loopback")) return; busy.Add("v4l2loopback"); state["v4l2loopback"] = "Renaming the virtual camera…"; failed.Remove("v4l2loopback"); }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string err;
                try { err = VirtualCamera(name); } catch (Exception e) { err = e.Message; }
                lock (state)
                {
                    busy.Remove("v4l2loopback");
                    if (err == null) state.Remove("v4l2loopback"); else state["v4l2loopback"] = "Couldn't rename the virtual camera: " + err;
                }
                try { done(); } catch { }
            });
        }

        // ---- the speech engine
        static string Speech(bool extras)
        {
            string need = extras ? "speech-extras" : "speech";
            if (!OnPath("uv") && !(OnPath("python3") && Sh.Run("python3", "-c", "import venv, ensurepip; print('ok')") is string ok && ok.Contains("ok") && OnPath("curl")))
            {
                Progress(need, "first Python and curl");
                string e = Packages(need, Pkg("python"));
                if (e != null) return "Python/curl: " + e;
            }
            return SpeechSetupWindow.RunInstall(extras, t => Progress(need, t));
        }
    }
}
