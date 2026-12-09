// "Virtual cables" window: the virtual microphones Audio Nodes has made, and adding, renaming and deleting them.
// On Linux a cable is just two PipeWire devices (an output we play into and a microphone other apps record),
// so there is nothing to install: they are created on the spot.
using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AppToMic
{
    class CablesWindow : Window
    {
        readonly StackPanel list = new StackPanel { Margin = new Thickness(12) };
        readonly TextBlock note = Skin.Label("", Skin.Dim);
        readonly DispatcherTimer refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        string shown;

        public CablesWindow()
        {
            Title = "Virtual cables"; Width = 560; Height = 430; ShowInTaskbar = false; CanResize = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Skin.Apply(this);

            var add = new Btn("Add a cable");
            add.Click += async delegate
            {
                string name = await AskName("Add a cable", NextFreeName(), "Add", null);
                if (name == null) return;
                string made = Audio.AddCable(name);
                Say(made != null ? "Added. Other apps can now pick \"" + Audio.LabelOf(made) + "-Microphone\"." : "Couldn't add a cable. Is PipeWire (with pipewire-pulse) running?", made != null ? Skin.Good : Skin.Bad);
                Fill(true);
            };
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8), Spacing = 6 };
            if (OperatingSystem.IsMacOS())
            {   // macOS: the cables are BlackHole's; Audio Nodes can't make, rename or delete audio devices
                var get = new Btn("Get BlackHole (existential.audio)");
                get.Click += delegate { AppPaths.Open("https://existential.audio/blackhole/"); };
                bar.Children.Add(get);
            }
            else bar.Children.Add(add);
            note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(12, 0, 12, 4);
            Say(OperatingSystem.IsMacOS()
                ? "On macOS the virtual cables are BlackHole devices (free; or in Terminal: brew install blackhole-2ch, and blackhole-16ch for a second one). Audio Nodes plays into one; another app picks the same name as its microphone. Restart Audio Nodes after installing."
                : "Each app you give its own microphone (App output) needs its own cable. Cables cost nothing here: they are PipeWire devices that exist while Audio Nodes has made them.", Skin.Dim);

            var root = new DockPanel();
            DockPanel.SetDock(bar, Dock.Bottom); DockPanel.SetDock(note, Dock.Bottom);
            root.Children.Add(bar); root.Children.Add(note);
            root.Children.Add(new ScrollViewer { Content = list });
            Content = root;

            refresh.Tick += delegate { Fill(); };
            Opened += delegate { Fill(); refresh.Start(); };
            Closed += delegate { refresh.Stop(); };
        }

        static string NextFreeName()
        {
            var taken = Audio.CableNames().Select(Audio.LabelOf).ToList();
            int i = 2; while (taken.Any(t => string.Equals(t, "AudioNodes-" + i, StringComparison.OrdinalIgnoreCase))) i++;
            return "AudioNodes-" + i;
        }

        // Asks until the name is usable; null if cancelled.
        async Task<string> AskName(string title, string start, string ok, string forSink)
        {
            string name = start;
            while (true)
            {
                name = await Ui.Prompt(this, title, name, ok, false, true);
                if (name == null) return null;
                string problem = Audio.LabelProblem(name, forSink);
                if (problem == null) return Audio.CleanLabel(name);
                Say(problem, Skin.Bad);
            }
        }

        async void Rename(string sink)
        {
            string old = Audio.LabelOf(sink);
            string name = await AskName("Rename \"" + old + "\"", old, "Rename", sink);
            if (name == null || name == old) return;
            bool ok = Audio.RenameCable(sink, name);
            Say(ok ? "Renamed. Apps now see \"" + name + "-Microphone\"." : "Couldn't rename it. Is PipeWire (with pipewire-pulse) running?", ok ? Skin.Good : Skin.Bad);
            Fill(true);
        }

        async void Delete(string sink)
        {
            string label = Audio.LabelOf(sink);
            string more = sink == Audio.CableSink ? "\n\nThis is the cable the \"Virtual mic\" output uses: it is made again the next time that output needs it." : "";
            if (!await Ui.Confirm(this, "Delete cable", "Delete \"" + label + "\"? Apps using \"" + label + "-Microphone\" go back to another microphone." + more, "Delete", "Cancel")) return;
            Audio.RemoveCable(sink);
            Say("Deleted \"" + label + "\".", Skin.Dim);
            Fill(true);
        }

        void Say(string text, Color c) { note.Foreground = c.ToBrush(); note.Text = text; }

        void Fill(bool force = false)
        {
            if (OperatingSystem.IsMacOS()) { FillMac(force); return; }
            var names = Audio.CableNames();
            var live = Audio.CablePairs().Select(o => o.Key.Split('|')[0]).ToList();
            string key = string.Join("|", names.Select(n => n + "=" + Audio.LabelOf(n) + (live.Contains(n) ? "+" : "-")));
            if (key == shown && !force) return;
            shown = key;
            list.Children.Clear();
            var head = Skin.Label("Virtual cables", null, Skin.FontSize, true);
            head.Margin = new Thickness(0, 0, 0, 6);
            list.Children.Add(head);
            foreach (var name in names)
            {
                bool have = live.Contains(name);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 2, 0, 2), Spacing = 10 };
                string label = Audio.LabelOf(name);
                var text = Skin.Label((have ? "✓  " : "–  ") + label + "    " + (have ? "play into \"" + label + "-Output\", apps record \"" + label + "-Microphone\"" : "not there (is PipeWire running?)"),
                    have ? Skin.Good : Skin.Dim);
                text.TextWrapping = TextWrapping.Wrap; text.Width = 300;
                row.Children.Add(text);
                string n = name;
                var rename = new Btn("Rename") { MinHeight = 24, Padding = new Thickness(8, 2) };
                rename.Click += delegate { Rename(n); };
                var delete = new Btn("Delete") { MinHeight = 24, Padding = new Thickness(8, 2) };
                delete.Click += delegate { Delete(n); };
                row.Children.Add(rename); row.Children.Add(delete);
                list.Children.Add(row);
            }
        }

        // macOS: the virtual cables found (BlackHole, Loopback, …)
        void FillMac(bool force)
        {
            var cables = Audio.CablePairs();
            string key = string.Join("|", cables.Select(c => c.Key + "=" + c.Label));
            if (key == shown && !force) return;
            shown = key;
            list.Children.Clear();
            var head = Skin.Label("Virtual cables", null, Skin.FontSize, true);
            head.Margin = new Thickness(0, 0, 0, 6);
            list.Children.Add(head);
            if (cables.Count == 0)
                list.Children.Add(Skin.Label("–  none found: install BlackHole (button below), then restart Audio Nodes", Skin.Dim));
            foreach (var c in cables)
            {
                var text = Skin.Label("✓  " + c.Label + "    play into it, and apps pick \"" + c.Label + "\" as their microphone", Skin.Good);
                text.TextWrapping = TextWrapping.Wrap; text.Margin = new Thickness(8, 2, 0, 2);
                list.Children.Add(text);
            }
        }
    }
}
