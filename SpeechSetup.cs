// "Speech engine" window: installs the offline speech engine (engine\setup.ps1) without opening PowerShell yourself,
// shows what it is doing, and can stop it. A stopped download carries on where it was the next time.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;

namespace AppToMic
{
    class SpeechSetupWindow : Form
    {
        static Process running;                     // one install at a time, even if the window is closed and opened again
        static readonly List<string> log = new List<string>();
        static string progress = "";
        static int? lastExit;

        readonly Label sttState = new Label { AutoSize = true, Margin = new Padding(0, 4, 0, 0) }, extrasState = new Label { AutoSize = true };
        readonly CheckBox extras = new CheckBox { Text = "Also translation and text-to-speech voices (about 4 GB more)", AutoSize = true };
        readonly Button install = new Button { Text = "Install", AutoSize = true, MinimumSize = new Size(110, 30) };
        readonly Label note = new Label { AutoSize = true, MaximumSize = new Size(600, 0), ForeColor = SystemColors.GrayText };
        readonly Label prog = new Label { AutoSize = true, Margin = new Padding(8, 8, 0, 0), ForeColor = SystemColors.GrayText };
        readonly TextBox logBox = new TextBox { Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, Dock = DockStyle.Fill, Font = new Font("Consolas", 9f) };
        readonly Timer refresh = new Timer { Interval = 500 };
        int shownLines = -1;

        public SpeechSetupWindow()
        {
            Text = "Speech engine"; Size = new Size(660, 500); StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; ShowInTaskbar = false; Font = new Font("Segoe UI", 9.5f);
            var top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Padding = new Padding(12) };
            top.Controls.Add(new Label { Text = "Offline speech engine", AutoSize = true, Font = new Font(Font, FontStyle.Bold) });
            top.Controls.Add(new Label { Text = "Needed by Speech to text, Translate, Text to speech (offline voices) and Language detect. It runs on this computer only; nothing is sent anywhere.", AutoSize = true, MaximumSize = new Size(600, 0), ForeColor = SystemColors.GrayText });
            top.Controls.Add(sttState); top.Controls.Add(extrasState); top.Controls.Add(extras);
            var bar = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
            bar.Controls.Add(install); bar.Controls.Add(prog);
            top.Controls.Add(bar); top.Controls.Add(note);
            install.Click += delegate { if (running != null) StopInstall(); else Start(); };
            var logPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(12, 0, 12, 12) };
            logPanel.Controls.Add(logBox);
            Controls.Add(logPanel); Controls.Add(top);
            Theme.Apply(this);
            logBox.BackColor = Theme.Canvas; logBox.ForeColor = Theme.Text;
            refresh.Tick += delegate { Fill(); };
            Shown += delegate { extras.Checked = ExtrasInstalled; Fill(); refresh.Start(); };
            FormClosed += delegate { refresh.Dispose(); };
        }

        static string Model(string name) { return Path.Combine(SpeechEngine.Dir, "models", name, "model.bin"); }
        static bool SttInstalled { get { return SpeechEngine.Installed && File.Exists(Model("whisper-large-v3")); } }
        static bool ExtrasInstalled { get { return SttInstalled && File.Exists(Model("nllb-200-3.3B")); } }

        void Say(string text, Color c) { note.ForeColor = c; note.Text = text; }

        void Fill()
        {
            bool busy = running != null;
            sttState.Text = (SttInstalled ? "✓  " : "–  ") + "Speech to text (Whisper large-v3, about 5 GB): " + (SttInstalled ? "installed" : "not installed");
            sttState.ForeColor = SttInstalled ? Theme.Good : SystemColors.GrayText;
            extrasState.Text = (ExtrasInstalled ? "✓  " : "–  ") + "Translation and voices: " + (ExtrasInstalled ? "installed" : "not installed");
            extrasState.ForeColor = ExtrasInstalled ? Theme.Good : SystemColors.GrayText;
            install.Text = busy ? "Stop" : SttInstalled && (ExtrasInstalled || !extras.Checked) ? "Install again / update" : "Install";
            extras.Enabled = !busy;
            lock (log)
            {
                prog.Text = busy ? progress : "";
                if (log.Count != shownLines)
                {
                    shownLines = log.Count;
                    logBox.Text = string.Join("\r\n", log);
                    logBox.SelectionStart = logBox.TextLength; logBox.ScrollToCaret();
                }
                if (!busy && lastExit != null)
                {
                    if (lastExit == 0) Say("Done. The speech nodes work now.", Theme.Good);
                    else if (lastExit == -2) Say("Stopped. Press Install to carry on: finished downloads are kept.", SystemColors.GrayText);
                    else Say("The install stopped with an error (see the last lines below). Press Install to try again; finished downloads are kept.", Theme.Bad);
                    lastExit = null;
                }
            }
        }

        void Start()
        {
            string script = Path.Combine(SpeechEngine.Dir, "setup.ps1");
            if (!File.Exists(script)) { Say("The installer (engine\\setup.ps1) is missing next to AppToMic.exe. Unpack the whole download, not just the program.", Theme.Bad); return; }
            bool all = extras.Checked;
            long needGb = all ? 10 : 6;
            try
            {
                long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(SpeechEngine.Dir))).AvailableFreeSpace / (1L << 30);
                if (free < needGb && !(SttInstalled && !all))
                { Say("Not enough disk space: about " + needGb + " GB is needed, " + free + " GB is free.", Theme.Bad); return; }
            }
            catch { }

            var psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"" + script + "\"" + (all ? " -Extras" : ""))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                WorkingDirectory = SpeechEngine.Dir
            };
            psi.EnvironmentVariables["PYTHONUNBUFFERED"] = "1";
            Process p;
            try { p = Process.Start(psi); }
            catch (Exception e) { Say("Couldn't start the installer: " + e.Message, Theme.Bad); return; }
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
            Say("Installing. This downloads several GB and can take a while; you can close this window, it keeps going.", SystemColors.GrayText);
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
            var f = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            return f.Length >= 11 ? f[0] + " % of " + f[1] + ", " + f[10] + " left" : line;
        }

        // also called when App to Mic quits, so no install is left running unseen. PowerShell's own downloads and
        // pip run as child processes, so the whole tree is ended.
        public static void StopInstall()
        {
            var p = running;
            if (p == null) return;
            lock (log) lastExit = -2;
            try
            {
                var k = Process.Start(new ProcessStartInfo("taskkill.exe", "/T /F /PID " + p.Id) { UseShellExecute = false, CreateNoWindow = true });
                if (k != null) k.WaitForExit(5000);
            }
            catch { try { p.Kill(); } catch { } }
        }
    }
}
