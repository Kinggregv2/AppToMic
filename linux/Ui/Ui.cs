// Small UI helpers shared by the windows and by nodes that need a dialog: file pickers, a text prompt,
// a yes/no question, and getting back onto the UI thread.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace AppToMic
{
    static class Ui
    {
        public static Window Main;   // the main window: owner for dialogs opened by nodes

        public static void Post(Action a) { Dispatcher.UIThread.Post(a); }

        public static Window OwnerOf(Visual v) { return (v == null ? null : TopLevel.GetTopLevel(v) as Window) ?? Main; }

        static Window Dialog(string title, double w, double h)
        {
            var d = new Window
            {
                Title = title, Width = w, Height = h, CanResize = false, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner
            };
            Skin.Apply(d);
            return d;
        }

        static StackPanel ButtonBar(params Control[] buttons)
        {
            var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 6, Margin = new Thickness(0, 10, 0, 0) };
            foreach (var b in buttons) bar.Children.Add(b);
            return bar;
        }

        // A text box with OK / Cancel. Returns the text, or null if cancelled.
        public static Task<string> Prompt(Window owner, string title, string text, string okText, bool multiline, bool enterIsOk)
        {
            var d = Dialog(title, multiline ? 480 : 380, multiline ? 260 : 130);
            var box = new TextBox { Text = text ?? "", AcceptsReturn = multiline && !enterIsOk, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap, FontSize = Skin.FontSize };
            if (multiline) box.VerticalContentAlignment = VerticalAlignment.Top;
            var ok = new Btn(okText ?? "OK") { IsDefault = enterIsOk };
            var cancel = new Btn("Cancel") { IsCancel = true };
            ok.Click += delegate { d.Close(box.Text ?? ""); };
            cancel.Click += delegate { d.Close(null); };
            var bar = ButtonBar(ok, cancel);
            var root = new DockPanel { Margin = new Thickness(10) };
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar); root.Children.Add(box);
            d.Content = root;
            d.Opened += delegate { box.Focus(); box.SelectAll(); };
            return d.ShowDialog<string>(owner ?? Main);
        }

        public static Task<bool> Confirm(Window owner, string title, string text, string yes = "Yes", string no = "No")
        {
            var d = Dialog(title, 460, 190);
            var msg = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, FontSize = Skin.FontSize, Foreground = Skin.Text.ToBrush() };
            var y = new Btn(yes) { IsDefault = true };
            var n = new Btn(no) { IsCancel = true };
            y.Click += delegate { d.Close(true); };
            n.Click += delegate { d.Close(false); };
            var bar = ButtonBar(y, n);
            var root = new DockPanel { Margin = new Thickness(14) };
            DockPanel.SetDock(bar, Dock.Bottom);
            root.Children.Add(bar); root.Children.Add(msg);
            d.Content = root;
            return d.ShowDialog<bool>(owner ?? Main);
        }

        static List<FilePickerFileType> Types(string typeName, string[] patterns)
        {
            var list = new List<FilePickerFileType>();
            if (patterns != null && patterns.Length > 0) list.Add(new FilePickerFileType(typeName) { Patterns = patterns });
            list.Add(new FilePickerFileType("All files") { Patterns = new[] { "*" } });
            return list;
        }

        // Returns the chosen file's path, or null.
        public static async Task<string> PickOpen(Window owner, string title, string typeName, params string[] patterns)
        {
            try
            {
                var top = owner ?? Main;
                var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { Title = title, AllowMultiple = false, FileTypeFilter = Types(typeName, patterns) });
                var f = files == null ? null : files.FirstOrDefault();
                return f == null ? null : f.TryGetLocalPath();
            }
            catch { return null; }
        }

        public static async Task<string> PickSave(Window owner, string title, string suggestedName, string extension, string typeName)
        {
            try
            {
                var top = owner ?? Main;
                var f = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = title, SuggestedFileName = suggestedName, DefaultExtension = extension, ShowOverwritePrompt = true,
                    FileTypeChoices = Types(typeName, new[] { "*." + extension })
                });
                return f == null ? null : f.TryGetLocalPath();
            }
            catch { return null; }
        }

        // For nodes: "Choose file…" buttons run on the UI thread and get the path in a callback.
        public static async void PickFile(string title, string typeName, string[] patterns, Action<string> picked)
        {
            string path = await PickOpen(Main, title, typeName, patterns);
            if (path != null) try { picked(path); } catch { }
        }

        // "_" marks a keyboard shortcut in menu texts; double it so names show as they are.
        public static string MenuText(string s) { return (s ?? "").Replace("_", "__"); }

        public static MenuItem Item(string text, Action click, bool enabled = true)
        {
            var it = new MenuItem { Header = MenuText(text), IsEnabled = enabled };
            if (click != null) it.Click += delegate { click(); };
            return it;
        }
    }
}
