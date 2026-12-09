// "Virtual cables" window: which VB-Audio cables are installed (up to 5: CABLE, CABLE-A … CABLE-D),
// installing the free VB-CABLE, and installing A+B / C+D from the zip VB-Audio gives you after checkout
// (those two are "pay what you want" and can only be obtained from their shop).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Windows.Forms;

namespace AppToMic
{
    class CablesWindow : Form
    {
        static readonly string[] Slots = { "CABLE", "CABLE-A", "CABLE-B", "CABLE-C", "CABLE-D" };
        readonly Action installFree;
        readonly FlowLayoutPanel list = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true, Padding = new Padding(12) };
        readonly Label note = new Label { Dock = DockStyle.Bottom, AutoSize = false, Height = 44, Padding = new Padding(12, 0, 12, 0), TextAlign = ContentAlignment.MiddleLeft };
        readonly System.Windows.Forms.Timer refresh = new System.Windows.Forms.Timer { Interval = 2000 };

        public CablesWindow(Action installFreeCable)
        {
            installFree = installFreeCable;
            Text = "Virtual cables"; Size = new Size(520, 430); StartPosition = FormStartPosition.CenterParent;
            MinimizeBox = false; ShowInTaskbar = false; Font = new Font("Segoe UI", 9.5f);
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, Padding = new Padding(8), WrapContents = true };
            var free = new Button { Text = "Install VB-CABLE (free)", AutoSize = true, MinimumSize = new Size(0, 30) };
            free.Click += delegate { installFree(); };
            var shop = new Button { Text = "Get A+B / C+D (vb-audio.com)", AutoSize = true, MinimumSize = new Size(0, 30) };
            shop.Click += delegate { try { Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true }); } catch { } };
            var fromZip = new Button { Text = "Install from downloaded zip…", AutoSize = true, MinimumSize = new Size(0, 30) };
            fromZip.Click += delegate { InstallFromZip(); };
            var many = new Button { Text = "Free, up to 32: Virtual-Cables (GitHub)", AutoSize = true, MinimumSize = new Size(0, 30) };
            many.Click += delegate { try { Process.Start(new ProcessStartInfo("https://github.com/tarekwasfy01/Virtual-Cables/releases") { UseShellExecute = true }); } catch { } };
            bar.Controls.Add(free); bar.Controls.Add(shop); bar.Controls.Add(fromZip); bar.Controls.Add(many);
            Controls.Add(list); Controls.Add(note); Controls.Add(bar);
            Theme.Apply(this);
            note.ForeColor = SystemColors.GrayText;
            refresh.Tick += delegate { Fill(); };
            Shown += delegate { Fill(); refresh.Start(); };
            FormClosed += delegate { refresh.Dispose(); };
        }

        string shown;

        void Fill()
        {
            var renders = Audio.GetDevices(Audio.RENDER);
            var raw = AppOutputNode.CableList(false);   // the drivers' own names: what names given here are kept under
            var names = AppOutputNode.CableNames();
            Func<string, Option> pairOf = slot => raw.FirstOrDefault(o => o.Label.Equals(slot, StringComparison.OrdinalIgnoreCase) || o.Label.StartsWith(slot + " (", StringComparison.OrdinalIgnoreCase));
            string key = string.Join("|", Slots.Select(sl => sl + "=" + renders.Any(d => d.Name.StartsWith(sl + " Input", StringComparison.OrdinalIgnoreCase))))
                         + "|" + string.Join("|", raw.Select(o => o.Label)) + "|" + string.Join("|", names.Select(kv => kv.Key + "=" + kv.Value));
            if (key == shown) return;   // rebuilt only when something changed, so buttons don't vanish under the mouse
            shown = key;
            list.SuspendLayout();
            list.Controls.Clear();
            list.Controls.Add(new Label { Text = "VB-Audio cables", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 0, 0, 6) });
            var mine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var slot in Slots)
            {
                bool have = renders.Any(d => d.Name.StartsWith(slot + " Input", StringComparison.OrdinalIgnoreCase));
                string pack = slot == "CABLE" ? "VB-CABLE (free)" : slot == "CABLE-A" || slot == "CABLE-B" ? "VB-CABLE A+B" : "VB-CABLE C+D";
                var pair = have ? pairOf(slot) : null;
                if (pair != null) mine.Add(pair.Label);
                AddRow(have ? "✓  " + slot + "    installed" : "–  " + slot + "    not installed (" + pack + ")", have, pair == null ? null : pair.Label, names);
            }
            var others = raw.Where(o => !mine.Contains(o.Label)).ToList();
            if (others.Count > 0)
            {
                list.Controls.Add(new Label { Text = "Other virtual cables found", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(0, 12, 0, 6) });
                foreach (var o in others) AddRow("✓  " + o.Label, true, o.Label, names);
            }
            list.ResumeLayout();
            if (note.Text.Length == 0) note.Text = "Each app you give its own microphone (App output) needs its own cable. A+B and C+D are paid (from €5) at VB-Audio; Virtual-Cables is a free third-party project you install yourself.";
        }

        // Install A+B or C+D (or VB-CABLE) from a zip downloaded from VB-Audio. Only installers signed by VB-Audio are run.
        void InstallFromZip()
        {
            string zip;
            using (var d = new OpenFileDialog { Title = "Choose the VB-CABLE zip from VB-Audio", Filter = "VB-Audio package (*.zip)|*.zip" })
            {
                d.InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                if (d.ShowDialog(this) != DialogResult.OK) return;
                zip = d.FileName;
            }
            note.ForeColor = SystemColors.GrayText; note.Text = "Unpacking…";
            var th = new Thread(() =>
            {
                string msg; Color col = Theme.Good;
                try
                {
                    string dir = Path.Combine(Path.GetTempPath(), "AppToMic_cable_" + Guid.NewGuid().ToString("N"));
                    ZipFile.ExtractToDirectory(zip, dir);
                    // A+B and C+D zips hold one installer per processor type, sometimes for several packs: one per pack name,
                    // the one fitting this Windows
                    var all = Directory.GetFiles(dir, "*Setup*.exe", SearchOption.AllDirectories);
                    var setups = all.GroupBy(x => System.Text.RegularExpressions.Regex.Replace(Path.GetFileNameWithoutExtension(x), @"_?(x64|arm64)$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).ToLowerInvariant())
                                    .Select(g => Machine.PickSetup(g)).Where(x => x != null).OrderBy(x => x).ToList();
                    if (setups.Count == 0) throw new Exception("no installer found in that zip");
                    foreach (var s in setups)
                    {
                        if (!SignedByVbAudio(s)) throw new Exception(Path.GetFileName(s) + " isn't signed by VB-Audio; not running it");
                        Say("Running " + Path.GetFileName(s) + ": click \"Install Driver\", then close it.", Theme.Warn);
                        var p = Process.Start(new ProcessStartInfo(s) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(s) });
                        if (p != null) p.WaitForExit();
                    }
                    msg = "Done. New cables show up here within a few seconds (if not, restart the PC).";
                }
                catch (Win32Exception e) { msg = e.NativeErrorCode == 1223 ? "Install cancelled." : "Install failed: " + e.Message; col = Theme.Bad; }
                catch (Exception e) { msg = "Install failed: " + e.Message; col = Theme.Bad; }
                Say(msg, col);
            }) { IsBackground = true };
            th.Start();
        }

        // one cable: its state, the name given to it in App to Mic, and Rename (names live in App to Mic only:
        // Windows and other apps keep showing the driver's own name)
        void AddRow(string text, bool have, string cable, Dictionary<string, string> names)
        {
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(8, 0, 0, 0) };
            string given;
            if (cable != null && names.TryGetValue(cable, out given)) text += "    called \"" + given + "\"";
            row.Controls.Add(new Label { Text = text, AutoSize = true, ForeColor = have ? Theme.Good : SystemColors.GrayText, Margin = new Padding(0, 6, 8, 0) });
            if (cable != null)
            {
                var b = new Button { Text = "Rename", AutoSize = true, MinimumSize = new Size(0, 24) };
                b.Click += delegate
                {
                    string now; names.TryGetValue(cable, out now);
                    var name = Theme.Prompt(this, "Name for " + cable + "  (empty: its own name)", now ?? "", "Rename");
                    if (name == null) return;
                    AppOutputNode.SetCableName(cable, name);
                    Say(name.Trim().Length > 0 ? "Renamed. App output nodes show \"" + name.Trim() + "\" (other apps still see the driver's name)." : "Back to its own name.", Theme.Good);
                    Fill();
                };
                row.Controls.Add(b);
            }
            list.Controls.Add(row);
        }

        void Say(string text, Color c)
        {
            if (IsDisposed) return;
            if (InvokeRequired) { try { BeginInvoke((Action)(() => Say(text, c))); } catch { } return; }
            note.ForeColor = c; note.Text = text;
        }

        static bool SignedByVbAudio(string file)
        {
            try
            {
                var subject = X509Certificate.CreateFromSignedFile(file).Subject;
                return subject.IndexOf("Burel", StringComparison.OrdinalIgnoreCase) >= 0 || subject.IndexOf("VB-Audio", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { return false; }
        }
    }
}
