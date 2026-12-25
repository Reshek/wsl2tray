using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Wsl2Tray;

internal static class Program
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Wsl2Tray",
        "error.log");

    [STAThread]
    private static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception ex)
            {
                Report(ex);
            }
        };

        // Debug builds: "--preview" runs next to the installed instance, opens the flyout right away
        // and exits after a minute.
        bool preview = false;
#if DEBUG
        preview = args.Contains("--preview");
#endif

        try
        {
            var mutexName = preview ? @"Local\Wsl2Tray_Preview" : @"Local\Wsl2Tray_SingleInstance";
            using var mutex = new Mutex(true, mutexName, out bool createdNew);
            if (!createdNew)
            {
                return;
            }

            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.DispatcherUnhandledException += (_, e) =>
            {
                Report(e.Exception);
                e.Handled = true;
            };
            LoadTheme(app);

            using var tray = new TrayApp(app, preview);
            if (preview)
            {
                // Exit on its own so the tray icon is removed cleanly.
                var timer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
                timer.Tick += (_, _) => app.Shutdown();
                timer.Start();
            }
            app.Run();
        }
        catch (Exception ex)
        {
            Report(ex);
        }
    }

    public static void Report(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {ex}{Environment.NewLine}");
            MessageBox.Show(ex.Message, "Wsl2Tray — ошибка", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch
        {
        }
    }

    private static void LoadTheme(Application app)
    {
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/Wsl2Tray;component/Theme.xaml", UriKind.Absolute),
        });

        // In dark mode Windows 11 fills accented controls with the "Light 2" shade of the accent palette.
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
        if (key?.GetValue("AccentPalette") is byte[] { Length: >= 8 } palette)
        {
            var brush = new SolidColorBrush(Color.FromRgb(palette[4], palette[5], palette[6]));
            brush.Freeze();
            app.Resources["AccentFill"] = brush;
        }
    }
}
