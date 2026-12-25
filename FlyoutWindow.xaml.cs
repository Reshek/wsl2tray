using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace Wsl2Tray;

internal partial class FlyoutWindow : Window
{
    private const double FlyoutWidth = 400;
    private const double ScreenMargin = 12;
    private const double RowSpacing = 21;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwaSystemBackdropType = 38;
    private const int DwmwcpRound = 2;
    private const int DwmsbtTransientWindow = 3;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int WsSysMenu = 0x00080000;
    private const int WsExToolWindow = 0x80;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const uint MonitorDefaultToNearest = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct Margins
    {
        public int Left, Right, Top, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X, Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect Work;
        public uint Flags;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(NativePoint point, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr monitor, int dpiType, out uint dpiX, out uint dpiY);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

    private readonly Func<Task> _refresh;
    private readonly Func<bool> _isAutostartEnabled;
    private readonly Action<bool> _setAutostart;
    private readonly Action _exit;
    private readonly Action<string> _showError;
    private readonly Dictionary<string, DistroRow> _rows = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _confirmTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private WslSnapshot? _snapshot;
    private bool _confirmShutdown;
    private bool _shuttingDown;
    private IntPtr _monitor;

    public FlyoutWindow(
        Func<Task> refresh,
        Func<bool> isAutostartEnabled,
        Action<bool> setAutostart,
        Action exit,
        Action<string> showError)
    {
        InitializeComponent();
        _refresh = refresh;
        _isAutostartEnabled = isAutostartEnabled;
        _setAutostart = setAutostart;
        _exit = exit;
        _showError = showError;

        _confirmTimer.Tick += (_, _) => ResetConfirmations();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                LastHiddenUtc = DateTime.UtcNow;
                ResetConfirmations();
            }
        };
        UpdateShutdownButton();
    }

    // Debug preview: stay open when focus moves elsewhere.
    public bool KeepOpen { get; set; }

    public DateTime LastHiddenUtc { get; private set; }

    public void ShowNearTray()
    {
        GetCursorPos(out var cursor);
        _monitor = MonitorFromPoint(cursor, MonitorDefaultToNearest);
        UpdateSize();
        Show();
        Activate();
    }

    // snapshot == null re-renders the last known state (e.g. after local state changes).
    public void Render(WslSnapshot? snapshot, string? error)
    {
        _snapshot = snapshot ?? _snapshot;
        if (_snapshot is { } current)
        {
            SyncRows(current);

            int running = current.Distros.Count(d => current.IsRunning(d.Name));
            SummaryText.Text = current.UtilityVmRunning
                ? $"Запущено {running} из {current.Distros.Count}"
                : "WSL не запущена";
            MemoryText.Text = current.UtilityVmRunning && current.MemoryBytes > 0
                ? "ОЗУ " + Wsl.FormatMemory(current.MemoryBytes)
                : "";
        }
        if (error is not null)
        {
            SummaryText.Text = "Ошибка: " + error;
        }
        if (_shuttingDown)
        {
            SummaryText.Text = "Завершение работы WSL…";
        }
        SummaryText.ToolTip = SummaryText.Text;
        UpdateShutdownButton();
        UpdateSize();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        // No DWM caption buttons over the extended frame; keep the flyout out of Alt+Tab.
        SetWindowLong(hwnd, GwlStyle, GetWindowLong(hwnd, GwlStyle) & ~WsSysMenu);
        SetWindowLong(hwnd, GwlExStyle, GetWindowLong(hwnd, GwlExStyle) | WsExToolWindow);

        int dark = 1;
        DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
        int corners = DwmwcpRound;
        DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref corners, sizeof(int));

        // Windows 11 22H2+: acrylic backdrop like system flyouts. WPF must render onto a
        // transparent surface and the "frame" must cover the whole client area.
        int backdrop = DwmsbtTransientWindow;
        if (DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref backdrop, sizeof(int)) == 0)
        {
            HwndSource.FromHwnd(hwnd)!.CompositionTarget.BackgroundColor = Colors.Transparent;
            var margins = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }
        else
        {
            Background = new SolidColorBrush(Color.FromRgb(0x20, 0x20, 0x20));
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        if (!KeepOpen)
        {
            Hide();
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Hide();
            e.Handled = true;
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Dispatcher.BeginInvoke(UpdateSize);
    }

    private void SyncRows(WslSnapshot snapshot)
    {
        var names = new HashSet<string>(snapshot.Distros.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _rows.Keys.Where(name => !names.Contains(name)).ToList())
        {
            RowsPanel.Children.Remove(_rows[stale]);
            _rows.Remove(stale);
        }

        for (int i = 0; i < snapshot.Distros.Count; i++)
        {
            var info = snapshot.Distros[i];
            if (!_rows.TryGetValue(info.Name, out var row))
            {
                row = new DistroRow(info);
                row.ActionRequested += OnRowAction;
                _rows.Add(info.Name, row);
            }
            if (RowsPanel.Children.IndexOf(row) != i)
            {
                RowsPanel.Children.Remove(row);
                RowsPanel.Children.Insert(i, row);
            }
            row.Margin = new Thickness(0, i == 0 ? 0 : RowSpacing, 0, 0);
            row.Update(info, snapshot.IsRunning(info.Name), interactive: !_shuttingDown);
        }

        bool empty = snapshot.Distros.Count == 0;
        RowsPanel.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRowAction(DistroRow row, DistroAction action)
    {
        bool armStop = action == DistroAction.Power && row.IsRunning && !row.Confirming;
        ResetConfirmations();
        if (armStop)
        {
            row.Confirming = true;
            _confirmTimer.Start();
            return;
        }

        string name = row.DistroName;
        switch (action)
        {
            case DistroAction.Terminal:
            case DistroAction.Folder:
                // Both start the distro implicitly; follow it until it shows up as running.
                bool opened = TryRun(action == DistroAction.Terminal
                    ? () => Wsl.OpenTerminal(name)
                    : () => Wsl.OpenFolder(name));
                if (opened && !row.IsRunning)
                {
                    _ = RunRowTaskAsync(row, PendingState.Starting,
                        () => Wsl.WaitForDistroAsync(name, true, TimeSpan.FromSeconds(15)));
                }
                break;
            case DistroAction.Power when row.IsRunning:
                _ = RunRowTaskAsync(row, PendingState.Stopping, () => Wsl.TerminateAsync(name));
                break;
            case DistroAction.Power:
                _ = RunRowTaskAsync(row, PendingState.Starting, () => Wsl.StartBackgroundAsync(name));
                break;
        }
    }

    private async Task RunRowTaskAsync(DistroRow row, PendingState pending, Func<Task> task)
    {
        row.Pending = pending;
        try
        {
            await task();
        }
        catch (Exception ex)
        {
            _showError(ex.Message);
        }
        finally
        {
            await _refresh();
            row.Pending = PendingState.None;
        }
    }

    private async void OnShutdownClick(object sender, RoutedEventArgs e)
    {
        if (!_confirmShutdown)
        {
            ResetConfirmations();
            _confirmShutdown = true;
            UpdateShutdownButton();
            _confirmTimer.Start();
            return;
        }

        ResetConfirmations();
        _shuttingDown = true;
        foreach (var row in _rows.Values.Where(r => r.IsRunning))
        {
            row.Pending = PendingState.Stopping;
        }
        Render(null, null);
        try
        {
            await Wsl.ShutdownAsync();
            await Wsl.WaitForUtilityVmAsync(false, TimeSpan.FromSeconds(15));
        }
        catch (Exception ex)
        {
            _showError(ex.Message);
        }
        finally
        {
            _shuttingDown = false;
            await _refresh();
            foreach (var row in _rows.Values)
            {
                row.Pending = PendingState.None;
            }
        }
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        ResetConfirmations();
        var menu = new ContextMenu
        {
            PlacementTarget = MoreButton,
            Placement = PlacementMode.Custom,
            // Right-aligned above the button; 12 is the shadow margin of the menu template.
            CustomPopupPlacementCallback = (popup, target, _) => new[]
            {
                new CustomPopupPlacement(new Point(target.Width - popup.Width + 12, -popup.Height + 8), PopupPrimaryAxis.None),
            },
        };

        if (Wsl.SettingsAppPath is not null)
        {
            var settings = new MenuItem { Header = "Параметры WSL" };
            settings.Click += (_, _) => TryRun(Wsl.OpenSettings);
            menu.Items.Add(settings);
        }

        var autostart = new MenuItem
        {
            Header = "Запускать при входе в Windows",
            IsCheckable = true,
            IsChecked = _isAutostartEnabled(),
        };
        autostart.Click += (_, _) =>
        {
            try
            {
                _setAutostart(autostart.IsChecked);
            }
            catch (Exception ex)
            {
                _showError("Не удалось изменить автозапуск: " + ex.Message);
            }
        };
        menu.Items.Add(autostart);
        menu.Items.Add(new Separator());

        var exit = new MenuItem { Header = "Выход" };
        exit.Click += (_, _) => _exit();
        menu.Items.Add(exit);

        menu.IsOpen = true;
    }

    private void ResetConfirmations()
    {
        _confirmTimer.Stop();
        _confirmShutdown = false;
        UpdateShutdownButton();
        foreach (var row in _rows.Values)
        {
            row.Confirming = false;
        }
    }

    private void UpdateShutdownButton()
    {
        ShutdownButton.IsEnabled = _snapshot is { UtilityVmRunning: true } && !_shuttingDown;
        ShutdownButton.Style = (Style)FindResource(_confirmShutdown ? "CriticalButton" : "FlyoutButton");
        ShutdownButton.ToolTip = _confirmShutdown
            ? "Нажмите ещё раз, чтобы завершить работу WSL"
            : "Завершить работу WSL (wsl --shutdown)";
    }

    private bool TryRun(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception ex)
        {
            _showError(ex.Message);
            return false;
        }
    }

    // Height follows the content; the window stays anchored to the bottom-right corner
    // of the work area of the monitor where the tray was clicked.
    private void UpdateSize()
    {
        Root.Measure(new Size(FlyoutWidth, double.PositiveInfinity));
        Width = FlyoutWidth;
        Height = Root.DesiredSize.Height;
        if (_monitor == IntPtr.Zero)
        {
            return;
        }

        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(_monitor, ref info))
        {
            return;
        }
        double scale = GetDpiForMonitor(_monitor, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : 1.0;
        int width = (int)Math.Ceiling(Width * scale);
        int height = (int)Math.Ceiling(Height * scale);
        int margin = (int)Math.Round(ScreenMargin * scale);
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        // Topmost comes from XAML; don't touch z-order here, or a re-render would cover the "⋯" menu.
        SetWindowPos(hwnd, IntPtr.Zero, info.Work.Right - width - margin, info.Work.Bottom - height - margin,
            width, height, SwpNoActivate | SwpNoZOrder);
    }
}
