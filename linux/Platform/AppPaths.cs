// Where things live on Linux and macOS (the Windows build uses %APPDATA%\AudioNodes and the folder of the .exe).
// macOS: settings, layout, speech engine and downloads all in ~/Library/Application Support/AudioNodes.
// The program used to be called App to Mic: its folders (…/AppToMic) are moved to the new names on the first start.
using System;
using System.Diagnostics;
using System.IO;

namespace AppToMic
{
    static class AppPaths
    {
        static string Home { get { return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile); } }

        static string Xdg(string variable, string fallback)
        {
            string v = Environment.GetEnvironmentVariable(variable);
            return string.IsNullOrEmpty(v) ? Path.Combine(Home, fallback) : v;
        }

        static string MacSupport { get { return Moved(Path.Combine(Home, "Library", "Application Support", "AppToMic"), Path.Combine(Home, "Library", "Application Support", "AudioNodes")); } }

        // the folder under its new name, after moving the old one there if only that exists
        static string Moved(string old, string now)
        {
            try { if (!Directory.Exists(now) && Directory.Exists(old)) Directory.Move(old, now); } catch { }
            return now;
        }

        // settings and the autosaved layout: ~/.config/AudioNodes
        public static readonly string Config = OperatingSystem.IsMacOS() ? MacSupport : Moved(Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "AppToMic"), Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "AudioNodes"));
        // downloaded things (speech engine, models, voices): ~/.local/share/AudioNodes
        public static readonly string Data = OperatingSystem.IsMacOS() ? MacSupport : Moved(Path.Combine(Xdg("XDG_DATA_HOME", Path.Combine(".local", "share")), "AppToMic"), Path.Combine(Xdg("XDG_DATA_HOME", Path.Combine(".local", "share")), "AudioNodes"));
        // the folder the program itself is in
        public static readonly string Program = AppContext.BaseDirectory;
        public static string Documents
        {
            get
            {
                string d = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                return string.IsNullOrEmpty(d) || d == Home ? Path.Combine(Home, "Documents") : d;
            }
        }

        // Our tools folder first. macOS: an app started from Finder or the Dock gets a short PATH without Homebrew's folders, so the tools
        // installed with Homebrew (ffmpeg, yt-dlp, python…) wouldn't be found. Called once at start.
        public static void AddToolFolders()
        {
            string path = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin:/usr/sbin:/sbin";
            // our own tools folder (yt-dlp downloaded by the installer) comes first
            var dirs = OperatingSystem.IsMacOS() ? new[] { "/usr/local/bin", "/opt/homebrew/bin", Path.Combine(Data, "tools") } : new[] { Path.Combine(Data, "tools") };
            try { Directory.CreateDirectory(Path.Combine(Data, "tools")); } catch { }   // filled later by the installer
            foreach (var dir in dirs)
                if (Directory.Exists(dir) && Array.IndexOf(path.Split(':'), dir) < 0) path = dir + ":" + path;
            Environment.SetEnvironmentVariable("PATH", path);
        }

        // Show a folder or file in the desktop's file manager / default app.
        public static void Open(string path)
        {
            try
            {
                var psi = new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
            }
            catch { }
        }
    }
}
