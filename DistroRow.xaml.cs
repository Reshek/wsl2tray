using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace Wsl2Tray;

internal enum DistroAction
{
    Terminal,
    Folder,
    Power,
}

internal enum PendingState
{
    None,
    Starting,
    Stopping,
}

internal partial class DistroRow : UserControl
{
    private DistroInfo _info;
    private bool _running;
    private bool _interactive = true;
    private PendingState _pending;
    private bool _confirming;

    public DistroRow(DistroInfo info)
    {
        InitializeComponent();
        _info = info;
        Apply();
    }

    public event Action<DistroRow, DistroAction>? ActionRequested;

    public string DistroName => _info.Name;

    public bool IsRunning => _running;

    public PendingState Pending
    {
        get => _pending;
        set
        {
            _pending = value;
            Apply();
        }
    }

    // First click on "Остановить" only arms the button; the second one stops the distro.
    public bool Confirming
    {
        get => _confirming;
        set
        {
            if (_confirming == value)
            {
                return;
            }
            _confirming = value;
            Apply();
        }
    }

    public void Update(DistroInfo info, bool running, bool interactive)
    {
        _info = info;
        _running = running;
        _interactive = interactive;
        Apply();
    }

    private void Apply()
    {
        NameText.Text = _info.Name;
        NameText.ToolTip = _info.Name;
        AutomationProperties.SetName(TerminalButton, $"Открыть терминал {_info.Name}");
        AutomationProperties.SetName(FolderButton, $"Открыть {_info.Name} в Проводнике");

        bool showRunning = _pending == PendingState.Starting || (_running && _pending != PendingState.Stopping);
        Badge.Fill = (Brush)FindResource(showRunning ? "AccentFill" : "BadgeFill");
        BadgeGlyph.Foreground = (Brush)FindResource(showRunning ? "TextOnAccent" : "TextPrimary");

        var parts = new List<string>
        {
            _pending switch
            {
                PendingState.Starting => "Запускается…",
                PendingState.Stopping => "Останавливается…",
                _ => _running ? "Запущен" : "Остановлен",
            },
        };
        if (_info.OsName is { } osName)
        {
            parts.Add(osName);
        }
        if (_info.Version > 0)
        {
            parts.Add($"WSL {_info.Version}");
        }
        if (_info.IsDefault)
        {
            parts.Add("По умолчанию");
        }
        DetailsText.Text = string.Join("  ·  ", parts);

        PowerText.Text = _pending switch
        {
            PendingState.Starting => "Запуск…",
            PendingState.Stopping => "Остановка…",
            _ when !_running => "Запустить",
            _ => _confirming ? "Остановить?" : "Остановить",
        };
        AutomationProperties.SetName(PowerButton, $"{PowerText.Text} {_info.Name}");
        PowerButton.Style = (Style)FindResource(_confirming ? "CriticalButton" : "FlyoutButton");
        PowerButton.IsEnabled = _interactive && _pending == PendingState.None;
        TerminalButton.IsEnabled = _interactive && _pending != PendingState.Stopping;
        FolderButton.IsEnabled = _interactive && _pending != PendingState.Stopping;
    }

    private void OnTerminalClick(object sender, RoutedEventArgs e) => ActionRequested?.Invoke(this, DistroAction.Terminal);

    private void OnFolderClick(object sender, RoutedEventArgs e) => ActionRequested?.Invoke(this, DistroAction.Folder);

    private void OnPowerClick(object sender, RoutedEventArgs e) => ActionRequested?.Invoke(this, DistroAction.Power);
}
