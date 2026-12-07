// "Virtual cables" window: the virtual microphones App to Mic has made, and adding / removing more.
// On Linux a cable is just two PipeWire devices (an output we play into and a microphone other apps record),
// so there is nothing to install: they are created on the spot.
using System;
using System.Linq;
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
            Title = "Virtual cables"; Width = 520; Height = 430; ShowInTaskbar = false; CanResize = false;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            Skin.Apply(this);

            var add = new Btn("Add a cable");
            add.Click += delegate
            {
                string made = Audio.AddCable();
                Say(made != null ? "Added. Other apps can now pick \"" + Label(made) + "-Microphone\"." : "Couldn't add a cable. Is PipeWire (with pipewire-pulse) running?", made != null ? Skin.Good : Skin.Bad);
                Fill();
            };
            var bar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8), Spacing = 6 };
            bar.Children.Add(add);
            note.TextWrapping = TextWrapping.Wrap; note.Margin = new Thickness(12, 0, 12, 4);
            Say("Each app you give its own microphone (App output) needs its own cable. Cables cost nothing here: they are PipeWire devices that exist while App to Mic has made them.", Skin.Dim);

            var root = new DockPanel();
            DockPanel.SetDock(bar, Dock.Bottom); DockPanel.SetDock(note, Dock.Bottom);
            root.Children.Add(bar); root.Children.Add(note);
            root.Children.Add(new ScrollViewer { Content = list });
            Content = root;

            refresh.Tick += delegate { Fill(); };
            Opened += delegate { Fill(); refresh.Start(); };
            Closed += delegate { refresh.Stop(); };
        }

        static string Label(string sink) { return sink == Audio.CableSink ? "AppToMic" : "AppToMic-" + sink.Substring(Audio.CableSink.Length); }

        void Say(string text, Color c) { note.Foreground = c.ToBrush(); note.Text = text; }

        void Fill()
        {
            var names = Audio.CableNames();
            var live = Audio.CablePairs().Select(o => o.Key.Split('|')[0]).ToList();
            string key = string.Join("|", names.Select(n => n + (live.Contains(n) ? "+" : "-")));
            if (key == shown) return;
            shown = key;
            list.Children.Clear();
            var head = Skin.Label("Virtual cables", null, Skin.FontSize, true);
            head.Margin = new Thickness(0, 0, 0, 6);
            list.Children.Add(head);
            foreach (var name in names)
            {
                bool have = live.Contains(name);
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 2, 0, 2), Spacing = 10 };
                row.Children.Add(Skin.Label((have ? "✓  " : "–  ") + Label(name) + "    " + (have ? "play into \"" + Label(name) + "-Output\", apps record \"" + Label(name) + "-Microphone\"" : "not there (is PipeWire running?)"),
                    have ? Skin.Good : Skin.Dim));
                if (name != Audio.CableSink)
                {
                    var remove = new Btn("Remove") { MinHeight = 24, Padding = new Thickness(8, 2) };
                    string n = name;
                    remove.Click += delegate { Audio.RemoveCable(n); Fill(); };
                    row.Children.Add(remove);
                }
                list.Children.Add(row);
            }
        }
    }
}
