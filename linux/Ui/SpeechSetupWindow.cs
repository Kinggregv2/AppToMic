// "Speech engine" window: installs the offline speech engine (engine/setup.sh) without a terminal,
// shows what it is doing, and can stop it. A stopped download carries on where it was the next time.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AppToMic
{
    class SpeechSetupWindow : Window
    {
        static Process running;                     // one install at a time, even if the window is closed and opened again
        static readonly List<string> log = new List<string>();
        static string progress = "";
        static int? lastExit;

        readonly TextBlock sttState = Skin.Label(""), extrasState = Skin.Label("");
        readonly CheckBox extras = new CheckBox { Content = "Also translation and text-to-speech voices (about 4 GB more)" };
        readonly Btn install = new Btn("Install");
        readonly TextBlock note = Skin.Label("", Skin.Dim), prog = Skin.Label("", Skin.Dim);
        readonly TextBox logBox = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("monospace"), FontSize = 12 };
        readonly DispatcherTimer refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        int shownLines = -1;

        public SpeechSetupWindow()
        {
            Title = "Speech engine"; Width = 640; Height = 480; ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Skin.Apply(this);
            extras.Foreground = Skin.Text.ToBrush();
            note.TextWrapping = TextWrapping.Wrap; prog.TextTrimming = TextTrimming.CharacterEllipsis;

            var top = new StackPanel { Margin = new Thickness(12), Spacing = 6 };
            top.Children.Add(Skin.Label("Offline speech engine", null, Skin.FontSize, true));
            top.Children.Add(Skin.Label("Needed by Speech to text, Translate, Text to speech and Language detect. It runs on this computer only; nothing is sent anywhere.", Skin.Dim));
            ((TextBlock)top.Children[1]).TextWrapping = TextWrapping.Wrap;
            top.Children.Add(sttState); top.Children.Add(extrasState); top.Children.Add(extras);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            bar.Children.Add(install); bar.Children.Add(prog);
            top.Children.Add(bar); top.Children.Add(note);

            install.Click += delegate { if (running != null) Stop(); else Start(); };

            var root = new DockPanel();
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);
            logBox.Margin = new Thickness(12, 0, 12, 12);
            root.Children.Add(logBox);
            Content = root;

            refresh.Tick += delegate { Fill(); };
            Opened += delegate { extras.IsChecked = ExtrasInstalled; Fill(); refresh.Start(); };
            Closed += delegate { refresh.Stop(); };
        }

        static string Model(string name) { return Path.Combine(SpeechEngine.Dir, "models", name, "model.bin"); }
        static bool SttInstalled { get { return SpeechEngine.Installed && File.Exists(Model("whisper-large-v3")); } }
        static bool ExtrasInstalled { get { return SttInstalled && File.Exists(Model("nllb-200-3.3B")); } }
        static bool Has(string tool) { return Sh.Run("sh", "-c", "command -v " + tool) is string o && o.Trim().Length > 0; }

        void Say(string text, Color c) { note.Foreground = c.ToBrush(); note.Text = text; }

        void Fill()
        {
            bool busy = running != null;
            sttState.Text = (SttInstalled ? "✓  " : "–  ") + "Speech to text (Whisper large-v3, about 5 GB): " + (SttInstalled ? "installed" : "not installed");
            sttState.Foreground = (SttInstalled ? Skin.Good : Skin.Dim).ToBrush();
            extrasState.Text = (ExtrasInstalled ? "✓  " : "–  ") + "Translation and voices: " + (ExtrasInstalled ? "installed" : "not installed");
            extrasState.Foreground = (ExtrasInstalled ? Skin.Good : Skin.Dim).ToBrush();
            install.Content = busy ? "Stop" : SttInstalled && (ExtrasInstalled || extras.IsChecked != true) ? "Install again / update" : "Install";
            extras.IsEnabled = !busy;
            lock (log)
            {
                prog.Text = busy ? progress : "";
                if (log.Count != shownLines)
                {
                    shownLines = log.Count;
                    logBox.Text = string.Join("\n", log);
                    logBox.CaretIndex = logBox.Text.Length;
                }
                if (!busy && lastExit != null)
                {
                    if (lastExit == 0) Say("Done. The speech nodes work now.", Skin.Good);
                    else if (lastExit == -2) Say("Stopped. Press Install to carry on: finished downloads are kept.", Skin.Dim);
                    else Say("The install stopped with an error (see the last lines below). Press Install to try again; finished downloads are kept.", Skin.Bad);
                    lastExit = null;
                }
            }
        }

        void Start()
        {
            string script = Path.Combine(SpeechEngine.Shipped, "setup.sh");
            if (!File.Exists(script)) { Say("The installer (engine/setup.sh) is missing from the program's folder.", Skin.Bad); return; }
            if (!Has("python3") && !Has("uv")) { Say(OperatingSystem.IsMacOS() ? "Python is needed first.  In Terminal: xcode-select --install   (or: brew install python)" : "Python is needed first.  Arch: sudo pacman -S python    Debian/Ubuntu: sudo apt install python3-venv    Fedora: sudo dnf install python3", Skin.Bad); return; }
            int venvOk;
            if (!Has("uv") && (Sh.Run(out venvOk, "python3", "-c", "import venv, ensurepip") == null || venvOk != 0))
            { Say("Python's venv module is missing.  Debian/Ubuntu: sudo apt install python3-venv", Skin.Bad); return; }
            if (!Has("curl")) { Say(OperatingSystem.IsMacOS() ? "curl is missing (it normally comes with macOS)" : "curl is needed first.  Arch: sudo pacman -S curl    Debian/Ubuntu: sudo apt install curl    Fedora: sudo dnf install curl", Skin.Bad); return; }
            bool all = extras.IsChecked == true;
            long needGb = all ? 10 : 6;
            try
            {
                Directory.CreateDirectory(AppPaths.Data);
                long free = new DriveInfo(Path.GetFullPath(AppPaths.Data)).AvailableFreeSpace / (1L << 30);
                if (free < needGb && !(SttInstalled && !all))
                { Say("Not enough disk space: about " + needGb + " GB is needed, " + free + " GB is free.", Skin.Bad); return; }
            }
            catch { }

            var psi = new ProcessStartInfo("bash")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
            };
            psi.ArgumentList.Add(script);
            if (all) psi.ArgumentList.Add("--extras");
            psi.Environment["PYTHONUNBUFFERED"] = "1";
            Process p;
            try { p = Process.Start(psi); }
            catch (Exception e) { Say("Couldn't start the installer: " + e.Message, Skin.Bad); return; }
            p.StandardInput.Close();
            lock (log) { log.Clear(); progress = ""; lastExit = null; }
            running = p;
            p.EnableRaisingEvents = true;
            DataReceivedEventHandler take = (s, e) => { if (e.Data != null) Add(e.Data); };
            p.OutputDataReceived += take; p.ErrorDataReceived += take;
            p.Exited += delegate
            {
                p.WaitForExit();   // let the output readers finish
                lock (log) { if (lastExit != -2) lastExit = p.ExitCode; }
                running = null;
            };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            Say("Installing. This downloads several GB and can take a while; you can close this window, it keeps going.", Skin.Dim);
            Fill();
        }

        // curl's progress meter redraws one line with \r: shown next to the button instead of filling the log
        static void Add(string text)
        {
            foreach (var part in text.Split('\r'))
            {
                string t = part.TrimEnd();
                if (t.Length == 0) continue;
                lock (log)
                {
                    string s = t.TrimStart();
                    if (s.Length > 0 && char.IsDigit(s[0]) && t.Length > s.Length) { progress = "Downloading: " + ProgressText(s); continue; }
                    if (s.StartsWith("% Total") || s.StartsWith("Dload")) continue;
                    log.Add(t);
                    if (log.Count > 500) log.RemoveRange(0, log.Count - 500);
                }
            }
        }

        // " 42 3017M   42 1268M    0     0  25.1M      0  0:02:00  0:00:50  0:01:10 26.0M" → "42 % of 3017M, 0:01:10 left"
        static string ProgressText(string line)
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            return f.Length >= 11 ? f[0] + " % of " + f[1] + ", " + f[10] + " left" : line;
        }

        void Stop() { StopInstall(); }

        // also called when App to Mic quits, so no install is left running unseen
        public static void StopInstall()
        {
            var p = running;
            if (p == null) return;
            lock (log) lastExit = -2;
            try { p.Kill(true); } catch { }
        }
    }
}
