// Main window: toolbar (start/stop, VB-CABLE install) + node editor.
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace AppToMic
{
    class MainForm : Form
    {
        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AudioNodes");
        static readonly string GraphPath = Environment.GetEnvironmentVariable("APPTOMIC_GRAPH") ?? Path.Combine(Dir, "graph.txt");   // override: for testing only

        readonly Engine engine = new Engine();
        Graph graph;
        readonly NodeEditor editor = new NodeEditor();
        readonly Button tabNodes = new Button(), tabControls = new Button(), cablesBtn = new Button(), speechBtn = new Button(), modulesBtn = new Button(), tidyBtn = new Button(), undoBtn = new Button(), redoBtn = new Button(), profileBtn = new Button(), importBtn = new Button(), exportBtn = new Button();
        readonly FlowLayoutPanel controlsPage = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, Padding = new Padding(16), Visible = false };
        readonly Label noControls = new Label { AutoSize = true, Margin = new Padding(4) };
        readonly System.Windows.Forms.Timer controlsTick = new System.Windows.Forms.Timer { Interval = 250 };
        Label help;
        readonly Label status = new Label();
        readonly System.Windows.Forms.Timer watch = new System.Windows.Forms.Timer { Interval = 2000 };
        readonly System.Windows.Forms.Timer saveSoon = new System.Windows.Forms.Timer { Interval = 800 };

        public MainForm()
        {
            Text = "Audio Nodes";
            Font = new Font("Segoe UI", 9.5f);
            // numbers wired into settings change option lists on this thread
            Param.OnUi = a => { try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch { } };
            Size = new Size(1200, 720);
            MinimumSize = new Size(640, 400);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            var bar = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(8, 6, 8, 6), WrapContents = false };
            // two pages: the node canvas, and a simple page with every On/off switch as a big button
            tabNodes.Text = "Nodes"; tabControls.Text = "Controls";
            foreach (var b in new[] { tabNodes, tabControls }) { b.AutoSize = true; b.MinimumSize = new Size(90, 30); bar.Controls.Add(b); }
            tabNodes.Click += delegate { ShowPage(false); };
            tabControls.Click += delegate { ShowPage(true); };
            Profiles.Dir = Path.Combine(Dir, "profiles");
            undoBtn.Text = "Undo"; redoBtn.Text = "Redo";
            foreach (var b in new[] { profileBtn, undoBtn, redoBtn }) { b.AutoSize = true; b.MinimumSize = new Size(0, 30); bar.Controls.Add(b); }
            profileBtn.Margin = new Padding(16, 3, 3, 3); undoBtn.Margin = new Padding(16, 3, 3, 3);
            profileBtn.Click += delegate { ShowProfiles(); };
            undoBtn.Click += delegate { Step(history.Undo(), "Undone"); };
            redoBtn.Click += delegate { Step(history.Redo(), "Redone"); };
            autoTick.Tick += delegate { AutoSwitch(); };
            status.AutoSize = true; status.Margin = new Padding(10, 9, 3, 3);
            cablesBtn.Text = "Virtual cables"; cablesBtn.AutoSize = true; cablesBtn.MinimumSize = new Size(0, 30); cablesBtn.Margin = new Padding(16, 3, 3, 3);
            cablesBtn.Click += delegate { using (var w = new CablesWindow()) w.ShowDialog(this); };
            importBtn.Text = "Import…"; exportBtn.Text = "Export…"; modulesBtn.Text = "Premade modules…"; tidyBtn.Text = "Tidy layout";
            speechBtn.Text = "Speech engine"; speechBtn.AutoSize = true; speechBtn.MinimumSize = new Size(0, 30);
            speechBtn.Click += delegate { using (var w = new SpeechSetupWindow()) w.ShowDialog(this); };
            foreach (var b in new[] { modulesBtn, tidyBtn, importBtn, exportBtn }) { b.AutoSize = true; b.MinimumSize = new Size(0, 30); }
            modulesBtn.Click += delegate { ShowModules(); };
            tidyBtn.Click += delegate { ShowPage(false); editor.TidyUp(); };
            importBtn.Margin = new Padding(16, 3, 3, 3);
            importBtn.Click += delegate { ImportLayout(); };
            exportBtn.Click += delegate { ExportLayout(); };
            bar.Controls.Add(cablesBtn); bar.Controls.Add(speechBtn); bar.Controls.Add(modulesBtn); bar.Controls.Add(tidyBtn); bar.Controls.Add(importBtn); bar.Controls.Add(exportBtn); bar.Controls.Add(status);

            help = new Label
            {
                Dock = DockStyle.Bottom, AutoSize = false, Height = 26, Padding = new Padding(8, 0, 8, 0),
                TextAlign = ContentAlignment.MiddleLeft, ForeColor = SystemColors.GrayText,
                Text = "Right-click: add node.   Drag right dot → node: connect.   Drag a value sideways to change it (Shift = fine, double-click = reset).   Del: remove node."
            };

            editor.Dock = DockStyle.Fill;
            Controls.Add(editor); Controls.Add(controlsPage); Controls.Add(help); Controls.Add(bar);
            controlsTick.Tick += delegate { if (controlsPage.Visible) RefreshControls(); };
            controlsTick.Start();
            try { if (File.Exists(OpenCatsFile)) foreach (var l in File.ReadAllLines(OpenCatsFile)) openCats.Add(l); } catch { }

            AppMute.RestoreLeftovers();   // volumes left turned down by a crash
            AppOutputNode.RestoreLeftovers();   // apps whose mic was left switched to a cable by a crash
            // A layout that can't be read (fully) is never just replaced: a copy of the file is kept first.
            try
            {
                graph = File.Exists(GraphPath) ? Graph.Load(GraphPath) : DefaultGraph();
                if (graph.Nodes.Count == 0 && graph.Skipped > 0)
                { loadProblem = "Your layout couldn't be read, so the default one is shown. Copy of the file as it was: " + KeepCopy(); graph = DefaultGraph(); }
                else if (graph.Skipped > 0) loadProblem = graph.Skipped + " line(s) of your layout couldn't be read and were skipped. Copy of the file as it was: " + KeepCopy();
            }
            catch (Exception e)
            {
                loadProblem = "Your layout couldn't be read (" + e.Message + "), so the default one is shown. Copy of the file as it was: " + KeepCopy();
                graph = DefaultGraph();
            }
            editor.Graph = graph;
            editor.Changed += delegate { saveSoon.Stop(); saveSoon.Start(); Installer.EnsureFor(Snapshot()); };
            Installer.Installed += need => { try { BeginInvoke((Action)(() => AfterInstall(need))); } catch { } };
            saveSoon.Tick += delegate { saveSoon.Stop(); Save(); };

            watch.Tick += delegate
            {
                if (!Engine.Running) return;
                foreach (var n in Snapshot()) n.Watch();
            };
            watch.Start();

            Theme.Apply(this);
            ShowPage(false);
            StartEngine();   // always running while the window is open
            Installer.EnsureFor(Snapshot());   // anything the layout's nodes need that isn't on this computer yet
            if (!File.Exists(Profiles.PathOf(Profiles.Current))) try { graph.Save(Profiles.PathOf(Profiles.Current)); } catch { }
            history.Record(graph.ToText());
            UpdateButtons();
            autoTick.Start();
            FormClosing += delegate { Save(); engine.Stop(); AppMute.ReleaseAll(); SpeechEngine.Shutdown(); SpeechSetupWindow.StopInstall(); };
            AppDomain.CurrentDomain.ProcessExit += delegate { AppMute.ReleaseAll(); };
            AppDomain.CurrentDomain.UnhandledException += delegate { AppMute.ReleaseAll(); };
        }

        System.Collections.Generic.List<Node> Snapshot() { lock (graph.Lock) return graph.Nodes.ToList(); }

        // ---------------------------------------------------------------- Controls page
        void ShowPage(bool controls)
        {
            editor.Visible = !controls; help.Visible = !controls; controlsPage.Visible = controls;
            tabNodes.BackColor = controls ? Theme.Raised : Theme.Accent;
            tabControls.BackColor = controls ? Theme.Accent : Theme.Raised;
            if (controls) { RefreshControls(); controlsPage.Focus(); } else editor.Focus();
        }

        // One big button per On/off node and a box per Text input. Something whose green "on" input comes straight
        // from an On/off switch is shown directly below that switch (indented); anything switched off is hidden.
        // Rebuilt when that layout changes, recoloured otherwise.
        string shownKey = null;
        readonly List<Button> switchButtons = new List<Button>();

        void RefreshControls()
        {
            var nodes = Snapshot();
            List<Link> links; lock (graph.Lock) links = graph.Links.ToList();
            Func<Node, bool> controllable = n => n.IsControl;
            Func<Node, int> kindOrder = n => n is OnOffNode ? 0 : n is NumberNode ? 1 : n is LanguageNode ? 2 : 3;   // switches, numbers, languages, text
            // the On/off switch wired into a node's green input, if any
            Func<Node, Node> parentOf = n => links.Where(l => l.To == n && l.Port == 3 && l.From is OnOffNode).Select(l => l.From).FirstOrDefault();
            Func<Node, List<Node>> childrenOf = p => nodes.Where(n => controllable(n) && n.Enabled && parentOf(n) == p)
                                                          .OrderBy(kindOrder).ThenBy(n => n.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
            var roots = nodes.Where(n => controllable(n) && n.Enabled && parentOf(n) == null)
                             .OrderBy(kindOrder).ThenBy(n => n.Title, StringComparer.CurrentCultureIgnoreCase).ToList();

            // layout key: every shown item with its depth
            var sb = new System.Text.StringBuilder();
            Action<Node, int> walk = null;
            walk = (n, depth) => { sb.Append(n.Id).Append(':').Append(depth).Append(':').Append(n.Title).Append('|'); foreach (var c in childrenOf(n)) walk(c, depth + 1); };
            foreach (var r in roots) { sb.Append('[').Append(r.Category).Append(']'); walk(r, 0); }
            foreach (var c in openCats.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) sb.Append("open:").Append(c).Append('|');
            string key = sb.ToString();

            if (key != shownKey)
            {
                shownKey = key;
                controlsPage.SuspendLayout();
                switchButtons.Clear(); langBoxes.Clear(); numberBars.Clear();
                foreach (Control c in controlsPage.Controls.Cast<Control>().ToList()) { controlsPage.Controls.Remove(c); if (c != noControls) c.Dispose(); }
                if (roots.Count == 0)
                {
                    noControls.Text = "Nothing here yet. In Nodes, add Logic → On/off, Numbers → Number, Speech → Language or Inputs → Text input; right-click → Rename… to name it, Controls category… to group it.";
                    noControls.ForeColor = SystemColors.GrayText;
                    controlsPage.Controls.Add(noControls);
                }
                // each top-level item gets a column; whatever it switches is stacked below it
                Func<Node, Control> columnOf = r =>
                {
                    var column = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(4) };
                    Action<Node, int> add = null;
                    add = (n, depth) =>
                    {
                        var ctl = MakeControl(n);
                        ctl.Margin = new Padding(8 + depth * 24, depth == 0 ? 8 : 2, 8, 6);
                        column.Controls.Add(ctl);
                        foreach (var c in childrenOf(n)) add(c, depth + 1);
                    };
                    add(r, 0);
                    return column;
                };
                Control last = null;
                foreach (var r in roots.Where(x => x.Category.Length == 0)) { last = columnOf(r); controlsPage.Controls.Add(last); }

                // categories: a header to open / close each; its controls and the categories inside it below, indented.
                // A closed category's controls aren't built at all.
                Func<string, string, bool> inside = (cat, path) => cat.Equals(path, StringComparison.OrdinalIgnoreCase) || cat.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
                Func<string, string, Control> category = null;
                category = (path, name) =>
                {
                    bool open = openCats.Contains(path);
                    int count = roots.Count(x => inside(x.Category, path));
                    var panel = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = new Padding(0, 6, 0, 2) };
                    var head = new Button { Text = (open ? "▾  " : "▸  ") + name + "   (" + count + ")", TextAlign = ContentAlignment.MiddleLeft, Size = new Size(300, 30), Margin = new Padding(4, 2, 4, 2) };
                    head.Click += delegate
                    {
                        if (!openCats.Remove(path)) openCats.Add(path);
                        try { Directory.CreateDirectory(Dir); File.WriteAllLines(OpenCatsFile, openCats); } catch { }
                        RefreshControls();
                    };
                    panel.Controls.Add(head);
                    if (open)
                    {
                        var own = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(22, 0, 0, 0) };
                        foreach (var r in roots.Where(x => x.Category.Equals(path, StringComparison.OrdinalIgnoreCase))) own.Controls.Add(columnOf(r));
                        if (own.Controls.Count > 0) panel.Controls.Add(own);
                        foreach (var sub in SubCategories(roots, path))
                        {
                            var c = category(path + "/" + sub, sub);
                            c.Margin = new Padding(22, 4, 0, 2);
                            panel.Controls.Add(c);
                        }
                    }
                    return panel;
                };
                foreach (var top in SubCategories(roots, ""))
                {
                    if (last != null) controlsPage.SetFlowBreak(last, true);   // categories start on a line of their own
                    last = category(top, top);
                    controlsPage.Controls.Add(last);
                }
                controlsPage.ResumeLayout();
            }
            foreach (var b in switchButtons) PaintSwitch(b);
            foreach (var c in langBoxes) SyncLanguage(c);
            foreach (var t in numberBars) SyncNumber(t);
        }

        readonly HashSet<string> openCats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly string OpenCatsFile = Path.Combine(Dir, "controls-open.txt");
        readonly List<TrackBar> numberBars = new List<TrackBar>();

        // names of the categories directly inside `path` ("" = top level), in alphabetical order
        static List<string> SubCategories(List<Node> roots, string path)
        {
            var names = new List<string>();
            foreach (var r in roots)
            {
                string c = r.Category;
                if (path.Length > 0) { if (!c.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase)) continue; c = c.Substring(path.Length + 1); }
                if (c.Length == 0) continue;
                string first = c.Split('/')[0];
                if (!names.Contains(first, StringComparer.OrdinalIgnoreCase)) names.Add(first);
            }
            names.Sort(StringComparer.CurrentCultureIgnoreCase);
            return names;
        }

        // Number: name, a slider (0–65535) and a box to type the exact value
        Control MakeNumber(NumberNode node)
        {
            var p = node.Value;
            var box = new FlowLayoutPanel { Size = new Size(452, 84), FlowDirection = FlowDirection.TopDown, WrapContents = false };
            var title = new Label { Text = node.Title, AutoSize = true, Font = new Font(Font.FontFamily, 11f), Margin = new Padding(2, 2, 2, 4) };
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            var bar = new TrackBar { Width = 340, Minimum = (int)p.Min, Maximum = (int)p.Max, SmallChange = 1, LargeChange = Math.Max(1, (int)(p.Max - p.Min) / 64), TickStyle = TickStyle.None, Value = (int)p.Value, Margin = new Padding(0, 0, 8, 0) };
            var input = new TextBox { Width = 100, Text = p.Display(), Margin = new Padding(0, 6, 0, 0) };
            bar.Tag = new object[] { node, input };
            bar.ValueChanged += delegate
            {
                if ((int)p.Value == bar.Value) return;
                p.Value = bar.Value;
                if (!input.Focused) input.Text = p.Display();
                saveSoon.Stop(); saveSoon.Start();
            };
            Action typed = () =>
            {
                int v;
                if (int.TryParse(Num16.Digits(input.Text), out v)) { p.Value = v; bar.Value = (int)p.Value; saveSoon.Stop(); saveSoon.Start(); }   // "50 %" or "50"
                input.Text = p.Display();
            };
            input.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; typed(); } };
            input.LostFocus += delegate { typed(); };
            numberBars.Add(bar);
            row.Controls.Add(bar); row.Controls.Add(input);
            box.Controls.Add(title); box.Controls.Add(row);
            return box;
        }

        // follow changes made in the node editor
        static void SyncNumber(TrackBar t)
        {
            var parts = (object[])t.Tag;
            var node = (NumberNode)parts[0]; var input = (TextBox)parts[1];
            var p = node.Value;
            int v = (int)p.Value;
            if (t.Minimum != (int)p.Min || t.Maximum != (int)p.Max) t.SetRange((int)p.Min, (int)p.Max);   // the slider's ends changed in the node
            if (t.Value != v && !t.Capture) t.Value = Math.Max(t.Minimum, Math.Min(t.Maximum, v));
            if (!input.Focused && input.Text != p.Display()) input.Text = p.Display();
        }

        readonly List<ComboBox> langBoxes = new List<ComboBox>();

        // follow changes made in the node editor
        static void SyncLanguage(ComboBox c)
        {
            if (c.DroppedDown || c.Focused && c.Capture) return;
            var p = ((Node)c.Tag).Params[0];
            for (int i = 0; i < c.Items.Count; i++)
                if (((Option)c.Items[i]).Key == p.Key) { if (c.SelectedIndex != i) c.SelectedIndex = i; return; }
        }

        // Language: name and a list to pick from
        Control MakeLanguage(Node node)
        {
            var p = node.Params[0];
            var box = new FlowLayoutPanel { Size = new Size(260, 84), FlowDirection = FlowDirection.TopDown, WrapContents = false };
            var title = new Label { Text = node.Title, AutoSize = true, Font = new Font(Font.FontFamily, 11f), Margin = new Padding(2, 2, 2, 4) };
            var list = new ComboBox { Width = 240, DropDownStyle = ComboBoxStyle.DropDownList, MaxDropDownItems = 20,
                                      FlatStyle = FlatStyle.Flat, BackColor = Theme.Raised, ForeColor = Theme.Text, Font = new Font(Font.FontFamily, 10f),
                                      Margin = new Padding(2, 4, 2, 2), Tag = node };
            foreach (var o in p.Options()) list.Items.Add(o);
            SyncLanguage(list);
            list.SelectedIndexChanged += delegate
            {
                var o = list.SelectedItem as Option;
                if (o == null || o.Key == p.Key) return;
                p.Key = o.Key; p.Label = o.Label;
                if (p.OnChanged != null) p.OnChanged();
                saveSoon.Stop(); saveSoon.Start();
            };
            langBoxes.Add(list);
            box.Controls.Add(title); box.Controls.Add(list);
            return box;
        }

        Control MakeControl(Node n)
        {
            if (n is LanguageNode) return MakeLanguage(n);
            if (n is NumberNode) return MakeNumber((NumberNode)n);
            var sw = n as OnOffNode;
            if (sw != null)
            {
                var b = new Button { Size = new Size(220, 84), Tag = sw, Font = new Font(Font.FontFamily, 11f) };
                b.Click += delegate
                {
                    sw.Params[0].On = !sw.Params[0].On;
                    saveSoon.Stop(); saveSoon.Start();
                    PaintSwitch(b);
                };
                switchButtons.Add(b);
                return b;
            }
            // Text input: name, a text box and Send (Enter sends too)
            var node = n;
            var box = new FlowLayoutPanel { Size = new Size(452, 84), FlowDirection = FlowDirection.TopDown, WrapContents = false };
            var title = new Label { Text = node.Title, AutoSize = true, Font = new Font(Font.FontFamily, 11f), Margin = new Padding(2, 2, 2, 4) };
            var row = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = new Padding(0) };
            var input = new TextBox { Width = 360, Text = node.Params[0].Key, Margin = new Padding(2, 4, 6, 2) };
            var send = new Button { Text = "Send", AutoSize = true, MinimumSize = new Size(70, 28) };
            Action go = () =>
            {
                node.Params[0].Key = input.Text;
                if (node.Params[0].OnChanged != null) node.Params[0].OnChanged();
                saveSoon.Stop(); saveSoon.Start();
            };
            send.Click += delegate { go(); };
            input.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; go(); } };
            row.Controls.Add(input); row.Controls.Add(send);
            box.Controls.Add(title); box.Controls.Add(row);
            return box;
        }
        static void PaintSwitch(Button b)
        {
            var n = (OnOffNode)b.Tag;
            bool on = n.Params[0].On;
            string text = n.Title + "\n" + (on ? "ON" : "OFF");
            if (b.Text != text) b.Text = text;
            var back = on ? Color.FromArgb(40, 130, 70) : Theme.Raised;
            if (b.BackColor != back) { b.BackColor = back; b.FlatAppearance.MouseOverBackColor = on ? Color.FromArgb(50, 150, 80) : Theme.Raised2; }
        }

        static Graph DefaultGraph()
        {
            var g = new Graph();
            Func<string, float, float, Node> add = (type, x, y) => { var n = NodeTypes.Create(type); n.X = x; n.Y = y; g.Add(n); return n; };
            var mic = add("mic", 0, 0);
            var dn = add("denoise", 270, 0);
            var comp = add("comp", 540, 0);
            var app = add("app", 0, 300);
            var vol = add("gain", 270, 300);
            var outp = add("out", 830, 150);
            g.Connect(mic, dn); g.Connect(dn, comp); g.Connect(comp, outp);
            g.Connect(app, vol); g.Connect(vol, outp);
            return g;
        }

        readonly History history = new History();
        bool restoring;          // an undo/redo/profile switch is being applied: not a new step of its own
        string autoFrom;         // the profile in use before an app switched one in by itself
        readonly System.Windows.Forms.Timer autoTick = new System.Windows.Forms.Timer { Interval = 3000 };

        void Save()
        {
            try { graph.Save(GraphPath); graph.Save(Profiles.PathOf(Profiles.Current)); } catch { }
            if (!restoring) history.Record(graph.ToText());
            UpdateButtons();
        }

        void UpdateButtons()
        {
            undoBtn.Enabled = history.CanUndo; redoBtn.Enabled = history.CanRedo;
            profileBtn.Text = "Profile: " + Profiles.Current.Replace("&", "&&") + " ▾";
        }

        // ---------------------------------------------------------------- undo / redo
        void Step(string text, string what)
        {
            if (text == null) return;
            Graph g;
            try { g = Graph.FromText(text); } catch (Exception e) { SetStatus(what + " failed: " + e.Message, Theme.Bad); return; }
            restoring = true;
            try { ApplyLayout(g, what); } finally { restoring = false; }
            UpdateButtons();
        }

        // ---------------------------------------------------------------- profiles
        void SwitchProfile(string name, string why)
        {
            if (name == Profiles.Current) return;
            Graph g;
            try { g = Graph.Load(Profiles.PathOf(name)); } catch (Exception e) { SetStatus("Couldn't open the profile: " + e.Message, Theme.Bad); return; }
            Save();                       // the profile being left keeps its latest state
            Profiles.Current = name;
            history.Clear();
            restoring = true;
            try { ApplyLayout(g, why); } finally { restoring = false; }
            history.Record(graph.ToText());
            UpdateButtons();
        }

        void ShowProfiles()
        {
            var menu = new ContextMenuStrip { ShowImageMargin = false };
            string cur = Profiles.Current;
            foreach (var p in Profiles.All())
            {
                var name = p;
                menu.Items.Add((name == cur ? "✓  " : "     ") + name.Replace("&", "&&"), null, delegate { autoFrom = null; SwitchProfile(name, "Profile: " + name); });
            }
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Save the layout as a new profile…", null, delegate
            {
                var n = Profiles.Clean(Theme.Prompt(this, "New profile", "", "Save"));
                if (n.Length == 0) return;
                if (File.Exists(Profiles.PathOf(n))) { SetStatus("There's already a profile called \"" + n + "\"", Theme.Bad); return; }
                Save();
                Profiles.Current = n; Save();
                SetStatus("Saved as the profile \"" + n + "\". Changes now go into it.", Theme.Good);
            });
            menu.Items.Add("Rename \"" + cur.Replace("&", "&&") + "\"…", null, delegate
            {
                var n = Profiles.Clean(Theme.Prompt(this, "Rename profile", cur, "Rename"));
                if (n.Length == 0 || n == cur) return;
                if (File.Exists(Profiles.PathOf(n))) { SetStatus("There's already a profile called \"" + n + "\"", Theme.Bad); return; }
                Save(); Profiles.Rename(cur, n); UpdateButtons();
            });
            menu.Items.Add("Switch to \"" + cur.Replace("&", "&&") + "\" by itself while these apps run…", null, delegate
            {
                var apps = Theme.Prompt(this, "Apps that switch to \"" + cur + "\" (program names, comma separated, e.g. discord, obs64)", Profiles.AppsFor(cur), "Save");
                if (apps == null) return;
                Profiles.SetAppsFor(cur, apps);
                SetStatus(apps.Trim().Length > 0 ? "\"" + cur + "\" switches in while " + Profiles.AppsFor(cur) + " runs." : "\"" + cur + "\" no longer switches in by itself.", Theme.Good);
            });
            var others = Profiles.All().Where(x => x != cur).ToList();
            var del = menu.Items.Add("Delete \"" + cur.Replace("&", "&&") + "\"", null, delegate
            {
                if (MessageBox.Show(this, "Delete the profile \"" + cur + "\"? Its layout is gone after this.", "Delete profile", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                SwitchProfile(others[0], "Profile: " + others[0]);
                Profiles.Delete(cur); UpdateButtons();
            });
            del.Enabled = others.Count > 0;
            menu.Closed += delegate { BeginInvoke((Action)menu.Dispose); };
            menu.Show(profileBtn, new Point(0, profileBtn.Height));
        }

        // a profile set to switch in while an app runs; the one before comes back when it closes
        void AutoSwitch()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                string want = Profiles.Wanted();
                try
                {
                    BeginInvoke((Action)(() =>
                    {
                        string cur = Profiles.Current;
                        if (want != null && want != cur) { if (autoFrom == null) autoFrom = cur; SwitchProfile(want, "Profile: " + want + " (an app it's set for started)"); }
                        else if (want == null && autoFrom != null) { string back = autoFrom; autoFrom = null; if (File.Exists(Profiles.PathOf(back))) SwitchProfile(back, "Profile: " + back + " (back after the app closed)"); }
                    }));
                }
                catch { }
            });
        }

        // ---------------------------------------------------------------- import / export
        const string LayoutFilter = "Audio Nodes layout (*.atm)|*.atm|All files|*.*";

        void ExportLayout()
        {
            using (var d = new SaveFileDialog { Title = "Export layout", Filter = LayoutFilter, FileName = "My layout.atm", DefaultExt = "atm" })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                try { graph.Save(d.FileName); SetStatus("Exported to " + Path.GetFileName(d.FileName), Theme.Good); }
                catch (Exception e) { SetStatus("Export failed: " + e.Message, Theme.Bad); }
            }
        }

        static readonly string OwnModules = Path.Combine(Dir, "modules");

        // premade modules: picking one adds its nodes below the current layout
        void ShowModules()
        {
            var menu = new ContextMenuStrip { ShowImageMargin = false };
            var modules = Modules.All(OwnModules);
            if (modules.Count == 0) menu.Items.Add(new ToolStripMenuItem("No premade modules found") { Enabled = false });
            foreach (var mod in modules)
            {
                var m = mod;
                var item = new ToolStripMenuItem(m.Name.Replace("&", "&&")) { ToolTipText = m.About, Font = new Font(Font, FontStyle.Bold) };
                item.Click += delegate
                {
                    Graph loaded;
                    try { loaded = Graph.Load(m.Path); }
                    catch (Exception x) { SetStatus("Couldn't open the module: " + x.Message, Theme.Bad); return; }
                    ShowPage(false);
                    editor.AddLayout(loaded);   // next to what is there; nothing is replaced
                    SetStatus("Added the module \"" + m.Name + "\" below your layout (its nodes are selected: Del removes them).", Theme.Good);
                };
                menu.Items.Add(item);
                if (m.About.Length > 0)
                    menu.Items.Add(new ToolStripLabel(m.About) { ForeColor = SystemColors.GrayText, AutoSize = false, Width = 380, Height = 36, TextAlign = ContentAlignment.TopLeft, Margin = new Padding(12, 0, 0, 6) });
            }
            menu.Items.Add(new ToolStripSeparator());
            var own = new ToolStripMenuItem("Open my modules folder (put your own .atm files here)");
            own.Click += delegate
            {
                try { Directory.CreateDirectory(OwnModules); Process.Start("explorer.exe", "\"" + OwnModules + "\""); } catch { }
            };
            menu.Items.Add(own);
            menu.Show(modulesBtn, new Point(0, modulesBtn.Height));
        }

        void ImportLayout()
        {
            string path;
            using (var d = new OpenFileDialog { Title = "Import layout", Filter = LayoutFilter })
            {
                if (d.ShowDialog(this) != DialogResult.OK) return;
                path = d.FileName;
            }
            Graph loaded;
            try
            {
                loaded = Graph.Load(path);
                if (loaded.Nodes.Count == 0) throw new Exception("no nodes in that file");
            }
            catch (Exception e) { SetStatus("Import failed: " + e.Message, Theme.Bad); return; }
            var answer = MessageBox.Show(this, "Replace your current layout with \"" + Path.GetFileNameWithoutExtension(path) + "\" (" + loaded.Nodes.Count + " nodes)?\n\nExport first if you want to keep the current one.",
                "Import layout", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
            if (answer != DialogResult.Yes) return;
            ApplyLayout(loaded, "Imported " + Path.GetFileName(path));
        }

        void ApplyLayout(Graph loaded, string message)
        {
            engine.Stop();                 // closes devices and gives apps their normal mic/volume back
            graph = loaded;
            editor.Graph = graph;
            shownKey = null;
            engine.Start(graph);
            Save();
            editor.Invalidate();
            if (controlsPage.Visible) RefreshControls();
            SetStatus(message, Theme.Good);
        }

        void StartEngine()
        {
            engine.Start(graph);
            UpdateStatus();
        }

        string loadProblem;

        // copies the layout file aside before anything overwrites it; returns where the copy is
        static string KeepCopy()
        {
            try
            {
                string copy = GraphPath + ".unreadable-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(GraphPath, copy, true);
                return Path.GetFileName(copy) + " (in " + Path.GetDirectoryName(copy) + ")";
            }
            catch { return "(couldn't be copied)"; }
        }

        void UpdateStatus()
        {
            if (loadProblem != null) SetStatus(loadProblem, Theme.Bad);
            else if (Audio.FindCableInput() == null) SetStatus("Click \"Install virtual mic\" first (one-time).", Theme.Bad);
            else SetStatus("Running. Changes apply live.", Theme.Good);
        }

        void SetStatus(string text, Color color)
        {
            if (InvokeRequired) { BeginInvoke((Action)(() => SetStatus(text, color))); return; }
            status.ForeColor = color; status.Text = text;
        }

        // the virtual mic just got installed (or something else a node needed): start the nodes again
        void AfterInstall(string need)
        {
            engine.Stop(); engine.Start(graph);
            SetStatus(need == "vbcable" ? "Virtual mic installed. Other apps: use \"CABLE Output\" as the microphone." : "Installed " + need + ". Running.", Theme.Good);
        }
    }

    // What kind of Windows this is, whatever the program itself runs as (on Windows 10 on ARM it runs as 32-bit Intel).
    static class Machine
    {
        // "AMD64", "x86" or "ARM64": Windows' own processor type
        public static string Arch
        {
            get
            {
                try
                {
                    using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Environment"))
                    {
                        var v = k == null ? null : k.GetValue("PROCESSOR_ARCHITECTURE") as string;
                        if (!string.IsNullOrEmpty(v)) return v.ToUpperInvariant();
                    }
                }
                catch { }
                return Environment.Is64BitOperatingSystem ? "AMD64" : "X86";
            }
        }

        // the driver installer that fits this Windows (VB-Audio ships one per processor type in the same zip)
        public static string PickSetup(IEnumerable<string> setups)
        {
            var list = setups.OrderBy(x => x).ToList();
            string arch = Arch;
            Func<string, bool> has = tag => list.Any(x => Path.GetFileName(x).IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0);
            Func<string, string> pick = tag => list.First(x => Path.GetFileName(x).IndexOf(tag, StringComparison.OrdinalIgnoreCase) >= 0);
            if (arch == "ARM64" && has("arm64")) return pick("arm64");
            if (arch == "AMD64" && has("x64")) return pick("x64");
            // 32-bit Windows: the one without a processor type in its name
            var plain = list.FirstOrDefault(x => Path.GetFileName(x).IndexOf("x64", StringComparison.OrdinalIgnoreCase) < 0 && Path.GetFileName(x).IndexOf("arm64", StringComparison.OrdinalIgnoreCase) < 0);
            return plain ?? list.FirstOrDefault();
        }
    }

    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

        [STAThread]
        static void Main()
        {
            Renamed.MoveOldFolders();   // before anything reads its settings
            try { SetProcessDPIAware(); } catch { }
            Application.EnableVisualStyles();
            Theme.Init();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new MainForm());
        }
    }
}
