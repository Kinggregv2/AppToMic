// Avalonia application: dark Fluent theme for the standard controls, one main window.
using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;

namespace AppToMic
{
    class App : Application
    {
        // testing aid ("--screenshot file.png [--page controls]"): save a picture of the window after a moment, then quit
        public static string ScreenshotPath, ScreenshotPage;

        public override void Initialize()
        {
            RequestedThemeVariant = ThemeVariant.Dark;
            Styles.Add(new FluentTheme());
        }

        public override void OnFrameworkInitializationCompleted()
        {
            var desktop = ApplicationLifetime as IClassicDesktopStyleApplicationLifetime;
            if (desktop != null)
            {
                var w = new MainWindow();
                desktop.MainWindow = w;
                if (ScreenshotPath != null)
                {
                    if (ScreenshotPage == "controls") w.ShowControlsPage();
                    Window shot = w;
                    if (ScreenshotPage == "cables") { var c = new CablesWindow(); c.Show(); shot = c; }
                    if (ScreenshotPage == "speech") { var c = new SpeechSetupWindow(); c.Show(); shot = c; }
                    if (ScreenshotPage != null && ScreenshotPage.StartsWith("preview:"))   // "--page preview:<video file>"
                    {
                        var pw = new PreviewWindow("Preview"); pw.Show(); shot = pw;
                        var player = new MediaPlayer();
                        player.Picture += f => pw.ShowFrame(f);
                        player.Open(ScreenshotPage.Substring(8), null);
                        w.Closed += delegate { player.Close(); };
                    }
                    var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                    t.Tick += delegate
                    {
                        t.Stop();
                        try
                        {
                            var size = new PixelSize((int)Math.Max(1, shot.ClientSize.Width), (int)Math.Max(1, shot.ClientSize.Height));
                            using (var bmp = new RenderTargetBitmap(size))
                            {
                                bmp.Render(shot);
                                bmp.Save(ScreenshotPath);
                            }
                            Console.WriteLine("screenshot saved: " + size.Width + "x" + size.Height);
                        }
                        catch (Exception e) { Console.WriteLine("screenshot failed: " + e); }
                        w.Close();
                    };
                    t.Start();
                }
            }
            base.OnFrameworkInitializationCompleted();
        }

        public static AppBuilder Build() { return AppBuilder.Configure<App>().UsePlatformDetect(); }
    }
}
