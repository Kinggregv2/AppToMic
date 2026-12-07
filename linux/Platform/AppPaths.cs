// Where things live on Linux (the Windows build used %APPDATA%\AppToMic and the folder of the .exe).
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

        // settings and the autosaved layout: ~/.config/AppToMic
        public static readonly string Config = Path.Combine(Xdg("XDG_CONFIG_HOME", ".config"), "AppToMic");
        // downloaded things (speech engine, models, voices): ~/.local/share/AppToMic
        public static readonly string Data = Path.Combine(Xdg("XDG_DATA_HOME", Path.Combine(".local", "share")), "AppToMic");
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

        // Show a folder or file in the desktop's file manager / default app.
        public static void Open(string path)
        {
            try
            {
                var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false, CreateNoWindow = true };
                psi.ArgumentList.Add(path);
                Process.Start(psi);
            }
            catch { }
        }
    }
}
