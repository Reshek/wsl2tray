using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Wsl2Tray;

internal enum TrayIconState
{
    Stopped,
    Running,
    Error,
}

internal sealed class TrayApp : IDisposable
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string PersonalizeKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppName = "Wsl2Tray";
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ClickDebounce = TimeSpan.FromMilliseconds(300);
    private static readonly Color RunningColor = Color.FromArgb(34, 197, 94);
    private static readonly Color ErrorColor = Color.FromArgb(239, 68, 68);

    private readonly System.Windows.Application _app;
    private readonly bool _preview;
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly DispatcherTimer _pollTimer;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private FlyoutWindow? _flyout;
    private WslSnapshot? _snapshot;
    private string? _error;
    private Icon? _icon;
    private TrayIconState _iconState;
    private bool _lightTaskbar;
    private DateTime _lastClickUtc = DateTime.MinValue;

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public TrayApp(System.Windows.Application app, bool preview)
    {
        _app = app;
        _preview = preview;
        _lightTaskbar = IsLightTaskbar();

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "WSL2: проверка...",
            Visible = true,
        };
        SetIcon(TrayIconState.Stopped);
        _notifyIcon.MouseClick += OnTrayClick;

        _pollTimer = new DispatcherTimer { Interval = PollInterval };
        _pollTimer.Tick += async (_, _) => await RefreshAsync(skipIfBusy: true);
        _pollTimer.Start();

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        // Start once the dispatcher runs, so awaits resume on the UI thread.
        app.Dispatcher.BeginInvoke(() => preview ? ShowFlyoutAsync() : RefreshAsync(skipIfBusy: true));
    }

    public void Dispose()
    {
        _pollTimer.Stop();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _flyout?.Close();
        if (_icon is not null)
        {
            DestroyIcon(_icon.Handle);
            _icon.Dispose();
        }
        _refreshLock.Dispose();
    }

    private void OnTrayClick(object? sender, Forms.MouseEventArgs e)
    {
        if (e.Button is not (Forms.MouseButtons.Left or Forms.MouseButtons.Right))
        {
            return;
        }
        var now = DateTime.UtcNow;
        if (now - _lastClickUtc < ClickDebounce)
        {
            return;
        }
        _lastClickUtc = now;

        if (_flyout is { IsVisible: true })
        {
            _flyout.Hide();
            return;
        }
        // Clicking the tray icon first deactivates (and hides) an open flyout; don't reopen it.
        if (_flyout is not null && now - _flyout.LastHiddenUtc < ClickDebounce)
        {
            return;
        }
        _ = ShowFlyoutAsync();
    }

    private async Task ShowFlyoutAsync()
    {
        try
        {
            var flyout = _flyout ??= CreateFlyout();
            await RefreshAsync(listFallback: true);
            flyout.Render(_snapshot, _error);
            flyout.ShowNearTray();
        }
        catch (Exception ex)
        {
            ShowError("Не удалось открыть панель WSL2: " + ex.Message);
            Program.Report(ex);
        }
    }

    private FlyoutWindow CreateFlyout()
    {
        var flyout = new FlyoutWindow(
            () => RefreshAsync(listFallback: true),
            IsAutostartEnabled,
            SetAutostart,
            () => _app.Shutdown(),
            ShowError)
        {
            KeepOpen = _preview,
        };
        flyout.Closed += (_, _) => _flyout = null;
        return flyout;
    }

    private async Task RefreshAsync(bool skipIfBusy = false, bool listFallback = false)
    {
        if (skipIfBusy)
        {
            if (!_refreshLock.Wait(0))
            {
                return;
            }
        }
        else
        {
            await _refreshLock.WaitAsync();
        }

        try
        {
            bool flyoutVisible = _flyout is { IsVisible: true };
            _snapshot = await Wsl.GetSnapshotAsync(listFallback || flyoutVisible);
            _error = null;
            SetIcon(_snapshot.UtilityVmRunning ? TrayIconState.Running : TrayIconState.Stopped);
            _notifyIcon.Text = BuildTooltip(_snapshot);
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            SetIcon(TrayIconState.Error);
            _notifyIcon.Text = Truncate("WSL2 недоступна: " + ex.Message, 127);
        }
        finally
        {
            _refreshLock.Release();
        }

        if (_flyout is { IsVisible: true })
        {
            _flyout.Render(_snapshot, _error);
        }
    }

    private static string BuildTooltip(WslSnapshot snapshot)
    {
        if (!snapshot.UtilityVmRunning)
        {
            return "WSL2: не запущена";
        }
        var text = "WSL2: запущена";
        if (snapshot.MemoryBytes > 0)
        {
            text += " · ОЗУ " + Wsl.FormatMemory(snapshot.MemoryBytes);
        }
        if (snapshot.RunningDistros.Count > 0)
        {
            text += Environment.NewLine + string.Join(", ", snapshot.RunningDistros);
        }
        return Truncate(text, 127);
    }

    private void ShowError(string message)
    {
        _notifyIcon.ShowBalloonTip(5000, "Wsl2Tray", Truncate(message, 200), Forms.ToolTipIcon.Error);
        _ = RefreshAsync(skipIfBusy: true);
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General)
        {
            return;
        }
        _app.Dispatcher.BeginInvoke(() =>
        {
            bool light = IsLightTaskbar();
            if (light != _lightTaskbar)
            {
                _lightTaskbar = light;
                SetIcon(_iconState, force: true);
            }
        });
    }

    private static bool IsAutostartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(AppName) is string;
    }

    private static void SetAutostart(bool enable)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath);
        if (key is null)
        {
            throw new InvalidOperationException("Не удалось открыть ветку реестра автозапуска");
        }

        if (enable)
        {
            if (Environment.ProcessPath is { Length: > 0 } exe)
            {
                key.SetValue(AppName, $"\"{exe}\"");
            }
        }
        else
        {
            key.DeleteValue(AppName, false);
        }
    }

    private static bool IsLightTaskbar()
    {
        using var key = Registry.CurrentUser.OpenSubKey(PersonalizeKeyPath);
        return key?.GetValue("SystemUsesLightTheme") is int value && value != 0;
    }

    private static string Truncate(string value, int maxLength)
    {
        return value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";
    }

    private void SetIcon(TrayIconState state, bool force = false)
    {
        if (_icon is not null && state == _iconState && !force)
        {
            return;
        }
        var previous = _icon;
        _icon = CreateIcon(state, _lightTaskbar, Forms.SystemInformation.SmallIconSize.Width);
        _iconState = state;
        _notifyIcon.Icon = _icon;
        if (previous is not null)
        {
            DestroyIcon(previous.Handle);
            previous.Dispose();
        }
    }

    // Console window with a ">_" prompt and a status dot in the corner (like the reference).
    // Drawn on a 16-unit grid and snapped to whole pixels so strokes stay crisp at every icon size.
    private static Icon CreateIcon(TrayIconState state, bool lightTaskbar, int size)
    {
        float u = size / 16f;
        int stroke = Math.Max(1, Px(u));
        float half = stroke / 2f;
        using var bitmap = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;

            var color = lightTaskbar ? Color.Black : Color.White;
            using var pen = new Pen(color, stroke)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round,
            };
            using var brush = new SolidBrush(color);

            int left = Px(u), top = Px(2 * u), right = size - Px(u), bottom = Px(14 * u);
            var frameBounds = new RectangleF(left + half, top + half, right - left - stroke, bottom - top - stroke);
            using (var frame = RoundedRect(frameBounds, 2 * u))
            {
                g.DrawPath(pen, frame);
            }
            g.DrawLines(pen, new[]
            {
                new PointF(Px(4 * u) + half, Px(5 * u) + half),
                new PointF(Px(6 * u) + half, Px(7 * u) + half),
                new PointF(Px(4 * u) + half, Px(9 * u) + half),
            });
            g.FillRectangle(brush, Px(7 * u), Px(9 * u), Px(2.5f * u), stroke);

            if (state != TrayIconState.Stopped)
            {
                int d = Px(5.5f * u);
                var dot = new RectangleF(size - d, size - d, d, d);
                g.CompositingMode = CompositingMode.SourceCopy;
                using (var clear = new SolidBrush(Color.Transparent))
                {
                    g.FillEllipse(clear, RectangleF.Inflate(dot, stroke, stroke));
                }
                g.CompositingMode = CompositingMode.SourceOver;
                using var dotBrush = new SolidBrush(state == TrayIconState.Running ? RunningColor : ErrorColor);
                g.FillEllipse(dotBrush, dot);
            }
        }
        return Icon.FromHandle(bitmap.GetHicon());
    }

    private static int Px(float value) => (int)Math.Round(value, MidpointRounding.AwayFromZero);

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        float d = radius * 2;
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
