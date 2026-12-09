// "Speech engine" window: shows what the offline speech engine install (engine/setup.sh) is doing and can stop it.
// The install itself starts by itself when a node needs the engine (Platform/Installer.cs calls RunInstall).
// A stopped download carries on where it was the next time.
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
        readonly Btn install = new Btn("Stop");
        readonly TextBlock note = Skin.Label("", Skin.Dim), prog = Skin.Label("", Skin.Dim);
        readonly TextBox logBox = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily("monospace"), FontSize = 12 };
        readonly DispatcherTimer refresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        int shownLines = -1;

        public SpeechSetupWindow()
        {
            Title = "Speech engine"; Width = 640; Height = 480; ShowInTaskbar = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Skin.Apply(this);
            note.TextWrapping = TextWrapping.Wrap; prog.TextTrimming = TextTrimming.CharacterEllipsis;

            var top = new StackPanel { Margin = new Thickness(12), Spacing = 6 };
            top.Children.Add(Skin.Label("Offline speech engine", null, Skin.FontSize, true));
            top.Children.Add(Skin.Label("Needed by Speech to text, Translate, Text to speech and Language detect. It runs on this computer only; nothing is sent anywhere.", Skin.Dim));
            ((TextBlock)top.Children[1]).TextWrapping = TextWrapping.Wrap;
            top.Children.Add(sttState); top.Children.Add(extrasState);
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            bar.Children.Add(install); bar.Children.Add(prog);
            top.Children.Add(bar); top.Children.Add(note);

            install.Click += delegate { Stop(); };

            var root = new DockPanel();
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);
            logBox.Margin = new Thickness(12, 0, 12, 12);
            root.Children.Add(logBox);
            Content = root;

            refresh.Tick += delegate { Fill(); };
            Opened += delegate { Fill(); refresh.Start(); };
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
            install.IsVisible = busy;
            lock (log)
            {
                prog.Text = busy ? progress : "";
                if (log.Count != shownLines)
                {
                    shownLines = log.Count;
                    logBox.Text = string.Join("\n", log);
                    logBox.CaretIndex = logBox.Text.Length;
                }
                if (busy) Say("Installing. This downloads several GB and can take a while; you can close this window, it keeps going.", Skin.Dim);
                else if (lastExit == 0) Say("Done. The speech nodes work now.", Skin.Good);
                else if (lastExit == -2) Say("Stopped. It carries on (finished downloads are kept) the next time Audio Nodes starts with a speech node in the layout.", Skin.Dim);
                else if (lastExit != null) Say("The install stopped with an error (see the last lines below). It's tried again the next time Audio Nodes starts; finished downloads are kept.", Skin.Bad);
                else if (!SttInstalled) Say("It installs by itself when you add Speech to text, Language detect or Translate.", Skin.Dim);
                else Say("", Skin.Dim);
            }
        }

        // Runs the install (on the calling thread, which it blocks) and returns null when it worked, else why not.
        // progress gets the download progress as it goes.
        public static string RunInstall(bool all, Action<string> report)
        {
            if (running != null) return "an install is already running";
            string script = Path.Combine(SpeechEngine.Shipped, "setup.sh");
            if (!File.Exists(script)) return "the installer (engine/setup.sh) is missing from the program's folder";
            long needGb = all ? 10 : 6;
            try
            {
                Directory.CreateDirectory(AppPaths.Data);
                long free = new DriveInfo(Path.GetFullPath(AppPaths.Data)).AvailableFreeSpace / (1L << 30);
                if (free < needGb && !(SttInstalled && !all)) return "not enough disk space: about " + needGb + " GB is needed, " + free + " GB is free";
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
            catch (Exception e) { return "couldn't start the installer: " + e.Message; }
            p.StandardInput.Close();
            lock (log) { log.Clear(); progress = ""; lastExit = null; }
            running = p;
            DataReceivedEventHandler take = (s, e) =>
            {
                if (e.Data == null) return;
                Add(e.Data);
                string pr; lock (log) pr = progress.Length > 0 ? progress : log.Count > 0 ? log[log.Count - 1] : "";
                if (report != null && pr.Length > 0) report(pr.Length > 90 ? pr.Substring(0, 90) + "…" : pr);
            };
            p.OutputDataReceived += take; p.ErrorDataReceived += take;
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            p.WaitForExit();
            int code;
            lock (log) { if (lastExit != -2) lastExit = p.ExitCode; code = lastExit.Value; }
            running = null;
            if (code == 0) return null;
            if (code == -2) return "stopped";
            string last; lock (log) last = log.Count > 0 ? log[log.Count - 1] : "";
            return "the installer stopped with an error" + (last.Length > 0 ? " (" + last + ")" : "") + "; see \"Speech engine\" at the top";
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

        // also called when Audio Nodes quits, so no install is left running unseen
        public static void StopInstall()
        {
            var p = running;
            if (p == null) return;
            lock (log) lastExit = -2;
            try { p.Kill(true); } catch { }
        }
    }
}
