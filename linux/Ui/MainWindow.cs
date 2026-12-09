// Main window: toolbar (pages, virtual cables, import/export) + node editor + the Controls page.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AppToMic
{
    class MainWindow : Window
    {
        static readonly string GraphPath = Environment.GetEnvironmentVariable("APPTOMIC_GRAPH") ?? Path.Combine(AppPaths.Config, "graph.txt");   // override: for testing only

        readonly Engine engine = new Engine();
        Graph graph;
        readonly NodeEditor editor = new NodeEditor();
        readonly Btn tabNodes = new Btn("Nodes"), tabControls = new Btn("Controls"), cablesBtn = new Btn("Virtual cables"), speechBtn = new Btn("Speech engine"), modulesBtn = new Btn("Premade modules…"), tidyBtn = new Btn("Tidy layout"), undoBtn = new Btn("Undo"), redoBtn = new Btn("Redo"), profileBtn = new Btn("Profile"), importBtn = new Btn("Import…"), exportBtn = new Btn("Export…");
        readonly WrapPanel controlsPage = new WrapPanel { Margin = new Thickness(16) };
        readonly ScrollViewer controlsScroll = new ScrollViewer { IsVisible = false };
        readonly TextBlock noControls = Skin.Label("", Skin.Dim);
        // categories of the Controls page: collapsible, one inside another; which are open is remembered
        readonly StackPanel categoriesPanel = new StackPanel { Margin = new Thickness(16, 0, 16, 16) };
        readonly HashSet<string> openCats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly string OpenCatsFile = Path.Combine(AppPaths.Config, "controls-open.txt");
        readonly TextBlock status = Skin.Label("");
        readonly TextBlock help = Skin.Label(
            "Right-click: add node.   Drag right dot → node: connect.   Drag a value sideways to change it (Shift = fine, double-click = reset).   Del: remove node.", Skin.Dim);
        readonly DispatcherTimer controlsTick = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        readonly DispatcherTimer watch = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        readonly DispatcherTimer saveSoon = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        bool cablesOk;
        readonly History history = new History();
        bool restoring;          // an undo/redo/profile switch is being applied: not a new step of its own
        string autoFrom;         // the profile in use before an app switched one in by itself
        readonly DispatcherTimer autoTick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };

        public MainWindow()
        {
            Ui.Main = this;
            Param.OnUi = Ui.Post;   // numbers wired into settings change option lists on this thread
            Title = "Audio Nodes";
            try { string ic = Path.Combine(AppPaths.Program, "icon.png"); if (File.Exists(ic)) Icon = new WindowIcon(ic); } catch { }
            Width = 1200; Height = 720; MinWidth = 640; MinHeight = 400;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Skin.Apply(this);

            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 6), Spacing = 6 };
            // two pages: the node canvas, and a simple page with every On/off switch as a big button
            foreach (var b in new[] { tabNodes, tabControls }) { b.MinWidth = 90; bar.Children.Add(b); }
            tabNodes.Click += delegate { ShowPage(false); };
            tabControls.Click += delegate { ShowPage(true); };
            Profiles.Dir = Path.Combine(AppPaths.Config, "profiles");
            profileBtn.Margin = new Thickness(16, 0, 0, 0);
            profileBtn.Click += delegate { ShowProfiles(); };
            undoBtn.Margin = new Thickness(16, 0, 0, 0);
            undoBtn.Click += delegate { Step(history.Undo(), "Undone"); };
            redoBtn.Click += delegate { Step(history.Redo(), "Redone"); };
            bar.Children.Add(profileBtn); bar.Children.Add(undoBtn); bar.Children.Add(redoBtn);
            cablesBtn.Margin = new Thickness(16, 0, 0, 0);
            cablesBtn.Click += async delegate { await new CablesWindow().ShowDialog(this); };
            speechBtn.Click += async delegate { await new SpeechSetupWindow().ShowDialog(this); };
            importBtn.Margin = new Thickness(16, 0, 0, 0);
            importBtn.Click += delegate { ImportLayout(); };
            modulesBtn.Click += delegate { ShowModules(); };
            tidyBtn.Click += delegate { ShowPage(false); editor.TidyUp(); };
            ToolTip.SetTip(tidyBtn, "Arrange the nodes left to right along the wires, no overlaps (Ctrl+L). Only the selected ones if several are selected. Ctrl+Z undoes it.");
            exportBtn.Click += delegate { ExportLayout(); };
            status.Margin = new Thickness(10, 0, 0, 0);
            bar.Children.Add(cablesBtn); bar.Children.Add(speechBtn); bar.Children.Add(modulesBtn); bar.Children.Add(tidyBtn); bar.Children.Add(importBtn); bar.Children.Add(exportBtn); bar.Children.Add(status);

            help.Margin = new Thickness(8, 0); help.Height = 26; help.TextTrimming = TextTrimming.CharacterEllipsis;
            var helpRow = new Border { Height = 26, Child = help };
            var controlsAll = new StackPanel();
            controlsAll.Children.Add(controlsPage); controlsAll.Children.Add(categoriesPanel);
            controlsScroll.Content = controlsAll;
            try { if (File.Exists(OpenCatsFile)) foreach (var l in File.ReadAllLines(OpenCatsFile)) openCats.Add(l); } catch { }

            var pages = new Panel();
            pages.Children.Add(editor); pages.Children.Add(controlsScroll);
            var root = new DockPanel();
            DockPanel.SetDock(bar, Dock.Top); DockPanel.SetDock(helpRow, Dock.Bottom);
            root.Children.Add(bar); root.Children.Add(helpRow); root.Children.Add(pages);
            Content = root;
            this.helpRow = helpRow;

            controlsTick.Tick += delegate { if (controlsScroll.IsVisible) RefreshControls(); };
            controlsTick.Start();

            AppMute.RestoreLeftovers();         // volumes left turned down by a crash
            AppOutputNode.RestoreLeftovers();   // apps whose mic was left switched to a cable by a crash
            cablesOk = Audio.EnsureCables();    // the virtual microphone(s): they don't survive a restart of the audio server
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
            // something a node needed got installed: start the nodes again so they pick it up
            Installer.Installed += need => Ui.Post(() => { engine.Stop(); engine.Start(graph); SetStatus("Installed " + need + ". Running.", Skin.Good); });
            saveSoon.Tick += delegate { saveSoon.Stop(); Save(); };

            watch.Tick += delegate
            {
                if (!Engine.Running) return;
                foreach (var n in Snapshot()) try { n.Watch(); } catch { }
            };
            watch.Start();

            ShowPage(false);
            StartEngine();   // always running while the window is open
            Installer.EnsureFor(Snapshot());   // anything the layout's nodes need that isn't on this computer yet
            if (!File.Exists(Profiles.PathOf(Profiles.Current))) try { graph.Save(Profiles.PathOf(Profiles.Current)); } catch { }
            history.Record(graph.ToText());
            UpdateButtons();
            autoTick.Tick += delegate { AutoSwitch(); };
            autoTick.Start();
            Closing += delegate { Save(); engine.Stop(); AppMute.ReleaseAll(); SpeechEngine.Shutdown(); SpeechSetupWindow.StopInstall(); };
            AppDomain.CurrentDomain.ProcessExit += delegate { AppMute.ReleaseAll(); };
            AppDomain.CurrentDomain.UnhandledException += delegate { AppMute.ReleaseAll(); };
        }

        readonly Border helpRow;

        List<Node> Snapshot() { lock (graph.Lock) return graph.Nodes.ToList(); }

        // ---------------------------------------------------------------- Controls page
        public void ShowControlsPage() { ShowPage(true); }

        void ShowPage(bool controls)
        {
            editor.IsVisible = !controls; helpRow.IsVisible = !controls; controlsScroll.IsVisible = controls;
            tabNodes.SetColors(controls ? Skin.Raised : Skin.Accent, controls ? Skin.Raised2 : Skin.Accent);
            tabControls.SetColors(controls ? Skin.Accent : Skin.Raised, controls ? Skin.Accent : Skin.Raised2);
            if (controls) RefreshControls(); else editor.Focus();
        }

        // One big button per On/off node and a box per Text input. Something whose green "on" input comes straight
        // from an On/off switch is shown directly below that switch (indented); anything switched off is hidden.
        // Rebuilt when that layout changes, recoloured otherwise.
        string shownKey = null;
        readonly List<Btn> switchButtons = new List<Btn>();
        readonly List<ComboBox> langBoxes = new List<ComboBox>();
        readonly List<Slider> numberSliders = new List<Slider>();

        void RefreshControls()
        {
            var nodes = Snapshot();
            List<Link> links; lock (graph.Lock) links = graph.Links.ToList();
            Func<Node, bool> controllable = n => n is OnOffNode || n is TextInNode || n is LanguageNode || n is NumberNode;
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
                switchButtons.Clear(); langBoxes.Clear(); numberSliders.Clear();
                controlsPage.Children.Clear(); categoriesPanel.Children.Clear();
                if (roots.Count == 0)
                {
                    noControls.Text = "Nothing here yet. In Nodes, add Logic → On/off, Numbers → Number, Speech → Language or Inputs → Text input; right-click → Rename… to name it, Controls category… to group it.";
                    controlsPage.Children.Add(noControls);
                }
                // each top-level item gets a column; whatever it switches is stacked below it
                Func<Node, Control> columnOf = r =>
                {
                    var column = new StackPanel { Margin = new Thickness(4) };
                    Action<Node, int> add = null;
                    add = (n, depth) =>
                    {
                        var ctl = MakeControl(n);
                        ctl.Margin = new Thickness(8 + depth * 24, depth == 0 ? 8 : 2, 8, 6);
                        ctl.HorizontalAlignment = HorizontalAlignment.Left;
                        column.Children.Add(ctl);
                        foreach (var c in childrenOf(n)) add(c, depth + 1);
                    };
                    add(r, 0);
                    return column;
                };
                foreach (var r in roots.Where(x => x.Category.Length == 0)) controlsPage.Children.Add(columnOf(r));

                // categories: a header to open / close each; its controls and the categories inside it below, indented.
                // A closed category's controls aren't built at all.
                Func<string, string, bool> inside = (cat, path) => cat.Equals(path, StringComparison.OrdinalIgnoreCase) || cat.StartsWith(path + "/", StringComparison.OrdinalIgnoreCase);
                Action<Panel, string, string> addCategory = null;
                addCategory = (into, path, name) =>
                {
                    bool open = openCats.Contains(path);
                    int count = roots.Count(x => inside(x.Category, path));
                    var head = new Btn((open ? "▾  " : "▸  ") + name + "   (" + count + ")")
                    { HorizontalAlignment = HorizontalAlignment.Left, HorizontalContentAlignment = HorizontalAlignment.Left, MinWidth = 300, Margin = new Thickness(4, 6, 4, 2) };
                    head.Click += delegate
                    {
                        if (!openCats.Remove(path)) openCats.Add(path);
                        try { Directory.CreateDirectory(AppPaths.Config); File.WriteAllLines(OpenCatsFile, openCats); } catch { }
                        RefreshControls();
                    };
                    into.Children.Add(head);
                    if (!open) return;
                    var body = new StackPanel { Margin = new Thickness(22, 0, 0, 6) };
                    var own = new WrapPanel();
                    foreach (var r in roots.Where(x => x.Category.Equals(path, StringComparison.OrdinalIgnoreCase))) own.Children.Add(columnOf(r));
                    if (own.Children.Count > 0) body.Children.Add(own);
                    foreach (var sub in SubCategories(roots, path)) addCategory(body, path + "/" + sub, sub);
                    into.Children.Add(body);
                };
                foreach (var top in SubCategories(roots, "")) addCategory(categoriesPanel, top, top);
            }
            foreach (var b in switchButtons) PaintSwitch(b);
            foreach (var c in langBoxes) SyncLanguage(c);
            foreach (var s in numberSliders) SyncNumber(s);
        }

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

        void SaveSoon() { saveSoon.Stop(); saveSoon.Start(); }

        // follow changes made in the node editor
        static void SyncLanguage(ComboBox c)
        {
            if (c.IsDropDownOpen) return;
            var p = ((Node)c.Tag).Params[0];
            var items = (List<Option>)c.ItemsSource;
            for (int i = 0; i < items.Count; i++)
                if (items[i].Key == p.Key) { if (c.SelectedIndex != i) c.SelectedIndex = i; return; }
        }

        // Number: name, a slider (0–65535) and a box to type the exact value
        Control MakeNumber(NumberNode node)
        {
            var p = node.Value;
            var box = new StackPanel { Width = 452, Height = 84 };
            var title = Skin.Label(node.Title, null, 14.7);
            title.Margin = new Thickness(2, 2, 2, 4);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var slider = new Slider { Width = 340, Minimum = p.Min, Maximum = p.Max, SmallChange = 1, LargeChange = Math.Max(1, (p.Max - p.Min) / 64), IsSnapToTickEnabled = true, TickFrequency = 1, Margin = new Thickness(2, 0, 8, 0), Value = p.Value };
            var input = new TextBox { Width = 100, Text = p.Display(), FontSize = Skin.FontSize, VerticalAlignment = VerticalAlignment.Center };
            slider.Tag = new object[] { node, input };
            slider.PropertyChanged += (s, e) =>
            {
                if (e.Property != RangeBase.ValueProperty) return;
                int v = (int)Math.Round(slider.Value);
                if ((int)p.Value == v) return;
                p.Value = v;
                if (!input.IsFocused) input.Text = p.Display();
                SaveSoon();
            };
            Action typed = () =>
            {
                int v;
                if (int.TryParse(Num16.Digits(input.Text), out v)) { p.Value = v; slider.Value = p.Value; SaveSoon(); }   // "50 %" or "50"
                input.Text = p.Display();
            };
            input.KeyDown += (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; typed(); } };
            input.LostFocus += delegate { typed(); };
            numberSliders.Add(slider);
            row.Children.Add(slider); row.Children.Add(input);
            box.Children.Add(title); box.Children.Add(row);
            return box;
        }

        // follow changes made in the node editor
        static void SyncNumber(Slider s)
        {
            var parts = (object[])s.Tag;
            var node = (NumberNode)parts[0]; var input = (TextBox)parts[1];
            int v = (int)node.Value.Value;
            var p = node.Value;
            if (s.Minimum != p.Min) s.Minimum = p.Min;   // the slider's ends changed in the node
            if (s.Maximum != p.Max) s.Maximum = p.Max;
            if ((int)Math.Round(s.Value) != v) s.Value = v;
            if (!input.IsFocused && input.Text != p.Display()) input.Text = p.Display();
        }

        // Language: name and a list to pick from
        Control MakeLanguage(Node node)
        {
            var p = node.Params[0];
            var box = new StackPanel { Width = 260, Height = 84 };
            var title = Skin.Label(node.Title, null, 14.7);
            title.Margin = new Thickness(2, 2, 2, 4);
            var list = new ComboBox { Width = 240, MaxDropDownHeight = 420, FontSize = 13.3, Margin = new Thickness(2, 4, 2, 2), Tag = node, ItemsSource = p.Options() };
            SyncLanguage(list);
            list.SelectionChanged += delegate
            {
                var o = list.SelectedItem as Option;
                if (o == null || o.Key == p.Key) return;
                p.Key = o.Key; p.Label = o.Label;
                if (p.OnChanged != null) p.OnChanged();
                SaveSoon();
            };
            langBoxes.Add(list);
            box.Children.Add(title); box.Children.Add(list);
            return box;
        }

        Control MakeControl(Node n)
        {
            if (n is LanguageNode) return MakeLanguage(n);
            if (n is NumberNode) return MakeNumber((NumberNode)n);
            var sw = n as OnOffNode;
            if (sw != null)
            {
                var text = new TextBlock { TextAlignment = TextAlignment.Center, FontSize = 14.7 };
                var b = new Btn { Width = 220, Height = 84, Tag = sw, Content = text };
                b.Click += delegate
                {
                    sw.Params[0].On = !sw.Params[0].On;
                    SaveSoon();
                    PaintSwitch(b);
                };
                switchButtons.Add(b);
                return b;
            }
            // Text input: name, a text box and Send (Enter sends too)
            var node = n;
            var box = new StackPanel { Width = 452, Height = 84 };
            var title = Skin.Label(node.Title, null, 14.7);
            title.Margin = new Thickness(2, 2, 2, 4);
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var input = new TextBox { Width = 360, Text = node.Params[0].Key, Margin = new Thickness(2, 4, 6, 2), FontSize = Skin.FontSize };
            var send = new Btn("Send") { MinWidth = 70 };
            Action go = () =>
            {
                node.Params[0].Key = input.Text ?? "";
                if (node.Params[0].OnChanged != null) node.Params[0].OnChanged();
                SaveSoon();
            };
            send.Click += delegate { go(); };
            input.KeyDown += (s, e) => { if (e.Key == Key.Enter) { e.Handled = true; go(); } };
            row.Children.Add(input); row.Children.Add(send);
            box.Children.Add(title); box.Children.Add(row);
            return box;
        }

        static readonly Color SwitchOn = Color.FromRgb(40, 130, 70), SwitchOnHover = Color.FromRgb(50, 150, 80);

        static void PaintSwitch(Btn b)
        {
            var n = (OnOffNode)b.Tag;
            bool on = n.Params[0].On;
            string text = n.Title + "\n" + (on ? "ON" : "OFF");
            var tb = (TextBlock)b.Content;
            if (tb.Text != text) tb.Text = text;
            b.SetColors(on ? SwitchOn : Skin.Raised, on ? SwitchOnHover : Skin.Raised2);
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

        void Save()
        {
            try { graph.Save(GraphPath); graph.Save(Profiles.PathOf(Profiles.Current)); } catch { }
            if (!restoring) history.Record(graph.ToText());
            UpdateButtons();
        }

        void UpdateButtons()
        {
            undoBtn.IsEnabled = history.CanUndo; redoBtn.IsEnabled = history.CanRedo;
            profileBtn.Content = "Profile: " + Profiles.Current + " ▾";
        }

        // ---------------------------------------------------------------- undo / redo
        void Step(string text, string what)
        {
            if (text == null) return;
            Graph g;
            try { g = Graph.FromText(text); } catch (Exception e) { SetStatus(what + " failed: " + e.Message, Skin.Bad); return; }
            restoring = true;
            try { ApplyLayout(g, what); } finally { restoring = false; }
            UpdateButtons();
        }

        // ---------------------------------------------------------------- profiles
        void SwitchProfile(string name, string why)
        {
            if (name == Profiles.Current) return;
            Graph g;
            try { g = Graph.Load(Profiles.PathOf(name)); } catch (Exception e) { SetStatus("Couldn't open the profile: " + e.Message, Skin.Bad); return; }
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
            var menu = new ContextMenu();
            string cur = Profiles.Current;
            foreach (var p in Profiles.All())
            {
                var name = p;
                menu.Items.Add(Ui.Item((name == cur ? "✓  " : "     ") + name, () => { autoFrom = null; SwitchProfile(name, "Profile: " + name); }));
            }
            menu.Items.Add(new Separator());
            menu.Items.Add(Ui.Item("Save the layout as a new profile…", async () =>
            {
                var n = Profiles.Clean(await Ui.Prompt(this, "New profile", "", "Save", false, true));
                if (n.Length == 0) return;
                if (File.Exists(Profiles.PathOf(n))) { SetStatus("There's already a profile called \"" + n + "\"", Skin.Bad); return; }
                Save();
                Profiles.Current = n; Save();
                SetStatus("Saved as the profile \"" + n + "\". Changes now go into it.", Skin.Good);
            }));
            menu.Items.Add(Ui.Item("Rename \"" + cur + "\"…", async () =>
            {
                var n = Profiles.Clean(await Ui.Prompt(this, "Rename profile", cur, "Rename", false, true));
                if (n.Length == 0 || n == cur) return;
                if (File.Exists(Profiles.PathOf(n))) { SetStatus("There's already a profile called \"" + n + "\"", Skin.Bad); return; }
                Save(); Profiles.Rename(cur, n); UpdateButtons();
            }));
            menu.Items.Add(Ui.Item("Switch to \"" + cur + "\" by itself while these apps run…", async () =>
            {
                var apps = await Ui.Prompt(this, "Apps that switch to \"" + cur + "\" (program names, comma separated, e.g. discord, obs)", Profiles.AppsFor(cur), "Save", false, true);
                if (apps == null) return;
                Profiles.SetAppsFor(cur, apps);
                SetStatus(apps.Trim().Length > 0 ? "\"" + cur + "\" switches in while " + Profiles.AppsFor(cur) + " runs." : "\"" + cur + "\" no longer switches in by itself.", Skin.Good);
            }));
            var others = Profiles.All().Where(x => x != cur).ToList();
            menu.Items.Add(Ui.Item("Delete \"" + cur + "\"", async () =>
            {
                if (!await Ui.Confirm(this, "Delete profile", "Delete the profile \"" + cur + "\"? Its layout is gone after this.")) return;
                string next = others[0];
                SwitchProfile(next, "Profile: " + next);
                Profiles.Delete(cur); UpdateButtons();
            }, others.Count > 0));
            menu.Open(profileBtn);
        }

        // a profile set to switch in while an app runs; the one before comes back when it closes
        void AutoSwitch()
        {
            System.Threading.ThreadPool.QueueUserWorkItem(_ =>
            {
                string want = Profiles.Wanted();
                Ui.Post(() =>
                {
                    string cur = Profiles.Current;
                    if (want != null && want != cur) { if (autoFrom == null) autoFrom = cur; SwitchProfile(want, "Profile: " + want + " (an app it's set for started)"); }
                    else if (want == null && autoFrom != null) { string back = autoFrom; autoFrom = null; if (File.Exists(Profiles.PathOf(back))) SwitchProfile(back, "Profile: " + back + " (back after the app closed)"); }
                });
            });
        }

        string loadProblem;

        // copies the layout file aside before anything overwrites it; returns the copy's path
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

        // ---------------------------------------------------------------- import / export
        async void ExportLayout()
        {
            string path = await Ui.PickSave(this, "Export layout", "My layout.atm", "atm", "Audio Nodes layout");
            if (path == null) return;
            try { graph.Save(path); SetStatus("Exported to " + Path.GetFileName(path), Skin.Good); }
            catch (Exception e) { SetStatus("Export failed: " + e.Message, Skin.Bad); }
        }

        static readonly string OwnModules = Path.Combine(AppPaths.Config, "modules");

        // premade modules: picking one adds its nodes below the current layout
        void ShowModules()
        {
            var panel = new StackPanel { Width = 380 };
            var fly = new Flyout { Content = panel, Placement = PlacementMode.BottomEdgeAlignedLeft };
            var modules = Modules.All(OwnModules);
            if (modules.Count == 0) panel.Children.Add(Skin.Label("No premade modules found.", Skin.Dim));
            foreach (var mod in modules)
            {
                var m = mod;
                var b = new Btn { HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, BorderThickness = new Thickness(0), Padding = new Thickness(10, 6) };
                var text = new StackPanel();
                text.Children.Add(Skin.Label(m.Name, null, Skin.FontSize, true));
                if (m.About.Length > 0) { var about = Skin.Label(m.About, Skin.Dim); about.TextWrapping = TextWrapping.Wrap; text.Children.Add(about); }
                b.Content = text;
                b.SetColors(Skin.Panel, Skin.Raised2);
                b.Click += delegate
                {
                    fly.Hide();
                    Graph loaded;
                    try { loaded = Graph.Load(m.Path); }
                    catch (Exception x) { SetStatus("Couldn't open the module: " + x.Message, Skin.Bad); return; }
                    ShowPage(false);
                    editor.AddLayout(loaded);   // next to what is there; nothing is replaced
                    SetStatus("Added the module \"" + m.Name + "\" below your layout (its nodes are selected: Del removes them).", Skin.Good);
                };
                panel.Children.Add(b);
            }
            var own = new Btn("Open my modules folder (put your own .atm files here)") { HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 8, 0, 0) };
            own.Click += delegate { fly.Hide(); try { Directory.CreateDirectory(OwnModules); AppPaths.Open(OwnModules); } catch { } };
            panel.Children.Add(own);
            fly.ShowAt(modulesBtn);
        }

        async void ImportLayout()
        {
            string path = await Ui.PickOpen(this, "Import layout", "Audio Nodes layout", "*.atm");
            if (path == null) return;
            Graph loaded;
            try
            {
                loaded = Graph.Load(path);
                if (loaded.Nodes.Count == 0) throw new Exception("no nodes in that file");
            }
            catch (Exception e) { SetStatus("Import failed: " + e.Message, Skin.Bad); return; }
            bool yes = await Ui.Confirm(this, "Import layout", "Replace your current layout with \"" + Path.GetFileNameWithoutExtension(path) + "\" (" + loaded.Nodes.Count + " nodes)?\n\nExport first if you want to keep the current one.");
            if (!yes) return;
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
            if (controlsScroll.IsVisible) RefreshControls();
            SetStatus(message, Skin.Good);
        }

        void StartEngine()
        {
            engine.Start(graph);
            if (loadProblem != null) SetStatus(loadProblem, Skin.Bad);
            else if (!cablesOk) SetStatus(Audio.CableHint, Skin.Bad);
            else SetStatus("Running. Changes apply live.", Skin.Good);
        }

        void SetStatus(string text, Color color)
        {
            if (!Dispatcher.UIThread.CheckAccess()) { Ui.Post(() => SetStatus(text, color)); return; }
            status.Foreground = color.ToBrush(); status.Text = text;
        }
    }
}
