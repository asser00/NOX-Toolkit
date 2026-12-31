using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using NOXtuner.App.Interop;
using NOXtuner.App.Themes;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services;
using NOXtuner.Core.Services.Diagnostics;
using NOXtuner.Core.Services.FrameTiming;
using NOXtuner.Core.Services.PcCare;
using NOXtuner.Core.Services.Profiles;
using NOXtuner.Core.Services.Security;
using NOXtuner.Core.Services.SystemControl;
using NOXtuner.Core.Services.Toolbox;
using NOXtuner.Core.Services.Tuning;
using NOXtuner.Core.Services.Updates;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Shapes.Rectangle;

namespace NOXtuner.App;

public partial class MainWindow : Window
{
    private readonly ProfileManager _profiles;
    private readonly ConfigStore _store;
    private readonly IGpuTuningProvider _tuningProvider;
    private readonly FanCurveController _fanCurve;
    private readonly CpuForceLimiterService _cpuForceLimiter;
    private readonly CpuHogGuardService _cpuHogGuard;
    private readonly ProcessRamCapService _ramCapService;
    private readonly GameBoosterService _gameBooster;
    private readonly BenchmarkLogger _benchmark;
    private readonly NetworkTrafficService _networkTraffic;
    private readonly PerAppNetworkMonitor _perAppNetwork;
    private readonly NetworkAppActionsService _networkActions;
    private readonly Action<bool> _setTaskbarMonitorVisible;
    private readonly Action<bool> _setFloatingPillVisible;
    private readonly Action<OsdConfig, bool> _applyOsdCallback;
    private readonly Action _exitCallback;

    private OsdConfig _osd = new();
    private GpuTuningConfig _tuning = new();
    private SystemControlConfig _systemCfg = new();
    private int _selectedModeIndex;
    private int _suppressDepth = 1;
    private bool _allowClose;
    private int _dragPointIndex = -1;
    private double _lastGpuTempC;
    private int _lastForegroundPid;
    private TelemetrySnapshot? _lastSnapshot;
    private readonly List<ProcessRamInfo> _topRamCache = [];
    private readonly List<StartupEntry> _startupCache = [];
    private readonly List<BloatwarePackageInfo> _bloatCache = [];
    private bool _ipsOledEmulationActive;
    private readonly DisplayUndoHistory _displayUndo = new();
    private readonly Dictionary<string, DisplayProfile> _lastAppliedDisplayState = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastSliderUndoPushUtc = DateTime.MinValue;
    private System.Windows.Threading.DispatcherTimer? _displayApplyDebounce;
    private System.Windows.Threading.DispatcherTimer? _saveProfileDebounce;
    private System.Windows.Threading.DispatcherTimer? _saveSettingsDebounce;
    private readonly SemaphoreSlim _displayApplyGate = new(1, 1);
    private int _displayApplySeq;
    private DisplayProfile? _pendingDisplayApply;
    private DateTime _footerNoticeUntilUtc = DateTime.MinValue;
    private bool _cleanBusy;
    private bool _bloatBusy;
    private bool _modeApplyBusy;
    private bool _cpuForceBusy;
    private bool _ramSortByPagedOut;
    private readonly List<TextBlock> _previewLineBlocks = [];
    private readonly List<CpuTargetProcess> _forceTargetCache = [];
    private readonly List<(int Pid, string Name, double WorkingSetMb)> _gameBoostRunningCache = [];
    private readonly List<PerAppTrafficRow> _perAppNetCache = [];
    private string? _razerControlExePath;
    private bool _razerControlResolved;
    private readonly List<(string RemoteIp, string DisplayLine)> _remoteConnCache = [];
    private readonly List<NetworkPeriodRow> _netPeriodCache = [];
    private NetworkUsagePeriod _selectedNetPeriod = NetworkUsagePeriod.Hourly;
    private string? _selectedNetPeriodKey;
    private DateTime _lastPeriodHistoryUiRefreshUtc = DateTime.MinValue;
    private string? _selectedNetGroupKey;
    private string _netSortColumn = "DOWN/s";
    private bool _netSortDescending = true;
    private DateTime _lastPerAppNetUiRefreshUtc = DateTime.MinValue;
    private DateTime _lastSidebarRamCheckUtc = DateTime.MinValue;
    private readonly List<DetectedDisplay> _detectedDisplays = [];
    private readonly List<WingetUpgradeItem> _wingetCache = [];
    private readonly List<ManagedServiceInfo> _toolboxServicesCache = [];
    private readonly ClipboardHistoryBuffer _clipboardHistory = new(30);

    private sealed record NetworkAppGridItem(
        string StatusBadge,
        System.Windows.Media.Brush StatusBadgeBrush,
        string DisplayName,
        string DownSpeedText,
        string UpSpeedText,
        string TotalBytesText,
        string InitiatedBy,
        PerAppTrafficRow Row);

    private sealed record NetworkPeriodGridItem(
        string PeriodLabel,
        string DownText,
        string UpText,
        string TotalText,
        string ConnectionsText,
        NetworkPeriodRow Row);
    private readonly Dictionary<string, System.Windows.Controls.CheckBox> _cleanCheckboxes = new(StringComparer.OrdinalIgnoreCase);

    private bool IsSuppressed => _suppressDepth > 0;

    private SuppressScope SuppressEvents() => new(this);

    private readonly struct SuppressScope : IDisposable
    {
        private readonly MainWindow _owner;
        public SuppressScope(MainWindow owner)
        {
            _owner = owner;
            _owner._suppressDepth++;
        }
        public void Dispose() => _owner._suppressDepth = Math.Max(0, _owner._suppressDepth - 1);
    }

    private void SetFooterNotice(string message, int seconds = 5)
    {
        FooterStatusText.Text = message;
        _footerNoticeUntilUtc = DateTime.UtcNow.AddSeconds(seconds);
    }

    private const double FanPlotMarginLeft = 36;
    private const double FanPlotMarginBottom = 24;
    private const double FanPlotMarginTop = 12;
    private const double FanPlotMarginRight = 14;
    private const double TempMin = 20;
    private const double TempMax = 100;

    // Pre-frozen reusable WPF brushes — zero per-tick allocations for low RAM & GC pressure
    private static readonly SolidColorBrush FanGridBrush = CreateFrozenBrush(WpfColor.FromRgb(32, 38, 50));
    private static readonly SolidColorBrush FanLabelBrush = CreateFrozenBrush(WpfColor.FromRgb(138, 148, 166));
    private static readonly SolidColorBrush FanTempLineBrush = CreateFrozenBrush(WpfColor.FromArgb(140, 52, 211, 153));
    private static readonly SolidColorBrush BoostPillIdleBg = CreateFrozenBrush(WpfColor.FromRgb(29, 42, 36));
    private static readonly SolidColorBrush BoostPillActiveBg = CreateFrozenBrush(WpfColor.FromRgb(64, 32, 18));
    private static readonly SolidColorBrush BoostPillPausedBg = CreateFrozenBrush(WpfColor.FromRgb(36, 40, 48));
    private static readonly DoubleCollection FanTempDash = CreateFrozenDash();
    private readonly Dictionary<string, SolidColorBrush> _previewBrushCache = new(StringComparer.OrdinalIgnoreCase);
    private int _lastFanRedrawTempRounded = int.MinValue;
    private double _lastFanRedrawW;
    private double _lastFanRedrawH;

    private static SolidColorBrush CreateFrozenBrush(WpfColor color)
    {
        var b = new SolidColorBrush(color);
        b.Freeze();
        return b;
    }

    private static DoubleCollection CreateFrozenDash()
    {
        var dc = new DoubleCollection([3, 3]);
        dc.Freeze();
        return dc;
    }

    public MainWindow(
        ProfileManager profiles,
        ConfigStore store,
        IGpuTuningProvider tuningProvider,
        FanCurveController fanCurve,
        CpuForceLimiterService cpuForceLimiter,
        CpuHogGuardService cpuHogGuard,
        ProcessRamCapService ramCapService,
        GameBoosterService gameBooster,
        BenchmarkLogger benchmark,
        NetworkTrafficService networkTraffic,
        PerAppNetworkMonitor perAppNetwork,
        NetworkAppActionsService networkActions,
        Action<bool> setTaskbarMonitorVisible,
        Action<bool> setFloatingPillVisible,
        Action<OsdConfig, bool> applyOsdCallback,
        Action exitCallback)
    {
        InitializeComponent();

        _profiles = profiles;
        _store = store;
        _tuningProvider = tuningProvider;
        _fanCurve = fanCurve;
        _cpuForceLimiter = cpuForceLimiter;
        _cpuHogGuard = cpuHogGuard;
        _ramCapService = ramCapService;
        _gameBooster = gameBooster;
        _benchmark = benchmark;
        _networkTraffic = networkTraffic;
        _perAppNetwork = perAppNetwork;
        _networkActions = networkActions;
        _setTaskbarMonitorVisible = setTaskbarMonitorVisible;
        _setFloatingPillVisible = setFloatingPillVisible;
        _applyOsdCallback = applyOsdCallback;
        _exitCallback = exitCallback;

        var ver = typeof(MainWindow).Assembly.GetName().Version;
        AppVersionLabel.Text = ver != null ? $"v{ver.Major}.{ver.Minor}.{ver.Build}" : "v2.4.0";

        _suppressDepth = 0;
        InitElevationAndCapabilities();
        LoadActiveProfileIntoUi();
        PopulateAddMetricCombo();
        RefreshDisplaysUi();
        RefreshPowerPlansUi();
        RefreshCpuPerfUi();
        InitForceCpuLimiterUi();
        RefreshCpuHogUi();
        RefreshModesGrid();
        RefreshHealthUi();
        RefreshThermalGuardUi();
        RefreshScheduleUi();
        LoadFeatureManagerUi();
        InitThemeUi();
        AttachButtonTooltips();
        RefreshBenchmarkListUi();
        RefreshTopRamUi();
        RefreshAutoRamUi();
        RefreshPagefilePolicyUi();
        RefreshGameBoostUi();
        RefreshNetworkTabConfigUi();
        RefreshSafeTweaksUi();
        RefreshStartupUi();
        RefreshStartupTaskCheckboxAsync();
        RefreshProfilesList();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            Win32Interop.EnableDarkTitleBar(hwnd, !ThemeManager.CurrentTheme.IsLight);
        };
    }

    private void InitThemeUi()
    {
        using (SuppressEvents())
        {
            ComboThemeSelector.Items.Clear();
            ThemeSwatchesPanel.Children.Clear();

            string activeId = _profiles.Settings.ThemeId;
            var activeTheme = ThemeManager.ApplyTheme(activeId);
            LblActiveThemeTagline.Text = $"{activeTheme.Name} — {activeTheme.Tagline}";

            ComboBoxItem? selectedItem = null;
            foreach (var theme in ThemeManager.Themes)
            {
                var item = new ComboBoxItem
                {
                    Content = theme.Name,
                    Tag = theme.Id
                };
                ComboThemeSelector.Items.Add(item);
                if (theme.Id.Equals(activeTheme.Id, StringComparison.OrdinalIgnoreCase))
                {
                    selectedItem = item;
                }

                // Swatch button inside Profiles -> Appearance & Theme Studio
                var dot = new Ellipse
                {
                    Width = 10,
                    Height = 10,
                    Fill = new SolidColorBrush((WpfColor)WpfColorConverter.ConvertFromString(theme.Accent)),
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var lbl = new TextBlock
                {
                    Text = theme.Name,
                    VerticalAlignment = VerticalAlignment.Center,
                    FontSize = 11.5
                };
                var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                sp.Children.Add(dot);
                sp.Children.Add(lbl);

                var btn = new System.Windows.Controls.Button
                {
                    Content = sp,
                    Tag = theme.Id,
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 0, 8, 8),
                    ToolTip = theme.Tagline
                };
                btn.Click += OnThemeSwatchClick;
                ThemeSwatchesPanel.Children.Add(btn);
            }

            ComboThemeSelector.SelectedItem = selectedItem ?? ComboThemeSelector.Items[0];
        }
    }

    private void OnThemeComboSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        if (ComboThemeSelector.SelectedItem is ComboBoxItem item && item.Tag is string themeId)
        {
            ApplyAndSaveTheme(themeId);
        }
    }

    private void OnThemeSwatchClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string themeId)
        {
            ApplyAndSaveTheme(themeId);
        }
    }

    private void ApplyAndSaveTheme(string themeId)
    {
        var applied = ThemeManager.ApplyTheme(themeId);
        _profiles.Settings.ThemeId = applied.Id;
        LblActiveThemeTagline.Text = $"{applied.Name} — {applied.Tagline}";

        using (SuppressEvents())
        {
            foreach (var obj in ComboThemeSelector.Items)
            {
                if (obj is ComboBoxItem ci && ci.Tag is string id &&
                    id.Equals(applied.Id, StringComparison.OrdinalIgnoreCase))
                {
                    ComboThemeSelector.SelectedItem = ci;
                    break;
                }
            }
        }

        ScheduleSaveSettings();
        SetFooterNotice($"Theme switched to {applied.Name} ({applied.Tagline}).");
    }

    private void OnLaunchRustUiClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string? rustExe = GameBoosterService.FindCompanionBinary("NOXToolkitRust.exe");
            if (string.IsNullOrEmpty(rustExe))
            {
                SetFooterNotice("NOXToolkitRust.exe not found in build folder.");
                return;
            }
            Process.Start(new ProcessStartInfo
            {
                FileName = rustExe,
                UseShellExecute = true,
                WorkingDirectory = System.IO.Path.GetDirectoryName(rustExe) ?? AppContext.BaseDirectory
            });
            SetFooterNotice("Launched Native Rust Mode UI (NOXToolkitRust.exe).");
        }
        catch (Exception ex)
        {
            SetFooterNotice($"Could not launch Rust UI: {ex.Message}");
        }
    }

    public bool IsNetworkTabActive => ReferenceEquals(MainTabs.SelectedItem, TabNetwork);

    public void OpenNetworkTab()
    {
        MainTabs.SelectedItem = TabNetwork;
        SyncSidebarToTabIndex(MainTabs.SelectedIndex);
        RefreshPerAppNetworkListUi(force: true);
        RefreshNetPeriodHistoryUi();
    }

    private void OnSidebarNavChecked(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed || MainTabs == null) return;
        if (sender is System.Windows.Controls.RadioButton rb && rb.Tag is string tag && int.TryParse(tag, out int idx))
        {
            if (idx >= 0 && idx < MainTabs.Items.Count && MainTabs.SelectedIndex != idx)
            {
                MainTabs.SelectedIndex = idx;
            }
        }
    }

    private void SyncSidebarToTabIndex(int idx)
    {
        using (SuppressEvents())
        {
            System.Windows.Controls.RadioButton? target = idx switch
            {
                0 => NavDashboard,
                1 => NavGameBooster,
                2 => NavNetwork,
                3 => NavSetMyPc,
                4 => NavCpuPerf,
                5 => NavOsdLayout,
                6 => NavGpuTuning,
                7 => NavDisplay,
                8 => NavPcCare,
                9 => NavProfiles,
                10 => NavToolbox,
                11 => NavUpdates,
                _ => null
            };
            if (target != null) target.IsChecked = true;
        }
    }

    public void SyncNetworkConfigToUi() => RefreshNetworkTabConfigUi();

    public void AllowShutdown() => _allowClose = true;

    public void SetOverlayToggleState(bool visible)
    {
        _osd.OverlayVisible = visible;
        using (SuppressEvents())
        {
            ChkOverlayVisible.IsChecked = visible;
            ToggleOverlayButton.Content = visible ? "Hide OSD" : "Show OSD";
        }
    }

    public void SyncCustomPosition(double x, double y)
    {
        _osd.Anchor = OsdAnchor.Custom;
        _osd.CustomX = x;
        _osd.CustomY = y;

        using (SuppressEvents())
        {
            SelectAnchorCombo(OsdAnchor.Custom);
        }

        SaveActiveProfile();
    }

    public void UpdateTelemetry(TelemetrySnapshot snapshot, GameBoostStatus? boostStatus = null, NetworkSpeedSnapshot? netSnap = null)
    {
        _lastSnapshot = snapshot;
        _lastGpuTempC = snapshot.Gpu.TempCelsius;
        _lastForegroundPid = snapshot.Frame.TargetProcessId;

        if (boostStatus != null)
        {
            ApplyGameBoostStatusToUi(boostStatus);
        }

        if (netSnap != null)
        {
            bool useBits = _profiles.Settings.Network.UseBitsPerSecond;
            if (SidebarNetSpeedText != null)
            {
                SidebarNetSpeedText.Text = $"↓ {NetworkFormatHelper.FormatSpeed(netSnap.DownloadBytesPerSec, useBits)}  ↑ {NetworkFormatHelper.FormatSpeed(netSnap.UploadBytesPerSec, useBits)}";
            }
            if (TabNetwork != null && ReferenceEquals(MainTabs.SelectedItem, TabNetwork))
            {
                UpdateNetworkTabLiveUi(netSnap, snapshot.Network);
            }
        }

        if (SidebarRamText != null && (DateTime.UtcNow - _lastSidebarRamCheckUtc).TotalSeconds >= 2.0)
        {
            _lastSidebarRamCheckUtc = DateTime.UtcNow;
            SidebarRamText.Text = $"{RamCareService.GetSelfWorkingSetMb():F1} MB";
        }

        // Frame KPIs
        DashFpsText.Text = snapshot.Frame.Fps > 0 ? $"{snapshot.Frame.Fps:F0}" : "---";
        string low1 = snapshot.Frame.OnePercentLowFps > 0 ? $"{snapshot.Frame.OnePercentLowFps:F0}" : "---";
        string ft = snapshot.Frame.FrameTimeMs > 0 ? $"{snapshot.Frame.FrameTimeMs:F1} ms" : "--.- ms";
        DashFrameSubText.Text = $"1% Low: {low1}  |  FT: {ft}";
        DashProcessText.Text = string.IsNullOrEmpty(snapshot.Frame.TargetProcessName)
            ? $"Status: {snapshot.Frame.StatusMessage}"
            : $"Target: {snapshot.Frame.TargetProcessName}";

        // CPU KPIs
        DashCpuTempText.Text = snapshot.Cpu.HasTempSensor ? $"{snapshot.Cpu.TempCelsius:F0} °C" : "-- °C";
        string cpuPow = snapshot.Cpu.HasPowerSensor ? $"{snapshot.Cpu.PowerWatts:F1} W" : "--.- W";
        DashCpuDetailText.Text = $"{snapshot.Cpu.ClockMhz:F0} MHz  |  {cpuPow}  |  {snapshot.Cpu.UsagePercent:F0}%";
        DashCpuNameText.Text = snapshot.Cpu.Name;
        CpuTabNameText.Text = snapshot.Cpu.Name;
        string netTxt = snapshot.Network is { IsOnline: true, PingMs: >= 0 } ? $"  |  PING {snapshot.Network.PingMs}ms" : "";
        CpuTabStatsText.Text = $"{snapshot.Cpu.ClockMhz:F0} MHz  |  {snapshot.Cpu.UsagePercent:F0}%  |  {(snapshot.Cpu.HasTempSensor ? $"{snapshot.Cpu.TempCelsius:F0}°C" : "--°C")}  |  {cpuPow}{netTxt}";

        // GPU KPIs
        DashGpuTempText.Text = snapshot.Gpu.HasTempSensor ? $"{snapshot.Gpu.TempCelsius:F0} °C" : "-- °C";
        string gpuPow = snapshot.Gpu.HasPowerSensor ? $"{snapshot.Gpu.PowerWatts:F1} W" : "--.- W";
        string gpuVolt = snapshot.Gpu.HasVoltageSensor ? $"  |  {snapshot.Gpu.VoltageMv} mV" : "";
        DashGpuDetailText.Text = $"{snapshot.Gpu.ClockMhz:F0} MHz  |  {gpuPow}  |  {snapshot.Gpu.UsagePercent:F0}%{gpuVolt}";
        LblLiveGpuVoltage.Text = snapshot.Gpu.HasVoltageSensor ? $"Live: {snapshot.Gpu.VoltageMv} mV" : "Live: --- mV";
        string vram = snapshot.Gpu.VramTotalMb > 0 ? $"{snapshot.Gpu.VramUsedMb:F0}/{snapshot.Gpu.VramTotalMb:F0} MB" : "--";
        string fan = snapshot.Gpu.HasFanSensor
            ? (snapshot.Gpu.FanRpm > 0 ? $"{snapshot.Gpu.FanPercent}% ({snapshot.Gpu.FanRpm} RPM)" : $"{snapshot.Gpu.FanPercent}%")
            : "--";
        string ram = snapshot.Ram.TotalGb > 0 ? $"{snapshot.Ram.UsedGb:F1}/{snapshot.Ram.TotalGb:F1} GB" : "--";
        DashGpuExtraText.Text = $"VRAM: {vram}  |  FAN: {fan}  |  RAM: {ram}";

        // Memory strip cards
        if (snapshot.Ram.TotalGb > 0)
        {
            DashSysRamText.Text = $"{snapshot.Ram.UsedGb:F1} / {snapshot.Ram.TotalGb:F1} GB";
            DashSysRamPctText.Text = $"{snapshot.Ram.UsagePercent:F0}% used";
            SysMaintRamText.Text = $"System RAM: {snapshot.Ram.UsedGb:F1} / {snapshot.Ram.TotalGb:F1} GB ({snapshot.Ram.UsagePercent:F0}%)";
        }
        else
        {
            DashSysRamText.Text = "-- / -- GB";
            DashSysRamPctText.Text = "--% used";
        }

        if (snapshot.Gpu.VramTotalMb > 0)
        {
            double vramPct = Math.Clamp(snapshot.Gpu.VramUsedMb / snapshot.Gpu.VramTotalMb * 100.0, 0, 100);
            DashVramText.Text = $"{snapshot.Gpu.VramUsedMb:F0} / {snapshot.Gpu.VramTotalMb:F0} MB";
            DashVramPctText.Text = $"{vramPct:F0}% used";
        }
        else
        {
            DashVramText.Text = "-- / -- MB";
            DashVramPctText.Text = "--% used";
        }

        if (snapshot.Ram.ProcessRamMb > 0)
        {
            DashProcRamText.Text = $"{snapshot.Ram.ProcessRamMb:F0} MB";
            DashProcNameText.Text = string.IsNullOrWhiteSpace(snapshot.Ram.ProcessName)
                ? "Active process"
                : $"Foreground: {snapshot.Ram.ProcessName}";
        }
        else
        {
            DashProcRamText.Text = "--- MB";
            DashProcNameText.Text = "Foreground: —";
        }

        if (snapshot.Storage is { HasTempSensor: true } st)
        {
            DashSsdTempText.Text = $"{st.TempCelsius:F0} °C";
            var color = st.TempCelsius >= 70.0
                ? System.Windows.Media.Color.FromRgb(0xF8, 0x71, 0x71)
                : st.TempCelsius >= 60.0
                    ? System.Windows.Media.Color.FromRgb(0xFB, 0xBF, 0x24)
                    : System.Windows.Media.Color.FromRgb(0x34, 0xD3, 0x99);
            DashSsdTempText.Foreground = new System.Windows.Media.SolidColorBrush(color);
            DashSsdNameText.Text = st.DriveName;
        }
        else
        {
            DashSsdTempText.Text = "-- °C";
            DashSsdTempText.Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary");
            DashSsdNameText.Text = "Drive: —";
        }

        if (DashRazerStatusText != null && DashRazerCard != null)
        {
            if (!_razerControlResolved)
            {
                _razerControlExePath = FindRazerBladeControlExe();
                _razerControlResolved = true;
            }

            var rbcProcs = Process.GetProcessesByName("RazerBladeControl");
            try
            {
                if (rbcProcs.Length == 0 && string.IsNullOrEmpty(_razerControlExePath))
                {
                    DashRazerCard.Visibility = Visibility.Collapsed;
                }
                else
                {
                    DashRazerCard.Visibility = Visibility.Visible;
                    if (rbcProcs.Length > 0)
                    {
                        double ramMb = rbcProcs[0].WorkingSet64 / (1024.0 * 1024.0);
                        DashRazerStatusText.Text = $"Running (PID {rbcProcs[0].Id}, {ramMb:F1} MB RAM) — RGB, Fans, Wi-Fi & BIOS Control";
                        DashRazerStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
                    }
                    else
                    {
                        DashRazerStatusText.Text = "Stopped — click 'Open Razer Control' to manage RGB, Fans, Wi-Fi & BIOS.";
                        DashRazerStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
                    }
                }
            }
            finally
            {
                foreach (var p in rbcProcs) p.Dispose();
            }
        }

        UpdateDashboardGraph(snapshot.Frame.RecentFrameTimesMs);

        if (_tuningProvider.Capabilities.SupportsFanControl)
        {
            FanStatusBadge.Text = _fanCurve.IsActive ? _fanCurve.LastStatus : $"Ready ({_tuningProvider.Capabilities.FanSourceName})";
            FanStatusBadge.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
        }
        else
        {
            FanStatusBadge.Text = "EC/BIOS Controlled (Locked by Laptop)";
            FanStatusBadge.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        }

        if (DateTime.UtcNow >= _footerNoticeUntilUtc)
        {
            FooterStatusText.Text = $"{snapshot.Frame.StatusMessage}  |  Active Profile: {_profiles.ActiveProfile.Name}";
        }

        if (TopRamListBox.IsVisible && SelfRamBadgeText != null)
        {
            SelfRamBadgeText.Text = $"NOX: {RamCareService.GetSelfWorkingSetMb():F1} MB";
        }

        if (FanCurveCanvas.IsVisible && FanCurveCanvas.ActualWidth > 40 && FanCurveCanvas.ActualHeight > 40)
        {
            int roundedTemp = (int)Math.Round(_lastGpuTempC);
            if (roundedTemp != _lastFanRedrawTempRounded ||
                Math.Abs(FanCurveCanvas.ActualWidth - _lastFanRedrawW) > 0.5 ||
                Math.Abs(FanCurveCanvas.ActualHeight - _lastFanRedrawH) > 0.5)
            {
                RedrawFanCurve();
            }
        }

        if (PreviewLinesStack.IsVisible)
        {
            RefreshOsdPreview();
        }
    }

    public void LoadActiveProfileIntoUi()
    {
        var profile = _profiles.ActiveProfile;
        _osd = profile.Osd.Clone();
        _tuning = profile.Tuning.Clone();
        _systemCfg = profile.System.Clone();
        _dragPointIndex = -1;

        using (SuppressEvents())
        {
            if (_osd.CustomLines == null || _osd.CustomLines.Count == 0)
            {
                _osd.CustomLines = OsdConfig.CreateDefaultLines(_osd.AccentColorHex, _osd.CpuColorHex, _osd.GpuColorHex, _osd.RamColorHex, _osd.OtherColorHex);
            }

            ChkShowFrameTimeGraph.IsChecked = _osd.ShowFrameTimeGraph;
            ChkDynamicTempColors.IsChecked = _osd.EnableDynamicTempColors;
            SelectComboTag(ComboLayoutMode, _osd.LayoutMode.ToString());
            SelectComboTag(ComboMaxLines, _osd.MaxLines.ToString());
            SelectComboTag(ComboMaxItemsPerLine, _osd.MaxItemsPerLine.ToString());
            SelectComboTag(ComboSeparator, _osd.ItemSeparator);

            ChkEnableShadow.IsChecked = _osd.EnableTextShadow;
            ChkShowBorder.IsChecked = _osd.ShowBorder;
            ChkOverlayVisible.IsChecked = _osd.OverlayVisible;
            ChkUnlockDrag.IsChecked = !_osd.ClickThrough;
            ToggleOverlayButton.Content = _osd.OverlayVisible ? "Hide OSD" : "Show OSD";

            SelectAnchorCombo(_osd.Anchor);
            SelectPerfModeCombo(_osd.PerformanceMode);
            SelectComboText(ComboFontFamily, _osd.FontFamilyName);
            SelectComboText(ComboFontWeight, _osd.FontWeightName);

            SliderFontSize.Value = _osd.FontSize;
            LblFontSize.Text = $"{_osd.FontSize:F1} px";
            SliderLineSpacing.Value = _osd.LineSpacing;
            LblLineSpacing.Text = $"{_osd.LineSpacing:F0} px";
            SliderPadding.Value = _osd.PaddingSize;
            SliderCorner.Value = _osd.CornerRadius;
            LblPaddingCorner.Text = $"{_osd.PaddingSize:F0} / {_osd.CornerRadius:F0} px";
            SliderOpacity.Value = Math.Round(_osd.BackgroundOpacity * 100);
            LblOpacity.Text = $"{Math.Round(_osd.BackgroundOpacity * 100):F0}%";
            SliderRefreshMs.Value = _osd.RefreshIntervalMs;
            LblRefreshMs.Text = $"{_osd.RefreshIntervalMs} ms";

            HotkeyBadgeText.Text = $"OSD: {Win32Interop.FormatHotkey(_osd.HotkeyModifiers, _osd.HotkeyKey)}";

            RefreshLinesListBox(selectIndex: 0);

            // Tuning
            SliderPowerLimit.Value = Math.Clamp(_tuning.PowerLimitPercent, SliderPowerLimit.Minimum, SliderPowerLimit.Maximum);
            SliderTempLimit.Value = Math.Clamp(_tuning.TempLimitCelsius, SliderTempLimit.Minimum, SliderTempLimit.Maximum);
            SliderCoreOffset.Value = Math.Clamp(_tuning.CoreClockOffsetMhz, SliderCoreOffset.Minimum, SliderCoreOffset.Maximum);
            SliderMemOffset.Value = Math.Clamp(_tuning.MemoryClockOffsetMhz, SliderMemOffset.Minimum, SliderMemOffset.Maximum);
            ChkUndervoltCapEnabled.IsChecked = _tuning.UndervoltCapEnabled;
            SliderMaxVoltageCap.Value = Math.Clamp(_tuning.MaxVoltageCapMv, SliderMaxVoltageCap.Minimum, SliderMaxVoltageCap.Maximum);
            UpdateTuningLabels();

            ChkFanCurveEnabled.IsChecked = _tuning.FanCurveEnabled;
            SliderHysteresis.Value = _tuning.FanHysteresisCelsius;
            LblHysteresis.Text = $"{_tuning.FanHysteresisCelsius}°C";

            // App behavior (ChkStartWithWindows is queried asynchronously to keep profile switching instant)
            ChkApplyBrightnessOnSwitch.IsChecked = _systemCfg.ApplyBrightnessOnSwitch;
            ChkApplyPowerPlanOnSwitch.IsChecked = _systemCfg.ApplyPowerPlanOnSwitch;
            ChkProfileApplyDisplay.IsChecked = _systemCfg.ApplyDisplayProfileOnSwitch;
            ChkProfileApplyCpuCap.IsChecked = _systemCfg.ApplyCpuCapOnSwitch;
            SliderProfileCpuCap.Value = Math.Clamp(_systemCfg.TargetCpuCapPercent <= 0 ? 100 : _systemCfg.TargetCpuCapPercent, 30, 100);
            LblProfileCpuCap.Text = $"{(int)Math.Round(SliderProfileCpuCap.Value)}%";
            RefreshProfileDisplayCombo(_systemCfg.TargetDisplayProfileName);
            ChkMinimizeToTray.IsChecked = _profiles.Settings.MinimizeToTray;
            ChkRestoreAutoFan.IsChecked = _profiles.Settings.RestoreAutoFanOnExit;
        }

        _applyOsdCallback(_osd, ChkUnlockDrag.IsChecked == true);
        RefreshOsdPreview();
        _fanCurve.UpdateConfig(_tuning);
        RedrawFanCurve();
    }

    private void RefreshStartupTaskCheckboxAsync()
    {
        Task.Run(() => StartupTaskService.IsEnabled()).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            using (SuppressEvents())
            {
                ChkStartWithWindows.IsChecked = t.Result;
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void InitElevationAndCapabilities()
    {
        using (SuppressEvents())
        {
            bool elevated = EtwFrameRateMonitor.IsElevated();
            if (elevated)
            {
                ElevationBadgeText.Text = "Administrator (ETW + Full Tuning Active)";
                ElevationBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
                RestartAdminButton.Visibility = Visibility.Collapsed;
            }
            else
            {
                ElevationBadgeText.Text = "Standard User (Restart as Admin for ETW FPS & Power Tuning)";
                ElevationBadgeText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
                RestartAdminButton.Visibility = Visibility.Visible;
            }

            var caps = _tuningProvider.Capabilities;
            GpuHeaderLabel.Text = caps.GpuName;
            TuningCapStatusText.Text = caps.StatusMessage;

            SliderPowerLimit.Minimum = caps.MinPowerLimitPercent;
            SliderPowerLimit.Maximum = caps.MaxPowerLimitPercent;
            SliderPowerLimit.IsEnabled = caps.SupportsPowerLimit;
            LblPowerLimitTitle.Text = caps.SupportsPowerLimit ? "Power Limit" : "Power Limit (Locked by VBIOS)";
            LblPowerLimitTitle.Foreground = (System.Windows.Media.Brush)FindResource(caps.SupportsPowerLimit ? "TextPrimary" : "TextMuted");

            SliderTempLimit.Minimum = caps.MinTempLimitCelsius;
            SliderTempLimit.Maximum = caps.MaxTempLimitCelsius;
            SliderTempLimit.IsEnabled = caps.SupportsTempLimit;

            SliderCoreOffset.Minimum = caps.MinCoreOffsetMhz;
            SliderCoreOffset.Maximum = caps.MaxCoreOffsetMhz;
            SliderCoreOffset.IsEnabled = caps.SupportsClockOffsets;

            SliderMemOffset.Minimum = caps.MinMemoryOffsetMhz;
            SliderMemOffset.Maximum = caps.MaxMemoryOffsetMhz;
            SliderMemOffset.IsEnabled = caps.SupportsClockOffsets;

            SliderMaxVoltageCap.Minimum = caps.MinUndervoltMv;
            SliderMaxVoltageCap.Maximum = caps.MaxUndervoltMv;
            SliderMaxVoltageCap.IsEnabled = caps.SupportsUndervoltCap;
            ChkUndervoltCapEnabled.IsEnabled = caps.SupportsUndervoltCap;

            BtnApplyTuning.IsEnabled = caps.IsSupported;
            BtnResetDefaults.IsEnabled = caps.IsSupported;
            ChkFanCurveEnabled.IsEnabled = caps.SupportsFanControl;
            if (caps.SupportsFanControl)
            {
                FanStatusBadge.Text = $"Ready ({caps.FanSourceName})";
                FanStatusBadge.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            }
            else
            {
                FanStatusBadge.Text = "EC/BIOS Controlled (Locked by Laptop)";
                FanStatusBadge.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
            }
        }
    }

    private void UpdateDashboardGraph(double[] samples)
    {
        double w = DashGraphCanvas.ActualWidth;
        double h = DashGraphCanvas.ActualHeight;
        if (w < 20 || h < 20 || samples.Length < 2)
        {
            DashFrameTimePolyline.Points.Clear();
            return;
        }

        double maxMs = Math.Max(33.3, samples.Max() * 1.15);
        DashGraphScaleText.Text = $"Scale: 0 – {maxMs:F1} ms";

        double stepX = w / Math.Max(1, samples.Length - 1);
        var pts = new PointCollection(samples.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            double x = i * stepX;
            double norm = Math.Clamp(samples[i] / maxMs, 0.0, 1.0);
            double y = (h - 6) - norm * (h - 10) + 3;
            pts.Add(new WpfPoint(x, y));
        }

        DashFrameTimePolyline.Points = pts;
    }

    private void OnDashGraphSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (DashGraphMidLine != null && DashGraphCanvas.ActualWidth > 0 && DashGraphCanvas.ActualHeight > 0)
        {
            DashGraphMidLine.X2 = DashGraphCanvas.ActualWidth;
            double midY = DashGraphCanvas.ActualHeight / 2.0;
            DashGraphMidLine.Y1 = midY;
            DashGraphMidLine.Y2 = midY;
        }
    }

    private void OnToggleOverlayClick(object sender, RoutedEventArgs e)
    {
        _osd.OverlayVisible = !_osd.OverlayVisible;
        SetOverlayToggleState(_osd.OverlayVisible);
        _applyOsdCallback(_osd, ChkUnlockDrag.IsChecked == true);
        SaveActiveProfile();
    }

    private void OnHelpClick(object sender, RoutedEventArgs e)
    {
        string tabHeader = (MainTabs.SelectedItem as TabItem)?.Header?.ToString() ?? "Overview";
        var help = new HelpWindow(tabHeader) { Owner = this };
        help.ShowDialog();
    }

    private void RefreshModesGrid()
    {
        if (_profiles.Settings.ComputerModes == null || _profiles.Settings.ComputerModes.Count == 0)
        {
            _profiles.Settings.ComputerModes = ComputerModePreset.CreateDefaultModes();
        }

        ModesGrid.Children.Clear();
        var modes = _profiles.Settings.ComputerModes;
        var activeId = _profiles.Settings.ActiveModeId;

        for (int i = 0; i < modes.Count; i++)
        {
            int idx = i;
            var m = modes[i];
            bool isActive = m.Id.Equals(activeId, StringComparison.OrdinalIgnoreCase);
            bool isSelected = i == _selectedModeIndex;

            WpfColor accentColor;
            try
            {
                accentColor = (WpfColor)WpfColorConverter.ConvertFromString(m.AccentColorHex);
            }
            catch
            {
                accentColor = WpfColor.FromRgb(255, 107, 43);
            }

            var border = new Border
            {
                Background = (System.Windows.Media.Brush)FindResource("BgCard"),
                BorderBrush = isActive || isSelected
                    ? new SolidColorBrush(accentColor)
                    : (System.Windows.Media.Brush)FindResource("BorderSubtle"),
                BorderThickness = new Thickness(isActive ? 2 : 1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(12),
                Margin = new Thickness(4),
                Cursor = System.Windows.Input.Cursors.Hand
            };

            var stack = new StackPanel();
            var titleRow = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            titleRow.Children.Add(new TextBlock
            {
                Text = m.IconGlyph,
                FontSize = 16,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            titleRow.Children.Add(new TextBlock
            {
                Text = m.Name,
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(accentColor),
                VerticalAlignment = VerticalAlignment.Center
            });
            stack.Children.Add(titleRow);

            stack.Children.Add(new TextBlock
            {
                Text = m.Subtitle,
                FontSize = 11,
                Foreground = (System.Windows.Media.Brush)FindResource("TextMuted"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 6)
            });

            string brightLabel = m.ChangeBrightness ? $"{m.BrightnessPercent}%" : "Keep";
            stack.Children.Add(new TextBlock
            {
                Text = $"CPU {m.CpuMaxPercent}%  •  Bright {brightLabel}  •  OSD {(m.ShowOsd ? "On" : "Off")}",
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 10.5,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary"),
                Margin = new Thickness(0, 0, 0, 8)
            });

            var btn = new System.Windows.Controls.Button
            {
                Content = isActive ? "Active — Re-Apply" : "Apply Mode",
                Padding = new Thickness(10, 4, 10, 4),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left
            };
            btn.Click += (_, e) =>
            {
                e.Handled = true;
                _selectedModeIndex = idx;
                LoadSelectedModeEditor();
                ApplyComputerMode(m);
            };
            stack.Children.Add(btn);

            border.Child = stack;
            border.MouseLeftButtonDown += (_, _) =>
            {
                _selectedModeIndex = idx;
                LoadSelectedModeEditor();
                RefreshModesGrid();
            };

            ModesGrid.Children.Add(border);
        }

        LoadSelectedModeEditor();
    }

    private void LoadSelectedModeEditor()
    {
        var modes = _profiles.Settings.ComputerModes;
        if (modes.Count == 0) return;
        _selectedModeIndex = Math.Clamp(_selectedModeIndex, 0, modes.Count - 1);
        var m = modes[_selectedModeIndex];

        using (SuppressEvents())
        {
            SelectedModeEditTitle.Text = $"CUSTOMIZE MODE: {m.Name.ToUpperInvariant()}";
            SliderModeCpuPct.Value = CpuPerformanceService.ClampMaxPercent(m.CpuMaxPercent);
            LblModeCpuPct.Text = $"{CpuPerformanceService.ClampMaxPercent(m.CpuMaxPercent)}%";
            SliderModeBrightness.Value = Math.Clamp(m.BrightnessPercent, 0, 100);
            LblModeBrightness.Text = $"{Math.Clamp(m.BrightnessPercent, 0, 100)}%";
            ChkModeChangeBrightness.IsChecked = m.ChangeBrightness;
            ChkModeShowOsd.IsChecked = m.ShowOsd;
            ChkModeTrimRam.IsChecked = m.TrimRamOnApply;
            ChkModeResetGpu.IsChecked = m.ResetGpuToStock;
        }
    }

    private void OnModeEditorSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblModeCpuPct == null || LblModeBrightness == null) return;
        LblModeCpuPct.Text = $"{SliderModeCpuPct.Value:F0}%";
        LblModeBrightness.Text = $"{SliderModeBrightness.Value:F0}%";
    }

    private void OnSaveModeEditClick(object sender, RoutedEventArgs e)
    {
        var modes = _profiles.Settings.ComputerModes;
        if (_selectedModeIndex < 0 || _selectedModeIndex >= modes.Count) return;
        var m = modes[_selectedModeIndex];
        m.CpuMaxPercent = CpuPerformanceService.ClampMaxPercent((int)Math.Round(SliderModeCpuPct.Value));
        m.BrightnessPercent = Math.Clamp((int)Math.Round(SliderModeBrightness.Value), 0, 100);
        m.ChangeBrightness = ChkModeChangeBrightness.IsChecked == true;
        m.ShowOsd = ChkModeShowOsd.IsChecked == true;
        m.TrimRamOnApply = ChkModeTrimRam.IsChecked == true;
        m.ResetGpuToStock = ChkModeResetGpu.IsChecked == true;
        _profiles.Save();
        ModeStatusText.Text = $"Saved custom settings for '{m.Name}'.";
        RefreshModesGrid();
    }

    private void OnApplySelectedModeClick(object sender, RoutedEventArgs e)
    {
        OnSaveModeEditClick(sender, e);
        var modes = _profiles.Settings.ComputerModes;
        if (_selectedModeIndex >= 0 && _selectedModeIndex < modes.Count)
        {
            ApplyComputerMode(modes[_selectedModeIndex]);
        }
    }

    private void ApplyComputerMode(ComputerModePreset mode)
    {
        if (_modeApplyBusy) return;
        _modeApplyBusy = true;
        ModeStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        ModeStatusText.Text = $"Applying '{mode.Name}'...";

        int fgPid = _lastForegroundPid;
        var modeSnapshot = mode;

        Task.Run(() => ComputerModeService.ApplyMode(modeSnapshot, fgPid)).ContinueWith(t =>
        {
            _modeApplyBusy = false;
            if (t.IsFaulted || _allowClose) return;
            var result = t.Result;

            _osd.OverlayVisible = modeSnapshot.ShowOsd;
            SetOverlayToggleState(_osd.OverlayVisible);
            _applyOsdCallback(_osd, ChkUnlockDrag.IsChecked == true);

            if (modeSnapshot.ResetGpuToStock && _tuningProvider.Capabilities.IsSupported)
            {
                _tuning.PowerLimitPercent = 100;
                _tuning.TempLimitCelsius = 83;
                _tuning.CoreClockOffsetMhz = 0;
                _tuning.MemoryClockOffsetMhz = 0;
                _tuning.UndervoltCapEnabled = false;
                _tuning.FanCurveEnabled = false;
                _fanCurve.UpdateConfig(_tuning);
                _ = _tuningProvider.ResetToDefaults();

                using (SuppressEvents())
                {
                    SliderPowerLimit.Value = Math.Clamp(100, SliderPowerLimit.Minimum, SliderPowerLimit.Maximum);
                    SliderTempLimit.Value = Math.Clamp(83, SliderTempLimit.Minimum, SliderTempLimit.Maximum);
                    SliderCoreOffset.Value = 0;
                    SliderMemOffset.Value = 0;
                    ChkUndervoltCapEnabled.IsChecked = false;
                    ChkFanCurveEnabled.IsChecked = false;
                    UpdateTuningLabels();
                }
                RedrawFanCurve();
            }

            _profiles.Settings.ActiveModeId = modeSnapshot.Id;
            SaveActiveProfile();

            ModeStatusText.Foreground = (System.Windows.Media.Brush)FindResource(result.Success ? "GoodBrush" : "WarnBrush");
            ModeStatusText.Text = result.Summary;

            RefreshCpuPerfUi();
            RefreshPowerPlansUi();
            if (modeSnapshot.ChangeBrightness) RefreshDisplaysUi();
            RefreshModesGrid();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    public void ApplyModeFromExternal(ComputerModePreset mode) => ApplyComputerMode(mode);

    private void RefreshCpuPerfUi()
    {
        try
        {
            var state = CpuPerformanceService.ReadCurrentState();
            using (SuppressEvents())
            {
                SliderCpuMaxLock.Value = state.MaxPercentAc;
                LblCpuMaxLock.Text = $"{state.MaxPercentAc}%";
                SelectComboTag(ComboCpuBoostMode, state.BoostModeAc.ToString());
                int capMhz = CpuPerformanceService.CalculateMaxFreqMhz(state.BaseClockMhz, state.MaxPercentAc);
                string capTxt = capMhz > 0 ? $"{capMhz} MHz hard cap (of {state.BaseClockMhz} MHz base)" : "Uncapped (Full Turbo)";
                CpuPerfCurrentText.Text = state.IsReadable
                    ? $"Active Cap: {state.MaxPercentAc}% AC / {state.MaxPercentDc}% DC  •  {capTxt}  •  Boost: {CpuPerformanceService.FormatBoostMode(state.BoostModeAc)}"
                    : "Windows power policy active (values ready to apply).";
            }
            UpdateCpuConflictWarningUi();
        }
        catch (Exception ex)
        {
            CpuPerfCurrentText.Text = $"CPU policy read error: {ex.Message}";
        }
    }

    private IReadOnlyList<string> UpdateCpuConflictWarningUi()
    {
        var conflicts = CpuPerformanceService.DetectConflictingCpuTuners();
        if (conflicts.Count > 0)
        {
            string names = string.Join(", ", conflicts);
            CpuConflictWarningText.Text =
                $"⚠ Conflicting CPU tuner running: {names}. It writes directly to CPU hardware MSRs and can override Windows power-plan frequency locks. Close/pause {names} for Power Plan caps to take effect, OR use 'Force Hard Cap' on the right (kernel Job Object + Core Affinity works even alongside {names}).";
            CpuConflictWarningBanner.Visibility = Visibility.Visible;
        }
        else
        {
            CpuConflictWarningBanner.Visibility = Visibility.Collapsed;
        }
        return conflicts;
    }

    private void OnCpuPerfSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblCpuMaxLock == null) return;
        LblCpuMaxLock.Text = $"{SliderCpuMaxLock.Value:F0}%";
    }

    private void OnCpuPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string s && int.TryParse(s, out int pct))
        {
            SliderCpuMaxLock.Value = CpuPerformanceService.ClampMaxPercent(pct);
            if (pct <= 50) SelectComboTag(ComboCpuBoostMode, CpuBoostMode.Disabled.ToString());
            else if (pct <= 85) SelectComboTag(ComboCpuBoostMode, CpuBoostMode.EfficientEnabled.ToString());
            else if (pct == 99) SelectComboTag(ComboCpuBoostMode, CpuBoostMode.Disabled.ToString());
            else SelectComboTag(ComboCpuBoostMode, CpuBoostMode.Aggressive.ToString());
            OnApplyCpuPerfClick(sender, e);
        }
    }

    private void OnApplyCpuPerfClick(object sender, RoutedEventArgs e)
    {
        int pct = CpuPerformanceService.ClampMaxPercent((int)Math.Round(SliderCpuMaxLock.Value));
        var boost = CpuBoostMode.Aggressive;
        if (ComboCpuBoostMode.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<CpuBoostMode>(tag, out var parsed))
        {
            boost = parsed;
        }

        bool okPct = CpuPerformanceService.SetMaxProcessorPercent(pct);
        // Only apply chosen boost mode at 100%; below 100% SetMaxProcessorPercent disables Turbo so HWP can't bypass the cap
        bool okBoost = pct < 100 || CpuPerformanceService.SetBoostMode(boost);
        int freqCap = CpuPerformanceService.CalculateMaxFreqMhz(CpuPerformanceService.ReadBaseClockMhz(), pct);
        var conflicts = UpdateCpuConflictWarningUi();

        if (okPct && okBoost && pct < 100 && conflicts.Count > 0)
        {
            string names = string.Join(", ", conflicts);
            CpuPerfStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
            CpuPerfStatusText.Text = $"Windows cap set to {pct}% (~{freqCap} MHz, OS P-states + Turbo Off), BUT {names} is running and may hold hardware clocks higher via MSRs. Pause/close {names} or click 'Force Hard Cap' on the right!";
        }
        else
        {
            CpuPerfStatusText.Foreground = (System.Windows.Media.Brush)FindResource(okPct && okBoost ? "GoodBrush" : "WarnBrush");
            CpuPerfStatusText.Text = okPct && okBoost
                ? (pct < 100
                    ? $"Applied hard CPU lock: {pct}% (max ~{freqCap} MHz, OS P-states + Boost Policy 0% + Throttle States On)."
                    : $"Applied full CPU power: 100% (Uncapped)  •  Turbo Boost: {CpuPerformanceService.FormatBoostMode(boost)}.")
                : $"CPU cap applied={okPct}, boost mode applied={okBoost}. (Try running as Administrator.)";
        }
        RefreshCpuPerfUi();
    }

    private void OnResetCpuPerfClick(object sender, RoutedEventArgs e)
    {
        SliderCpuMaxLock.Value = 100;
        SelectComboTag(ComboCpuBoostMode, CpuBoostMode.Aggressive.ToString());
        OnApplyCpuPerfClick(sender, e);
    }

    private void InitForceCpuLimiterUi()
    {
        int totalCores = Math.Max(1, Environment.ProcessorCount);
        using (SuppressEvents())
        {
            SliderActiveCores.Maximum = totalCores;
            SliderActiveCores.Value = Math.Max(1, totalCores / 2);
            LblForceCpuCap.Text = $"{(int)Math.Round(SliderForceCpuCap.Value)}%";
            LblActiveCores.Text = $"{(int)Math.Round(SliderActiveCores.Value)} / {totalCores}";
        }
        RefreshForceTargetsUi();
    }

    private void RefreshForceTargetsUi()
    {
        _forceTargetCache.Clear();
        ComboForceTarget.Items.Clear();
        ComboForceTarget.Items.Add(new ComboBoxItem { Content = "All Heavy User Apps (Safe)", Tag = -1 });

        foreach (var p in CpuForceLimiterService.GetCandidateProcesses(15))
        {
            _forceTargetCache.Add(p);
            ComboForceTarget.Items.Add(new ComboBoxItem
            {
                Content = $"{p.Name} (PID {p.Pid} • {p.WorkingSetMb:F0} MB)",
                Tag = p.Pid
            });
        }
        ComboForceTarget.SelectedIndex = 0;
    }

    private void OnForceCpuSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblForceCpuCap == null || LblActiveCores == null) return;
        int totalCores = Math.Max(1, Environment.ProcessorCount);
        LblForceCpuCap.Text = $"{(int)Math.Round(SliderForceCpuCap.Value)}%";
        LblActiveCores.Text = $"{(int)Math.Round(SliderActiveCores.Value)} / {totalCores}";
    }

    private void OnRefreshForceTargetsClick(object sender, RoutedEventArgs e) => RefreshForceTargetsUi();

    private void OnForceCpuCapClick(object sender, RoutedEventArgs e)
    {
        if (_cpuForceBusy) return;
        _cpuForceBusy = true;
        int cap = (int)Math.Round(SliderForceCpuCap.Value);
        int cores = (int)Math.Round(SliderActiveCores.Value);
        int? pid = null;
        if (ComboForceTarget.SelectedItem is ComboBoxItem ci && ci.Tag is int id && id > 0)
        {
            pid = id;
        }
        bool lowerPrio = ChkForceLowerPriority.IsChecked == true;
        ForceCpuStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        ForceCpuStatusText.Text = "Applying kernel CPU hard cap...";

        Task.Run(() => _cpuForceLimiter.ApplyForceLimit(cap, cores, pid, lowerPrio)).ContinueWith(t =>
        {
            _cpuForceBusy = false;
            if (t.IsFaulted || _allowClose) return;
            var res = t.Result;
            ForceCpuStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.JobCapActive ? "GoodBrush" : "WarnBrush");
            ForceCpuStatusText.Text = res.Summary;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnReleaseForceCpuCapClick(object sender, RoutedEventArgs e)
    {
        if (_cpuForceBusy) return;
        _cpuForceBusy = true;
        ForceCpuStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        ForceCpuStatusText.Text = "Releasing kernel CPU hard cap...";

        Task.Run(_cpuForceLimiter.ReleaseAllLimits).ContinueWith(t =>
        {
            _cpuForceBusy = false;
            if (t.IsFaulted || _allowClose) return;
            ForceCpuStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
            ForceCpuStatusText.Text = t.Result;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnRestartAdminClick(object sender, RoutedEventArgs e)
    {
        var app = System.Windows.Application.Current as App;
        app?.ReleaseSingleInstanceForRestart();
        if (Win32Interop.RestartElevated())
        {
            _allowClose = true;
            _exitCallback();
        }
        else
        {
            app?.ReacquireSingleInstanceAfterFailedRestart();
        }
    }

    private void OnBenchmarkToggleClick(object sender, RoutedEventArgs e)
    {
        if (!_benchmark.IsRecording)
        {
            string label = string.IsNullOrWhiteSpace(_profiles.ActiveProfile.Name) ? "session" : _profiles.ActiveProfile.Name;
            string path = _benchmark.Start(label);
            BenchmarkToggleButton.Content = "Stop Recording";
            BenchmarkStatusText.Text = $"Recording to {System.IO.Path.GetFileName(path)}...";
        }
        else
        {
            var summary = _benchmark.Stop();
            BenchmarkToggleButton.Content = "Start Recording";
            if (summary != null)
            {
                BenchmarkStatusText.Text = $"Saved {summary.SampleCount} samples ({summary.DurationSeconds:F0}s) | Avg FPS: {summary.AverageFps:F0} | Min 1%: {summary.MinOnePercentLowFps:F0} | GPU Max: {summary.MaxGpuTempC:F0}°C ({System.IO.Path.GetFileName(summary.FilePath)})";
                RefreshBenchmarkListUi();
            }
        }
    }

    private void OnRefreshBenchmarksClick(object sender, RoutedEventArgs e) => RefreshBenchmarkListUi();

    private static string? FindRazerBladeControlExe()
    {
        string[] candidates =
        [
            Environment.GetEnvironmentVariable("RAZER_BLADE_CONTROL_EXE") ?? string.Empty,
            System.IO.Path.Combine(AppContext.BaseDirectory, "RazerBladeControl.exe"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RazerBladeControl", "RazerBladeControl.exe"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RazerBladeControl", "RazerBladeControl.exe"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "RazerBladeControl", "bin", "Release", "net10.0-windows", "RazerBladeControl.exe"),
        ];

        foreach (string p in candidates)
        {
            if (!string.IsNullOrWhiteSpace(p) && File.Exists(p))
            {
                return p;
            }
        }

        return null;
    }

    private void OnOpenRazerControlClick(object sender, RoutedEventArgs e)
    {
        var razerExe = _razerControlExePath ?? FindRazerBladeControlExe();
        if (string.IsNullOrEmpty(razerExe) || !File.Exists(razerExe))
        {
            _razerControlExePath = null;
            if (DashRazerCard != null)
            {
                DashRazerCard.Visibility = Visibility.Collapsed;
            }
            FooterStatusText.Text = "RazerBladeControl.exe was not found on this PC.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(razerExe)
            {
                WorkingDirectory = System.IO.Path.GetDirectoryName(razerExe) ?? string.Empty,
                UseShellExecute = true
            });
            FooterStatusText.Text = "Launched RazerBladeControl.exe.";
        }
        catch (Exception ex)
        {
            FooterStatusText.Text = "Failed to launch RazerBladeControl: " + ex.Message;
        }
    }

    private void RefreshBenchmarkListUi()
    {
        var files = BenchmarkLogger.ListBenchmarkFiles(_store.BenchmarksDirectory);
        ComboBenchBaseline.Items.Clear();
        ComboBenchAfter.Items.Clear();
        foreach (var path in files)
        {
            string name = System.IO.Path.GetFileName(path);
            ComboBenchBaseline.Items.Add(new ComboBoxItem { Content = name, Tag = path });
            ComboBenchAfter.Items.Add(new ComboBoxItem { Content = name, Tag = path });
        }
        if (files.Count >= 2)
        {
            ComboBenchAfter.SelectedIndex = 0;
            ComboBenchBaseline.SelectedIndex = 1;
        }
        else if (files.Count == 1)
        {
            ComboBenchBaseline.SelectedIndex = 0;
            ComboBenchAfter.SelectedIndex = 0;
        }
    }

    private void OnCompareBenchmarksClick(object sender, RoutedEventArgs e)
    {
        if (ComboBenchBaseline.SelectedItem is not ComboBoxItem bItem || bItem.Tag is not string bPath ||
            ComboBenchAfter.SelectedItem is not ComboBoxItem aItem || aItem.Tag is not string aPath)
        {
            BenchCompareText.Text = "Select both a Baseline (Before) and After CSV run.";
            return;
        }

        var b = BenchmarkLogger.ParseCsv(bPath);
        var a = BenchmarkLogger.ParseCsv(aPath);
        if (b == null || a == null)
        {
            BenchCompareText.Text = "Could not parse one or both CSV files.";
            return;
        }

        var cmp = BenchmarkLogger.Compare(b, a);
        BenchCompareText.Foreground = (System.Windows.Media.Brush)FindResource("TextPrimary");
        BenchCompareText.Text =
            $"FPS: {b.AverageFps:F1} → {a.AverageFps:F1} ({cmp.DeltaAvgFps:+0.0;-0.0;0.0})  |  " +
            $"1% Low: {b.MinOnePercentLowFps:F0} → {a.MinOnePercentLowFps:F0} ({cmp.DeltaOnePctLow:+0;-0;0})\n" +
            $"GPU °C: {b.AverageGpuTempC:F1} → {a.AverageGpuTempC:F1} ({cmp.DeltaAvgGpuTempC:+0.0;-0.0;0.0}°C, Max {cmp.DeltaMaxGpuTempC:+0.0;-0.0;0.0}°C)  |  " +
            $"CPU °C: {b.AverageCpuTempC:F1} → {a.AverageCpuTempC:F1} ({cmp.DeltaAvgCpuTempC:+0.0;-0.0;0.0}°C)  |  " +
            $"GPU W: {b.AverageGpuPowerW:F1} → {a.AverageGpuPowerW:F1} ({cmp.DeltaAvgGpuPowerW:+0.0;-0.0;0.0}W)";
    }

    private void OnOpenBenchmarksFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_store.BenchmarksDirectory);
            Process.Start(new ProcessStartInfo { FileName = _store.BenchmarksDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetFooterNotice($"Could not open benchmarks folder: {ex.Message}");
        }
    }

    private void OnOpenConfigFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(_store.ConfigDirectory);
            Process.Start(new ProcessStartInfo { FileName = _store.ConfigDirectory, UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetFooterNotice($"Could not open config folder: {ex.Message}");
        }
    }

    private void PopulateAddMetricCombo()
    {
        ComboAddMetric.Items.Clear();
        foreach (var id in Enum.GetValues<OsdMetricId>())
        {
            ComboAddMetric.Items.Add(new ComboBoxItem
            {
                Content = OsdFormatter.GetMetricDisplayName(id),
                Tag = id
            });
        }
        if (ComboAddMetric.Items.Count > 0)
        {
            ComboAddMetric.SelectedIndex = 0;
        }
    }

    private void SyncOsdCheckboxesFromModel()
    {
        using (SuppressEvents())
        {
            ChkShowFrameTimeGraph.IsChecked = _osd.ShowFrameTimeGraph;
            ChkEnableShadow.IsChecked = _osd.EnableTextShadow;
            ChkShowBorder.IsChecked = _osd.ShowBorder;
            SelectComboTag(ComboMaxLines, _osd.MaxLines.ToString());
            SelectComboTag(ComboMaxItemsPerLine, _osd.MaxItemsPerLine.ToString());
            SelectComboTag(ComboSeparator, _osd.ItemSeparator);
            SliderRefreshMs.Value = _osd.RefreshIntervalMs;
            LblRefreshMs.Text = $"{_osd.RefreshIntervalMs} ms";
            RefreshLinesListBox(OsdLinesListBox.SelectedIndex >= 0 ? OsdLinesListBox.SelectedIndex : 0);
        }
    }

    private void RefreshLinesListBox(int selectIndex = -1)
    {
        using (SuppressEvents())
        {
            int prevIdx = selectIndex >= 0 ? selectIndex : OsdLinesListBox.SelectedIndex;
            OsdLinesListBox.Items.Clear();

            for (int i = 0; i < _osd.CustomLines.Count; i++)
            {
                var line = _osd.CustomLines[i];
                string label = string.IsNullOrWhiteSpace(line.Label) ? "(no label)" : line.Label.Trim();
                string itemsPreview = line.Items.Count > 0
                    ? string.Join(", ", line.Items.Select(OsdFormatter.GetMetricDisplayName))
                    : "(empty)";
                OsdLinesListBox.Items.Add($"{i + 1}. [{label}]  {itemsPreview}");
            }

            if (_osd.CustomLines.Count > 0)
            {
                int target = Math.Clamp(prevIdx < 0 ? 0 : prevIdx, 0, _osd.CustomLines.Count - 1);
                OsdLinesListBox.SelectedIndex = target;
                RefreshSelectedLineEditor(target);
            }
            else
            {
                LineItemsListBox.Items.Clear();
                TxtLineLabel.Text = string.Empty;
            }
        }
    }

    private void RefreshSelectedLineEditor(int lineIndex, int selectItemIndex = -1)
    {
        using (SuppressEvents())
        {
            LineItemsListBox.Items.Clear();
            if (lineIndex >= 0 && lineIndex < _osd.CustomLines.Count)
            {
                var line = _osd.CustomLines[lineIndex];
                TxtLineLabel.Text = line.Label;
                foreach (var item in line.Items)
                {
                    LineItemsListBox.Items.Add(new ListBoxItem
                    {
                        Content = OsdFormatter.GetMetricDisplayName(item),
                        Tag = item
                    });
                }

                if (line.Items.Count > 0)
                {
                    LineItemsListBox.SelectedIndex = Math.Clamp(selectItemIndex < 0 ? 0 : selectItemIndex, 0, line.Items.Count - 1);
                }
            }
            else
            {
                TxtLineLabel.Text = string.Empty;
            }
        }
    }

    private void CommitOsdLinesChange()
    {
        _applyOsdCallback?.Invoke(_osd, ChkUnlockDrag.IsChecked == true);
        RefreshOsdPreview();
        ScheduleSaveActiveProfile();
    }

    private void RefreshOsdPreview()
    {
        var snap = _lastSnapshot ?? new TelemetrySnapshot(
            DateTime.UtcNow,
            new FrameMetrics(144, 102, 88, 6.9, "Game", 0, true, "OK", []),
            new CpuMetrics("CPU", 3500, 38.0, 42, 65, true, true),
            new GpuMetrics("GPU", GpuVendor.Nvidia, 1850, 4004, 72.0, 94, 71, 65, 2400, 4120, 6144, true, true, true, 900, true),
            new RamMetrics(9.4, 16.0, 3200, "Game"),
            new NetworkMetrics(28, 3, true));

        byte alpha = (byte)Math.Clamp(Math.Round(_osd.BackgroundOpacity * 255), 0, 255);
        PreviewBorder.Background = GetCachedPreviewBrush($"bg_{alpha}", WpfColor.FromArgb(alpha, 11, 13, 18));
        PreviewBorder.CornerRadius = new CornerRadius(Math.Clamp(_osd.CornerRadius, 0, 12));
        PreviewBorder.BorderThickness = new Thickness(_osd.ShowBorder ? 1 : 0);

        var rows = OsdFormatter.FormatRenderedRows(snap, _osd);
        int count = Math.Min(rows.Count, 8);
        var ff = new System.Windows.Media.FontFamily(string.IsNullOrWhiteSpace(_osd.FontFamilyName) ? "Consolas" : _osd.FontFamilyName);
        var fw = _osd.FontWeightName switch
        {
            "Normal" => FontWeights.Normal,
            "SemiBold" => FontWeights.SemiBold,
            "ExtraBold" => FontWeights.ExtraBold,
            "Black" => FontWeights.Black,
            _ => FontWeights.Bold
        };
        double fontSize = Math.Clamp(_osd.FontSize - 1, 9, 14);

        while (_previewLineBlocks.Count < count)
        {
            var tb = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
            _previewLineBlocks.Add(tb);
            PreviewLinesStack.Children.Add(tb);
        }

        for (int i = 0; i < count; i++)
        {
            var row = rows[i];
            WpfColor c;
            try { c = (WpfColor)WpfColorConverter.ConvertFromString(row.ColorHex); }
            catch { c = Colors.White; }

            var tb = _previewLineBlocks[i];
            tb.Text = row.Text;
            tb.Foreground = GetCachedPreviewBrush(row.ColorHex ?? "#FFFFFF", c);
            tb.FontFamily = ff;
            tb.FontWeight = fw;
            tb.FontSize = fontSize;
            tb.Visibility = Visibility.Visible;
        }

        for (int i = count; i < _previewLineBlocks.Count; i++)
        {
            _previewLineBlocks[i].Visibility = Visibility.Collapsed;
        }
    }

    private SolidColorBrush GetCachedPreviewBrush(string key, WpfColor color)
    {
        if (_previewBrushCache.TryGetValue(key, out var cached))
        {
            return cached;
        }
        var brush = CreateFrozenBrush(color);
        if (_previewBrushCache.Count < 64)
        {
            _previewBrushCache[key] = brush;
        }
        return brush;
    }

    private void OnSelectedLineChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        RefreshSelectedLineEditor(OsdLinesListBox.SelectedIndex);
    }

    private void OnLineLimitChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        if (ComboMaxLines.SelectedItem is ComboBoxItem ml && ml.Tag is string mlTag && int.TryParse(mlTag, out int maxLines))
        {
            _osd.MaxLines = maxLines;
        }
        if (ComboMaxItemsPerLine.SelectedItem is ComboBoxItem mi && mi.Tag is string miTag && int.TryParse(miTag, out int maxItems))
        {
            _osd.MaxItemsPerLine = maxItems;
        }
        if (ComboSeparator.SelectedItem is ComboBoxItem sp && sp.Tag is string sep)
        {
            _osd.ItemSeparator = sep;
        }
        if (ComboLayoutMode.SelectedItem is ComboBoxItem lm && lm.Tag is string lmTag && Enum.TryParse<OsdLayoutMode>(lmTag, out var mode))
        {
            _osd.LayoutMode = mode;
        }
        CommitOsdLinesChange();
    }

    private void OnAddLineClick(object sender, RoutedEventArgs e)
    {
        _osd.CustomLines.Add(new OsdLineConfig("NEW", "#FFFFFF", [OsdMetricId.Fps]));
        int idx = _osd.CustomLines.Count - 1;
        RefreshLinesListBox(idx);
        CommitOsdLinesChange();
    }

    private void OnRemoveLineClick(object sender, RoutedEventArgs e)
    {
        int idx = OsdLinesListBox.SelectedIndex;
        if (idx < 0 || idx >= _osd.CustomLines.Count || _osd.CustomLines.Count <= 1) return;
        _osd.CustomLines.RemoveAt(idx);
        RefreshLinesListBox(Math.Max(0, idx - 1));
        CommitOsdLinesChange();
    }

    private void OnMoveLineUpClick(object sender, RoutedEventArgs e)
    {
        int idx = OsdLinesListBox.SelectedIndex;
        if (idx <= 0 || idx >= _osd.CustomLines.Count) return;
        (_osd.CustomLines[idx - 1], _osd.CustomLines[idx]) = (_osd.CustomLines[idx], _osd.CustomLines[idx - 1]);
        RefreshLinesListBox(idx - 1);
        CommitOsdLinesChange();
    }

    private void OnMoveLineDownClick(object sender, RoutedEventArgs e)
    {
        int idx = OsdLinesListBox.SelectedIndex;
        if (idx < 0 || idx >= _osd.CustomLines.Count - 1) return;
        (_osd.CustomLines[idx + 1], _osd.CustomLines[idx]) = (_osd.CustomLines[idx], _osd.CustomLines[idx + 1]);
        RefreshLinesListBox(idx + 1);
        CommitOsdLinesChange();
    }

    private void OnLineLabelChanged(object sender, TextChangedEventArgs e)
    {
        if (IsSuppressed) return;
        int idx = OsdLinesListBox.SelectedIndex;
        if (idx < 0 || idx >= _osd.CustomLines.Count) return;
        _osd.CustomLines[idx].Label = TxtLineLabel.Text;

        using (SuppressEvents())
        {
            var line = _osd.CustomLines[idx];
            string label = string.IsNullOrWhiteSpace(line.Label) ? "(no label)" : line.Label.Trim();
            string itemsPreview = line.Items.Count > 0 ? string.Join(", ", line.Items.Select(OsdFormatter.GetMetricDisplayName)) : "(empty)";
            OsdLinesListBox.Items[idx] = $"{idx + 1}. [{label}]  {itemsPreview}";
            OsdLinesListBox.SelectedIndex = idx;
        }

        CommitOsdLinesChange();
    }

    private void OnLineColorClick(object sender, RoutedEventArgs e)
    {
        int idx = OsdLinesListBox.SelectedIndex;
        if (idx < 0 || idx >= _osd.CustomLines.Count) return;
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string hex)
        {
            _osd.CustomLines[idx].ColorHex = hex;
            CommitOsdLinesChange();
        }
    }

    private void OnAddItemClick(object sender, RoutedEventArgs e)
    {
        int lineIdx = OsdLinesListBox.SelectedIndex;
        if (lineIdx < 0 || lineIdx >= _osd.CustomLines.Count) return;
        if (ComboAddMetric.SelectedItem is ComboBoxItem item && item.Tag is OsdMetricId id)
        {
            _osd.CustomLines[lineIdx].Items.Add(id);
            RefreshLinesListBox(lineIdx);
            RefreshSelectedLineEditor(lineIdx, _osd.CustomLines[lineIdx].Items.Count - 1);
            CommitOsdLinesChange();
        }
    }

    private void OnRemoveItemClick(object sender, RoutedEventArgs e)
    {
        int lineIdx = OsdLinesListBox.SelectedIndex;
        int itemIdx = LineItemsListBox.SelectedIndex;
        if (lineIdx < 0 || lineIdx >= _osd.CustomLines.Count) return;
        var items = _osd.CustomLines[lineIdx].Items;
        if (itemIdx < 0 || itemIdx >= items.Count) return;
        items.RemoveAt(itemIdx);
        RefreshLinesListBox(lineIdx);
        RefreshSelectedLineEditor(lineIdx, Math.Max(0, itemIdx - 1));
        CommitOsdLinesChange();
    }

    private void OnMoveItemUpClick(object sender, RoutedEventArgs e)
    {
        int lineIdx = OsdLinesListBox.SelectedIndex;
        int itemIdx = LineItemsListBox.SelectedIndex;
        if (lineIdx < 0 || lineIdx >= _osd.CustomLines.Count || itemIdx <= 0) return;
        var items = _osd.CustomLines[lineIdx].Items;
        (items[itemIdx - 1], items[itemIdx]) = (items[itemIdx], items[itemIdx - 1]);
        RefreshLinesListBox(lineIdx);
        RefreshSelectedLineEditor(lineIdx, itemIdx - 1);
        CommitOsdLinesChange();
    }

    private void OnMoveItemDownClick(object sender, RoutedEventArgs e)
    {
        int lineIdx = OsdLinesListBox.SelectedIndex;
        int itemIdx = LineItemsListBox.SelectedIndex;
        if (lineIdx < 0 || lineIdx >= _osd.CustomLines.Count || itemIdx < 0) return;
        var items = _osd.CustomLines[lineIdx].Items;
        if (itemIdx >= items.Count - 1) return;
        (items[itemIdx + 1], items[itemIdx]) = (items[itemIdx], items[itemIdx + 1]);
        RefreshLinesListBox(lineIdx);
        RefreshSelectedLineEditor(lineIdx, itemIdx + 1);
        CommitOsdLinesChange();
    }

    private void OnPresetAllClick(object sender, RoutedEventArgs e)
    {
        _osd.ApplyPresetAll();
        SyncOsdCheckboxesFromModel();
        CommitOsdLinesChange();
    }

    private void OnPresetDefaultClick(object sender, RoutedEventArgs e)
    {
        _osd.ApplyPresetDefault();
        SyncOsdCheckboxesFromModel();
        CommitOsdLinesChange();
    }

    private void OnPresetCompactClick(object sender, RoutedEventArgs e)
    {
        _osd.ApplyPresetCompact();
        SyncOsdCheckboxesFromModel();
        CommitOsdLinesChange();
    }

    private void OnPresetMinimalClick(object sender, RoutedEventArgs e)
    {
        _osd.ApplyPresetMinimal();
        SyncOsdCheckboxesFromModel();
        CommitOsdLinesChange();
    }

    private void OnOsdSettingChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;

        _osd.ShowFrameTimeGraph = ChkShowFrameTimeGraph.IsChecked == true;
        _osd.EnableDynamicTempColors = ChkDynamicTempColors.IsChecked == true;
        _osd.EnableTextShadow = ChkEnableShadow.IsChecked == true;
        _osd.ShowBorder = ChkShowBorder.IsChecked == true;
        _osd.OverlayVisible = ChkOverlayVisible.IsChecked == true;
        ToggleOverlayButton.Content = _osd.OverlayVisible ? "Hide OSD" : "Show OSD";

        CommitOsdLinesChange();
    }

    private static void SelectComboTag(System.Windows.Controls.ComboBox combo, string tagValue)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (item.Tag is string tag && tag == tagValue)
            {
                combo.SelectedItem = item;
                break;
            }
        }
    }

    private void OnPerfModeSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        if (ComboPerfMode.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<OsdPerformanceMode>(tag, out var mode))
        {
            _osd.ApplyPerformanceMode(mode);
            SyncOsdCheckboxesFromModel();
            CommitOsdLinesChange();
        }
    }

    private void OnStyleComboChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        if (ComboFontFamily.SelectedItem is ComboBoxItem ff && ff.Content is string family)
        {
            _osd.FontFamilyName = family;
        }
        if (ComboFontWeight.SelectedItem is ComboBoxItem fw && fw.Content is string weight)
        {
            _osd.FontWeightName = weight;
        }

        CommitOsdLinesChange();
    }

    private void OnCategoryColorClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string tag)
        {
            var parts = tag.Split(':');
            if (parts.Length != 2) return;
            string category = parts[0];
            string hex = parts[1];
            switch (category)
            {
                case "Accent": _osd.AccentColorHex = hex; break;
                case "Cpu": _osd.CpuColorHex = hex; break;
                case "Gpu": _osd.GpuColorHex = hex; break;
                case "Ram": _osd.RamColorHex = hex; break;
                case "Other": _osd.OtherColorHex = hex; break;
            }

            // Propagate category swatch change to matching lines in CustomLines so the OSD updates immediately
            foreach (var line in _osd.CustomLines)
            {
                if (line.Items.Count == 0) continue;
                bool matches = category switch
                {
                    "Accent" => line.Items.Any(m => m is OsdMetricId.Fps or OsdMetricId.OnePercentLow or OsdMetricId.PointOnePercentLow or OsdMetricId.FrameTimeMs),
                    "Cpu" => line.Items.Any(m => m is OsdMetricId.CpuUsage or OsdMetricId.CpuClock or OsdMetricId.CpuTemp or OsdMetricId.CpuPower),
                    "Gpu" => line.Items.Any(m => m is OsdMetricId.GpuUsage or OsdMetricId.GpuClock or OsdMetricId.GpuTemp or OsdMetricId.GpuPower or OsdMetricId.GpuVoltage or OsdMetricId.GpuVram or OsdMetricId.GpuVramPercent or OsdMetricId.GpuMemClock),
                    "Ram" => line.Items.Any(m => m is OsdMetricId.RamPercent or OsdMetricId.RamGb),
                    "Other" => line.Items.Any(m => m is OsdMetricId.ProcessRam or OsdMetricId.ProcessName or OsdMetricId.GpuFanPercent or OsdMetricId.GpuFanRpm or OsdMetricId.ClockTime or OsdMetricId.NetworkPing or OsdMetricId.NetworkJitter or OsdMetricId.NetworkDownload or OsdMetricId.NetworkUpload),
                    _ => false
                };
                if (matches)
                {
                    line.ColorHex = hex;
                }
            }

            CommitOsdLinesChange();
        }
    }

    private void OnUnlockDragChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        bool unlocked = ChkUnlockDrag.IsChecked == true;
        _osd.ClickThrough = !unlocked;
        _applyOsdCallback(_osd, unlocked);
        SaveActiveProfile();
    }

    private void OnAnchorSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        if (ComboAnchor.SelectedItem is ComboBoxItem item && item.Tag is string tag && Enum.TryParse<OsdAnchor>(tag, out var anchor))
        {
            _osd.Anchor = anchor;
            _applyOsdCallback(_osd, ChkUnlockDrag.IsChecked == true);
            SaveActiveProfile();
        }
    }

    private void OnOsdSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || _profiles == null || LblFontSize == null || LblLineSpacing == null ||
            LblPaddingCorner == null || LblOpacity == null || LblRefreshMs == null) return;

        _osd.FontSize = SliderFontSize.Value;
        _osd.LineSpacing = SliderLineSpacing.Value;
        _osd.PaddingSize = SliderPadding.Value;
        _osd.CornerRadius = SliderCorner.Value;
        _osd.BackgroundOpacity = SliderOpacity.Value / 100.0;
        _osd.RefreshIntervalMs = (int)SliderRefreshMs.Value;

        LblFontSize.Text = $"{_osd.FontSize:F1} px";
        LblLineSpacing.Text = $"{_osd.LineSpacing:F0} px";
        LblPaddingCorner.Text = $"{_osd.PaddingSize:F0} / {_osd.CornerRadius:F0} px";
        LblOpacity.Text = $"{SliderOpacity.Value:F0}%";
        LblRefreshMs.Text = $"{_osd.RefreshIntervalMs} ms";

        _applyOsdCallback?.Invoke(_osd, ChkUnlockDrag.IsChecked == true);
        RefreshOsdPreview();
        ScheduleSaveActiveProfile();
    }

    private void SelectPerfModeCombo(OsdPerformanceMode mode)
    {
        string target = mode.ToString();
        foreach (ComboBoxItem item in ComboPerfMode.Items)
        {
            if (item.Tag is string tag && tag.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                ComboPerfMode.SelectedItem = item;
                break;
            }
        }
    }

    private static void SelectComboText(System.Windows.Controls.ComboBox combo, string value)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (item.Content is string text && text.Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                break;
            }
        }
    }

    private void OnTuningSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || SliderPowerLimit == null || SliderTempLimit == null ||
            SliderCoreOffset == null || SliderMemOffset == null || SliderMaxVoltageCap == null ||
            LblPowerLimit == null || LblMaxVoltageCap == null) return;
        _tuning.PowerLimitPercent = (int)Math.Round(SliderPowerLimit.Value);
        _tuning.TempLimitCelsius = (int)Math.Round(SliderTempLimit.Value);
        _tuning.CoreClockOffsetMhz = (int)Math.Round(SliderCoreOffset.Value);
        _tuning.MemoryClockOffsetMhz = (int)Math.Round(SliderMemOffset.Value);
        _tuning.MaxVoltageCapMv = (int)Math.Round(SliderMaxVoltageCap.Value);
        UpdateTuningLabels();
    }

    private void OnUndervoltToggleChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        _tuning.UndervoltCapEnabled = ChkUndervoltCapEnabled.IsChecked == true;
        SaveActiveProfile();
    }

    private void UpdateTuningLabels()
    {
        LblPowerLimit.Text = $"{_tuning.PowerLimitPercent}%";
        LblTempLimit.Text = $"{_tuning.TempLimitCelsius} °C";
        LblCoreOffset.Text = $"{_tuning.CoreClockOffsetMhz:+#;-#;0} MHz";
        LblMemOffset.Text = $"{_tuning.MemoryClockOffsetMhz:+#;-#;0} MHz";
        LblMaxVoltageCap.Text = $"{_tuning.MaxVoltageCapMv} mV";
    }

    private void OnApplyTuningClick(object sender, RoutedEventArgs e)
    {
        var messages = new List<string>();
        bool anyFailed = false;

        if (_tuningProvider.Capabilities.SupportsPowerLimit)
        {
            var r = _tuningProvider.ApplyPowerLimit(_tuning.PowerLimitPercent);
            if (!r.Success) anyFailed = true;
            messages.Add(r.Message);
        }

        if (_tuningProvider.Capabilities.SupportsTempLimit)
        {
            var r = _tuningProvider.ApplyTempLimit(_tuning.TempLimitCelsius);
            if (!r.Success) anyFailed = true;
            messages.Add(r.Message);
        }

        if (_tuningProvider.Capabilities.SupportsClockOffsets)
        {
            var r = _tuningProvider.ApplyClockOffsets(_tuning.CoreClockOffsetMhz, _tuning.MemoryClockOffsetMhz);
            if (!r.Success) anyFailed = true;
            messages.Add(r.Message);
        }

        if (_tuningProvider.Capabilities.SupportsUndervoltCap)
        {
            var r = _tuning.UndervoltCapEnabled
                ? _tuningProvider.ApplyUndervoltCapMv(_tuning.MaxVoltageCapMv)
                : _tuningProvider.ClearUndervoltCap();
            if (!r.Success) anyFailed = true;
            messages.Add(r.Message);
        }

        TuningResultText.Foreground = (System.Windows.Media.Brush)FindResource(anyFailed ? "DangerBrush" : "GoodBrush");
        TuningResultText.Text = messages.Count > 0 ? string.Join(" | ", messages) : "No writable GPU tuning controls available.";
        SaveActiveProfile();
    }

    private void OnResetDefaultsClick(object sender, RoutedEventArgs e)
    {
        _tuning.FanCurveEnabled = false;
        _fanCurve.UpdateConfig(_tuning);
        var r = _tuningProvider.ResetToDefaults();
        _tuning.PowerLimitPercent = 100;
        _tuning.TempLimitCelsius = 83;
        _tuning.CoreClockOffsetMhz = 0;
        _tuning.MemoryClockOffsetMhz = 0;
        _tuning.UndervoltCapEnabled = false;
        _tuning.MaxVoltageCapMv = 900;

        using (SuppressEvents())
        {
            SliderPowerLimit.Value = Math.Clamp(100, SliderPowerLimit.Minimum, SliderPowerLimit.Maximum);
            SliderTempLimit.Value = Math.Clamp(83, SliderTempLimit.Minimum, SliderTempLimit.Maximum);
            SliderCoreOffset.Value = Math.Clamp(0, SliderCoreOffset.Minimum, SliderCoreOffset.Maximum);
            SliderMemOffset.Value = Math.Clamp(0, SliderMemOffset.Minimum, SliderMemOffset.Maximum);
            ChkUndervoltCapEnabled.IsChecked = false;
            SliderMaxVoltageCap.Value = Math.Clamp(900, SliderMaxVoltageCap.Minimum, SliderMaxVoltageCap.Maximum);
            ChkFanCurveEnabled.IsChecked = false;
            UpdateTuningLabels();
        }

        RedrawFanCurve();
        TuningResultText.Foreground = (System.Windows.Media.Brush)FindResource(r.Success ? "GoodBrush" : "WarnBrush");
        TuningResultText.Text = r.Message;
        SaveActiveProfile();
    }

    private void OnFanCurveToggleChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        _tuning.FanCurveEnabled = ChkFanCurveEnabled.IsChecked == true;
        _fanCurve.UpdateConfig(_tuning);
        FanStatusBadge.Text = _fanCurve.LastStatus;
        SaveActiveProfile();
    }

    private void OnHysteresisChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || _profiles == null || _fanCurve == null || SliderHysteresis == null || LblHysteresis == null) return;
        _tuning.FanHysteresisCelsius = (int)Math.Round(SliderHysteresis.Value);
        LblHysteresis.Text = $"{_tuning.FanHysteresisCelsius}°C";
        _fanCurve.UpdateConfig(_tuning);
        ScheduleSaveActiveProfile();
    }

    private void OnResetFanCurveClick(object sender, RoutedEventArgs e)
    {
        _tuning.FanCurvePoints = GpuTuningConfig.CreateDefaultFanCurve();
        _fanCurve.UpdateConfig(_tuning);
        RedrawFanCurve();
        SaveActiveProfile();
    }

    private void OnFanCurveCanvasSizeChanged(object sender, SizeChangedEventArgs e) => RedrawFanCurve();

    private void RedrawFanCurve()
    {
        double cw = FanCurveCanvas.ActualWidth;
        double ch = FanCurveCanvas.ActualHeight;
        if (cw < 80 || ch < 80) return;

        _lastFanRedrawTempRounded = (int)Math.Round(_lastGpuTempC);
        _lastFanRedrawW = cw;
        _lastFanRedrawH = ch;

        FanCurveCanvas.Children.Clear();

        double plotW = cw - FanPlotMarginLeft - FanPlotMarginRight;
        double plotH = ch - FanPlotMarginTop - FanPlotMarginBottom;

        // Gridlines (0,25,50,75,100%)
        for (int p = 0; p <= 100; p += 25)
        {
            double y = FanPlotMarginTop + plotH * (1.0 - p / 100.0);
            FanCurveCanvas.Children.Add(new Line
            {
                X1 = FanPlotMarginLeft,
                X2 = FanPlotMarginLeft + plotW,
                Y1 = y,
                Y2 = y,
                Stroke = FanGridBrush,
                StrokeThickness = 1
            });

            var lbl = new TextBlock
            {
                Text = $"{p}%",
                FontSize = 10,
                Foreground = FanLabelBrush
            };
            Canvas.SetLeft(lbl, 4);
            Canvas.SetTop(lbl, y - 7);
            FanCurveCanvas.Children.Add(lbl);
        }

        // Gridlines (20..100°C)
        for (int t = 20; t <= 100; t += 20)
        {
            double x = FanPlotMarginLeft + plotW * ((t - TempMin) / (TempMax - TempMin));
            FanCurveCanvas.Children.Add(new Line
            {
                X1 = x,
                X2 = x,
                Y1 = FanPlotMarginTop,
                Y2 = FanPlotMarginTop + plotH,
                Stroke = FanGridBrush,
                StrokeThickness = 1
            });

            var lbl = new TextBlock
            {
                Text = $"{t}°",
                FontSize = 10,
                Foreground = FanLabelBrush
            };
            Canvas.SetLeft(lbl, x - 9);
            Canvas.SetTop(lbl, FanPlotMarginTop + plotH + 5);
            FanCurveCanvas.Children.Add(lbl);
        }

        // Current live GPU temperature marker
        if (_lastGpuTempC >= TempMin && _lastGpuTempC <= TempMax)
        {
            double tx = FanPlotMarginLeft + plotW * ((_lastGpuTempC - TempMin) / (TempMax - TempMin));
            FanCurveCanvas.Children.Add(new Line
            {
                X1 = tx,
                X2 = tx,
                Y1 = FanPlotMarginTop,
                Y2 = FanPlotMarginTop + plotH,
                Stroke = FanTempLineBrush,
                StrokeDashArray = FanTempDash,
                StrokeThickness = 1.5
            });
        }

        var sorted = _tuning.FanCurvePoints.OrderBy(pt => pt.TempCelsius).ToList();
        var linePts = new PointCollection();
        foreach (var pt in sorted)
        {
            double x = TempToX(pt.TempCelsius, plotW);
            double y = FanToY(pt.FanPercent, plotH);
            linePts.Add(new WpfPoint(x, y));
        }

        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        FanCurveCanvas.Children.Add(new Polyline
        {
            Points = linePts,
            Stroke = accent,
            StrokeThickness = 2.2
        });

        for (int i = 0; i < _tuning.FanCurvePoints.Count; i++)
        {
            var pt = _tuning.FanCurvePoints[i];
            double x = TempToX(pt.TempCelsius, plotW);
            double y = FanToY(pt.FanPercent, plotH);

            var dot = new Ellipse
            {
                Width = 12,
                Height = 12,
                Fill = accent,
                Stroke = System.Windows.Media.Brushes.White,
                StrokeThickness = 1.5,
                Cursor = System.Windows.Input.Cursors.Hand,
                ToolTip = $"{pt.TempCelsius:F0}°C → {pt.FanPercent}%"
            };
            Canvas.SetLeft(dot, x - 6);
            Canvas.SetTop(dot, y - 6);
            FanCurveCanvas.Children.Add(dot);
        }
    }

    private double TempToX(double temp, double plotW) =>
        FanPlotMarginLeft + plotW * Math.Clamp((temp - TempMin) / (TempMax - TempMin), 0, 1);

    private double FanToY(double fan, double plotH) =>
        FanPlotMarginTop + plotH * (1.0 - Math.Clamp(fan / 100.0, 0, 1));

    private void OnFanCurveMouseDown(object sender, MouseButtonEventArgs e)
    {
        double plotW = FanCurveCanvas.ActualWidth - FanPlotMarginLeft - FanPlotMarginRight;
        double plotH = FanCurveCanvas.ActualHeight - FanPlotMarginTop - FanPlotMarginBottom;
        if (plotW <= 1 || plotH <= 1) return;
        var pos = e.GetPosition(FanCurveCanvas);

        for (int i = 0; i < _tuning.FanCurvePoints.Count; i++)
        {
            var pt = _tuning.FanCurvePoints[i];
            double dx = pos.X - TempToX(pt.TempCelsius, plotW);
            double dy = pos.Y - FanToY(pt.FanPercent, plotH);
            if (Math.Sqrt(dx * dx + dy * dy) <= 12)
            {
                _dragPointIndex = i;
                FanCurveCanvas.CaptureMouse();
                break;
            }
        }
    }

    private void OnFanCurveMouseMove(object sender, WpfMouseEventArgs e)
    {
        if (_dragPointIndex < 0 || _dragPointIndex >= _tuning.FanCurvePoints.Count) return;

        double plotW = FanCurveCanvas.ActualWidth - FanPlotMarginLeft - FanPlotMarginRight;
        double plotH = FanCurveCanvas.ActualHeight - FanPlotMarginTop - FanPlotMarginBottom;
        if (plotW <= 1 || plotH <= 1) return;
        var pos = e.GetPosition(FanCurveCanvas);

        double temp = TempMin + Math.Clamp((pos.X - FanPlotMarginLeft) / plotW, 0, 1) * (TempMax - TempMin);
        int fan = (int)Math.Round((1.0 - Math.Clamp((pos.Y - FanPlotMarginTop) / plotH, 0, 1)) * 100.0);

        _tuning.FanCurvePoints[_dragPointIndex].TempCelsius = Math.Round(temp);
        _tuning.FanCurvePoints[_dragPointIndex].FanPercent = Math.Clamp(fan, 0, 100);
        RedrawFanCurve();
    }

    private void OnFanCurveMouseUp(object sender, WpfMouseEventArgs e)
    {
        FinishFanCurveDrag();
    }

    private void OnFanCurveLostMouseCapture(object sender, WpfMouseEventArgs e)
    {
        FinishFanCurveDrag();
    }

    private void FinishFanCurveDrag()
    {
        if (_dragPointIndex >= 0)
        {
            _dragPointIndex = -1;
            if (FanCurveCanvas.IsMouseCaptured)
            {
                FanCurveCanvas.ReleaseMouseCapture();
            }
            _tuning.FanCurvePoints = _tuning.FanCurvePoints.OrderBy(p => p.TempCelsius).ToList();
            _fanCurve.UpdateConfig(_tuning);
            SaveActiveProfile();
            RedrawFanCurve();
        }
    }

    private void RefreshProfilesList()
    {
        ProfilesListBox.ItemsSource = null;
        ProfilesListBox.ItemsSource = _profiles.Settings.Profiles;
        ProfilesListBox.SelectedItem = _profiles.ActiveProfile;
    }

    private void OnProfileSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProfilesListBox.SelectedItem is AppProfile p)
        {
            using (SuppressEvents())
            {
                TxtProfileName.Text = p.Name;
                TxtAutoProcess.Text = p.AutoAttachProcessName;
                ChkProfileApplyDisplay.IsChecked = p.System.ApplyDisplayProfileOnSwitch;
                ChkProfileApplyCpuCap.IsChecked = p.System.ApplyCpuCapOnSwitch;
                SliderProfileCpuCap.Value = Math.Clamp(p.System.TargetCpuCapPercent <= 0 ? 100 : p.System.TargetCpuCapPercent, 30, 100);
                LblProfileCpuCap.Text = $"{(int)Math.Round(SliderProfileCpuCap.Value)}%";
                RefreshProfileDisplayCombo(p.System.TargetDisplayProfileName);
            }
        }
    }

    private void RefreshProfileDisplayCombo(string? selectedName)
    {
        ComboProfileDisplay.Items.Clear();
        int selIdx = 0;
        var list = _profiles.Settings.DisplayProfiles;
        for (int i = 0; i < list.Count; i++)
        {
            ComboProfileDisplay.Items.Add(new ComboBoxItem { Content = list[i].Name, Tag = list[i].Name });
            if (!string.IsNullOrEmpty(selectedName) && list[i].Name.Equals(selectedName, StringComparison.OrdinalIgnoreCase))
            {
                selIdx = i;
            }
        }
        if (ComboProfileDisplay.Items.Count > 0) ComboProfileDisplay.SelectedIndex = selIdx;
    }

    private AppProfile? GetMatchingSelectedProfileForRuleEdit()
    {
        var selected = ProfilesListBox.SelectedItem as AppProfile ?? _profiles.ActiveProfile;
        string typedName = TxtProfileName.Text.Trim();
        // If user typed a brand-new profile name, don't mutate the previously selected profile;
        // OnSaveNamedProfileClick will capture the controls for the new profile.
        if (!string.IsNullOrEmpty(typedName) && !typedName.Equals(selected.Name, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return selected;
    }

    private void OnProfileAutoRuleChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        var targetProfile = GetMatchingSelectedProfileForRuleEdit();
        if (targetProfile == null) return;

        targetProfile.System.ApplyDisplayProfileOnSwitch = ChkProfileApplyDisplay.IsChecked == true;
        targetProfile.System.TargetDisplayProfileName = (ComboProfileDisplay.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        targetProfile.System.ApplyCpuCapOnSwitch = ChkProfileApplyCpuCap.IsChecked == true;
        targetProfile.System.TargetCpuCapPercent = (int)Math.Round(SliderProfileCpuCap.Value);

        if (ReferenceEquals(targetProfile, _profiles.ActiveProfile))
        {
            _systemCfg = targetProfile.System.Clone();
        }
        _profiles.Save();
    }

    private void OnProfileCpuSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblProfileCpuCap == null) return;
        int pct = (int)Math.Round(SliderProfileCpuCap.Value);
        LblProfileCpuCap.Text = $"{pct}%";
        var targetProfile = GetMatchingSelectedProfileForRuleEdit();
        if (targetProfile == null) return;

        targetProfile.System.TargetCpuCapPercent = pct;
        if (ReferenceEquals(targetProfile, _profiles.ActiveProfile))
        {
            _systemCfg.TargetCpuCapPercent = pct;
        }
        ScheduleSaveSettings();
    }

    private void OnStartWithWindowsChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        bool want = ChkStartWithWindows.IsChecked == true;
        ChkStartWithWindows.IsEnabled = false;
        LblStartupTaskStatus.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        LblStartupTaskStatus.Text = want ? "Registering Windows startup task..." : "Removing Windows startup task...";

        string exePath = Environment.ProcessPath ?? string.Empty;
        Task.Run(() => want ? StartupTaskService.Enable(exePath) : StartupTaskService.Disable()).ContinueWith(t =>
        {
            if (_allowClose) return;
            ChkStartWithWindows.IsEnabled = true;
            if (t.IsFaulted)
            {
                using (SuppressEvents()) ChkStartWithWindows.IsChecked = !want;
                LblStartupTaskStatus.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
                LblStartupTaskStatus.Text = "Failed to update startup task.";
                return;
            }
            var res = t.Result;
            if (!res.Ok)
            {
                using (SuppressEvents()) ChkStartWithWindows.IsChecked = !want;
            }
            LblStartupTaskStatus.Foreground = (System.Windows.Media.Brush)FindResource(res.Ok ? "GoodBrush" : "WarnBrush");
            LblStartupTaskStatus.Text = res.Message;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnActivateProfileClick(object sender, RoutedEventArgs e)
    {
        if (ProfilesListBox.SelectedItem is AppProfile p)
        {
            // ActiveProfileChanged handler invokes LoadActiveProfileIntoUi() cleanly
            _ = _profiles.Activate(p.Name);
        }
    }

    private void OnDeleteProfileClick(object sender, RoutedEventArgs e)
    {
        if (ProfilesListBox.SelectedItem is AppProfile p)
        {
            if (!_profiles.Delete(p.Name))
            {
                SetFooterNotice("At least one profile must remain.");
                return;
            }
            RefreshProfilesList();
        }
    }

    private void OnSaveProfileChangesClick(object sender, RoutedEventArgs e) => SaveActiveProfile();

    private void OnSaveNamedProfileClick(object sender, RoutedEventArgs e)
    {
        var sysClone = _systemCfg.Clone();
        sysClone.ApplyDisplayProfileOnSwitch = ChkProfileApplyDisplay.IsChecked == true;
        sysClone.TargetDisplayProfileName = (ComboProfileDisplay.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
        sysClone.ApplyCpuCapOnSwitch = ChkProfileApplyCpuCap.IsChecked == true;
        sysClone.TargetCpuCapPercent = (int)Math.Round(SliderProfileCpuCap.Value);

        var profile = new AppProfile
        {
            Name = TxtProfileName.Text.Trim(),
            AutoAttachProcessName = TxtAutoProcess.Text.Trim(),
            Osd = _osd.Clone(),
            Tuning = _tuning.Clone(),
            System = sysClone
        };
        _profiles.CreateOrUpdate(profile);
        RefreshProfilesList();
    }

    private void RefreshDisplaysUi(bool forceRefresh = false)
    {
        try
        {
            _detectedDisplays.Clear();
            _detectedDisplays.AddRange(ScreenBrightnessService.DetectAllDisplays(forceRefresh));

            using (SuppressEvents())
            {
                ComboTargetDisplay.Items.Clear();
                ComboTargetDisplay.Items.Add(new ComboBoxItem
                {
                    Content = $"All Screens ({_detectedDisplays.Count})",
                    Tag = ScreenBrightnessService.AllDisplaysId
                });

                foreach (var d in _detectedDisplays)
                {
                    ComboTargetDisplay.Items.Add(new ComboBoxItem
                    {
                        Content = d.FriendlyName,
                        Tag = d.DeviceName
                    });
                }
                ComboTargetDisplay.SelectedIndex = 0;

                RefreshDisplayProfilesCombo();
                ChkAutoRestoreScreens.IsChecked = _profiles.Settings.AutoRestoreScreenSettingsOnStartup;

                if (_detectedDisplays.Count == 0)
                {
                    DisplaysDetectedText.Text = "No display detected.";
                    SliderBrightness.IsEnabled = false;
                }
                else
                {
                    SliderBrightness.IsEnabled = true;
                    DisplaysDetectedText.Text = $"Auto-detected {_detectedDisplays.Count} screen(s) ready for per-screen control.";
                    if (!LoadSavedScreenIntoUi(ScreenBrightnessService.AllDisplaysId))
                    {
                        int currentB = _detectedDisplays[0].CurrentBrightnessPercent;
                        int currentC = _detectedDisplays[0].CurrentContrastPercent;
                        SliderBrightness.Value = currentB;
                        LblBrightness.Text = $"{currentB}%";
                        SliderContrast.Value = currentC;
                        LblContrast.Text = $"{currentC}%";
                        SelectComboTag(ComboPanelType, DisplayPanelType.Ips.ToString());
                        BtnIpsOledLike.IsEnabled = true;
                    }
                }
            }
            SeedDisplayBaseline(ScreenBrightnessService.AllDisplaysId);
            UpdateUndoButtonState();
        }
        catch (Exception ex)
        {
            DisplaysDetectedText.Text = $"Display detection limited: {ex.Message}";
        }
    }

    private void RefreshDisplayProfilesCombo()
    {
        if (_profiles.Settings.DisplayProfiles == null || _profiles.Settings.DisplayProfiles.Count == 0)
        {
            _profiles.Settings.DisplayProfiles = DisplayProfile.CreateDefaultProfiles();
        }

        ComboDisplayProfiles.Items.Clear();
        foreach (var p in _profiles.Settings.DisplayProfiles)
        {
            ComboDisplayProfiles.Items.Add(new ComboBoxItem { Content = p.Name, Tag = p });
        }
        if (ComboDisplayProfiles.Items.Count > 0)
        {
            ComboDisplayProfiles.SelectedIndex = 0;
        }
    }

    private string GetSelectedDisplayId() =>
        (ComboTargetDisplay.SelectedItem as ComboBoxItem)?.Tag as string ?? ScreenBrightnessService.AllDisplaysId;

    private DisplayPanelType GetSelectedPanelType()
    {
        if (ComboPanelType?.SelectedItem is ComboBoxItem ci && ci.Tag is string tag && Enum.TryParse<DisplayPanelType>(tag, out var pt))
        {
            return pt;
        }
        return DisplayPanelType.Ips;
    }

    private DisplayProfile CaptureCurrentScreenProfile(string name, string targetId)
    {
        var panelType = GetSelectedPanelType();
        return new DisplayProfile
        {
            Name = name,
            TargetDisplayId = targetId,
            PanelType = panelType,
            BrightnessPercent = (int)Math.Round(SliderBrightness.Value),
            ContrastPercent = (int)Math.Round(SliderContrast.Value),
            WarmthPercent = (int)Math.Round(SliderWarmth.Value),
            Gamma = Math.Round(SliderGamma.Value, 2),
            RedGainPercent = (int)Math.Round(SliderRedGain.Value),
            GreenGainPercent = (int)Math.Round(SliderGreenGain.Value),
            BlueGainPercent = (int)Math.Round(SliderBlueGain.Value),
            BlackFloorPercent = (int)Math.Round(SliderBlackFloor.Value),
            ColorEnhancePercent = (int)Math.Round(SliderColorEnhance.Value),
            IpsOledEmulationEnabled = _ipsOledEmulationActive && panelType == DisplayPanelType.Ips
        };
    }

    private bool LoadSavedScreenIntoUi(string targetId)
    {
        if (_profiles.Settings.SavedScreenSettings.TryGetValue(targetId, out var dp) && dp != null)
        {
            ApplyDisplayProfileToControls(dp);
            return true;
        }
        return false;
    }

    private void ApplyDisplayProfileToControls(DisplayProfile dp)
    {
        int r = dp.RedGainPercent <= 0 ? 100 : Math.Clamp(dp.RedGainPercent, ScreenBrightnessService.SafeMinColorGain, ScreenBrightnessService.SafeMaxColorGain);
        int gr = dp.GreenGainPercent <= 0 ? 100 : Math.Clamp(dp.GreenGainPercent, ScreenBrightnessService.SafeMinColorGain, ScreenBrightnessService.SafeMaxColorGain);
        int bl = dp.BlueGainPercent <= 0 ? 100 : Math.Clamp(dp.BlueGainPercent, ScreenBrightnessService.SafeMinColorGain, ScreenBrightnessService.SafeMaxColorGain);
        int c = dp.ContrastPercent <= 0 ? 100 : Math.Clamp(dp.ContrastPercent, ScreenBrightnessService.SafeMinContrast, ScreenBrightnessService.SafeMaxContrast);
        double g = dp.Gamma <= 0 ? 1.00 : Math.Clamp(dp.Gamma, ScreenBrightnessService.SafeMinGamma, ScreenBrightnessService.SafeMaxGamma);
        int bf = Math.Clamp(dp.BlackFloorPercent, 0, ScreenBrightnessService.SafeMaxBlackFloor);
        int enh = Math.Clamp(dp.ColorEnhancePercent, 0, ScreenBrightnessService.SafeMaxColorEnhance);
        bool isIps = dp.PanelType == DisplayPanelType.Ips;

        using (SuppressEvents())
        {
            SelectComboTag(ComboPanelType, dp.PanelType.ToString());
            BtnIpsOledLike.IsEnabled = isIps;
            _ipsOledEmulationActive = isIps && dp.IpsOledEmulationEnabled;
            SliderBrightness.Value = dp.BrightnessPercent;
            SliderContrast.Value = c;
            SliderWarmth.Value = dp.WarmthPercent;
            SliderGamma.Value = g;
            SliderRedGain.Value = r;
            SliderGreenGain.Value = gr;
            SliderBlueGain.Value = bl;
            SliderBlackFloor.Value = bf;
            SliderColorEnhance.Value = enh;
            LblBrightness.Text = $"{dp.BrightnessPercent}%";
            LblContrast.Text = $"{c}%";
            LblWarmth.Text = $"{dp.WarmthPercent}%";
            LblGamma.Text = $"{g:F2}";
            LblRedGain.Text = $"{r}%";
            LblGreenGain.Text = $"{gr}%";
            LblBlueGain.Text = $"{bl}%";
            LblBlackFloor.Text = $"{bf}%";
            LblColorEnhance.Text = $"{enh}%";
        }
    }

    private void SeedDisplayBaseline(string targetId)
    {
        if (!_lastAppliedDisplayState.ContainsKey(targetId))
        {
            _lastAppliedDisplayState[targetId] = CaptureCurrentScreenProfile("Baseline", targetId);
        }
    }

    private void RecordUndoSnapshot(string targetId, bool isSliderDrag = false)
    {
        if (isSliderDrag && (DateTime.UtcNow - _lastSliderUndoPushUtc).TotalMilliseconds < 700)
        {
            return;
        }

        if (_lastAppliedDisplayState.TryGetValue(targetId, out var prev))
        {
            _displayUndo.Push(targetId, prev);
            _lastSliderUndoPushUtc = DateTime.UtcNow;
            UpdateUndoButtonState();
        }
    }

    private void UpdateUndoButtonState()
    {
        if (BtnUndoDisplay == null) return;
        string targetId = GetSelectedDisplayId();
        int count = _displayUndo.GetUndoCount(targetId);
        BtnUndoDisplay.IsEnabled = count > 0;
        BtnUndoDisplay.Content = count > 0 ? $"Undo ({count})" : "Undo";
    }

    internal void CancelPendingDisplayApply()
    {
        _displayApplyDebounce?.Stop();
        _pendingDisplayApply = null;
        Interlocked.Increment(ref _displayApplySeq);
    }

    private void QueueSerializedDisplayApply(string targetId, DisplayProfile profile, Func<(int bCount, int cCount), string> formatStatus, bool isReset = false)
    {
        int seq = Interlocked.Increment(ref _displayApplySeq);
        var profileCopy = profile.Clone();

        _ = Task.Run(() =>
        {
            _displayApplyGate.Wait();
            try
            {
                if (seq != Volatile.Read(ref _displayApplySeq))
                {
                    return ((int bCount, int cCount)?)(null);
                }

                if (isReset)
                {
                    return ScreenBrightnessService.ResetDisplay(targetId);
                }
                return ScreenBrightnessService.ApplyDisplayProfile(targetId, profileCopy);
            }
            finally
            {
                _displayApplyGate.Release();
            }
        }).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose || !t.Result.HasValue || seq != Volatile.Read(ref _displayApplySeq)) return;
            BrightnessStatusText.Text = formatStatus(t.Result.Value);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnUndoDisplayClick(object sender, RoutedEventArgs e)
    {
        CancelPendingDisplayApply();
        string targetId = GetSelectedDisplayId();
        var prev = _displayUndo.Pop(targetId);
        if (prev == null)
        {
            UpdateUndoButtonState();
            return;
        }

        ApplyDisplayProfileToControls(prev);
        _lastAppliedDisplayState[targetId] = prev.Clone();
        UpdateUndoButtonState();
        QueueSerializedDisplayApply(targetId, prev,
            res => $"Undid last change on {targetId} (Brightness: {res.bCount}, Color LUT: {res.cCount} screen(s)).");
    }

    private void OnTargetDisplayChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        CancelPendingDisplayApply();
        string targetId = GetSelectedDisplayId();
        if (LoadSavedScreenIntoUi(targetId))
        {
            _lastAppliedDisplayState[targetId] = CaptureCurrentScreenProfile("Saved", targetId);
            UpdateUndoButtonState();
            BrightnessStatusText.Text = $"Loaded saved settings for {targetId}.";
            return;
        }

        var disp = _detectedDisplays.FirstOrDefault(d => d.DeviceName.Equals(targetId, StringComparison.OrdinalIgnoreCase))
            ?? _detectedDisplays.FirstOrDefault();
        var defaultForScreen = new DisplayProfile
        {
            Name = "Default",
            TargetDisplayId = targetId,
            PanelType = DisplayPanelType.Ips,
            BrightnessPercent = disp?.CurrentBrightnessPercent ?? 80,
            ContrastPercent = disp?.CurrentContrastPercent ?? 100,
            WarmthPercent = 0,
            Gamma = 1.00,
            RedGainPercent = 100,
            GreenGainPercent = 100,
            BlueGainPercent = 100,
            BlackFloorPercent = 0,
            ColorEnhancePercent = 0,
            IpsOledEmulationEnabled = false
        };
        ApplyDisplayProfileToControls(defaultForScreen);
        BrightnessStatusText.Text = disp != null
            ? $"Targeting: {disp.FriendlyName}"
            : $"Targeting: All Screens ({_detectedDisplays.Count})";
        SeedDisplayBaseline(targetId);
        UpdateUndoButtonState();
    }

    private void OnPanelTypeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed || BtnIpsOledLike == null) return;
        var pt = GetSelectedPanelType();
        bool isIps = pt == DisplayPanelType.Ips;
        BtnIpsOledLike.IsEnabled = isIps;
        if (!isIps && _ipsOledEmulationActive)
        {
            _ipsOledEmulationActive = false;
        }
        BrightnessStatusText.Text = isIps
            ? "Panel set to IPS — 'IPS → OLED-Like' mode unlocked."
            : $"Panel set to {pt} — 'IPS → OLED-Like' disabled (IPS panels only).";
    }

    private void OnConfigureOledClick(object sender, RoutedEventArgs e)
    {
        CancelPendingDisplayApply();
        var oled = new DisplayProfile
        {
            Name = "OLED — True Black & Rich",
            TargetDisplayId = GetSelectedDisplayId(),
            PanelType = DisplayPanelType.Oled,
            BrightnessPercent = 70,
            ContrastPercent = 108,
            WarmthPercent = 0,
            Gamma = 0.96,
            RedGainPercent = 102,
            GreenGainPercent = 100,
            BlueGainPercent = 102,
            BlackFloorPercent = 12,
            ColorEnhancePercent = 55,
            IpsOledEmulationEnabled = false
        };
        RecordUndoSnapshot(oled.TargetDisplayId);
        ApplyDisplayProfileToControls(oled);
        _lastAppliedDisplayState[oled.TargetDisplayId] = oled.Clone();
        QueueSerializedDisplayApply(oled.TargetDisplayId, oled,
            res => $"Configured {oled.TargetDisplayId} as OLED (True Black 12%, Color Enhance 55%) — {res.bCount} bright / {res.cCount} color LUT updated.");
    }

    private void OnEnhanceColorClick(object sender, RoutedEventArgs e)
    {
        CancelPendingDisplayApply();
        int bf = Math.Max((int)Math.Round(SliderBlackFloor.Value), 4);
        int enh = Math.Max((int)Math.Round(SliderColorEnhance.Value), 70);
        var current = CaptureCurrentScreenProfile("Enhanced Color", GetSelectedDisplayId());
        current.ContrastPercent = Math.Max(current.ContrastPercent, 112);
        current.RedGainPercent = Math.Max(current.RedGainPercent, 104);
        current.GreenGainPercent = Math.Max(current.GreenGainPercent, 102);
        current.BlueGainPercent = Math.Max(current.BlueGainPercent, 104);
        current.BlackFloorPercent = bf;
        current.ColorEnhancePercent = enh;
        RecordUndoSnapshot(current.TargetDisplayId);
        ApplyDisplayProfileToControls(current);
        _lastAppliedDisplayState[current.TargetDisplayId] = current.Clone();
        QueueSerializedDisplayApply(current.TargetDisplayId, current,
            res => $"Enhanced Color applied to {current.TargetDisplayId} (S-Curve {enh}%, Contrast {current.ContrastPercent}%, {res.cCount} screen(s)).");
    }

    private void OnIpsOledLikeClick(object sender, RoutedEventArgs e)
    {
        CancelPendingDisplayApply();
        if (GetSelectedPanelType() != DisplayPanelType.Ips)
        {
            BrightnessStatusText.Text = "IPS → OLED-Like mode is only available when Panel Type is set to IPS.";
            return;
        }
        var profile = new DisplayProfile
        {
            Name = "IPS → OLED-Like (IPS Only)",
            TargetDisplayId = GetSelectedDisplayId(),
            PanelType = DisplayPanelType.Ips,
            BrightnessPercent = 85,
            ContrastPercent = 114,
            WarmthPercent = 0,
            Gamma = 0.94,
            RedGainPercent = 103,
            GreenGainPercent = 100,
            BlueGainPercent = 104,
            BlackFloorPercent = 14,
            ColorEnhancePercent = 75,
            IpsOledEmulationEnabled = true
        };
        RecordUndoSnapshot(profile.TargetDisplayId);
        ApplyDisplayProfileToControls(profile);
        _lastAppliedDisplayState[profile.TargetDisplayId] = profile.Clone();
        QueueSerializedDisplayApply(profile.TargetDisplayId, profile,
            res => $"IPS → OLED-Like active on {profile.TargetDisplayId} (Black Floor 14%, S-Curve 75%, {res.bCount} bright / {res.cCount} color LUT).");
    }

    private void OnSaveCurrentScreenSettingsClick(object sender, RoutedEventArgs e)
    {
        string targetId = GetSelectedDisplayId();
        var current = CaptureCurrentScreenProfile($"Saved — {targetId}", targetId);
        _profiles.Settings.SavedScreenSettings[targetId] = current;
        _profiles.Save();
        BrightnessStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
        BrightnessStatusText.Text = $"Saved current settings for {targetId} ({current.PanelType}, Bright {current.BrightnessPercent}%, Contrast {current.ContrastPercent}%, Black {current.BlackFloorPercent}%, Enhance {current.ColorEnhancePercent}%).";
    }

    private void OnAutoRestoreScreensChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        _profiles.Settings.AutoRestoreScreenSettingsOnStartup = ChkAutoRestoreScreens.IsChecked == true;
        _profiles.Save();
    }

    private void OnDisplaySliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblBrightness == null || LblContrast == null || LblWarmth == null || LblGamma == null
            || LblRedGain == null || LblGreenGain == null || LblBlueGain == null
            || LblBlackFloor == null || LblColorEnhance == null) return;

        var current = CaptureCurrentScreenProfile("Active", GetSelectedDisplayId());
        RecordUndoSnapshot(current.TargetDisplayId, isSliderDrag: true);
        _lastAppliedDisplayState[current.TargetDisplayId] = current.Clone();

        LblBrightness.Text = $"{current.BrightnessPercent}%";
        LblContrast.Text = $"{current.ContrastPercent}%";
        LblWarmth.Text = $"{current.WarmthPercent}%";
        LblGamma.Text = $"{current.Gamma:F2}";
        LblRedGain.Text = $"{current.RedGainPercent}%";
        LblGreenGain.Text = $"{current.GreenGainPercent}%";
        LblBlueGain.Text = $"{current.BlueGainPercent}%";
        LblBlackFloor.Text = $"{current.BlackFloorPercent}%";
        LblColorEnhance.Text = $"{current.ColorEnhancePercent}%";
        _systemCfg.TargetBrightnessPercent = current.BrightnessPercent;
        _pendingDisplayApply = current;

        if (_displayApplyDebounce == null)
        {
            _displayApplyDebounce = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(75)
            };
            _displayApplyDebounce.Tick += (_, _) =>
            {
                _displayApplyDebounce.Stop();
                var pending = _pendingDisplayApply;
                if (pending == null) return;
                _pendingDisplayApply = null;

                string targetId = pending.TargetDisplayId;
                string targetLabel = targetId == ScreenBrightnessService.AllDisplaysId ? "All Screens" : targetId;
                ScheduleSaveActiveProfile();
                QueueSerializedDisplayApply(targetId, pending,
                    res => $"Applied to {targetLabel} (Brightness: {res.bCount}, Contrast/Color LUT: {res.cCount} screen(s)).");
            };
        }

        _displayApplyDebounce.Stop();
        _displayApplyDebounce.Start();
    }

    private void OnApplyDisplayProfileClick(object sender, RoutedEventArgs e)
    {
        CancelPendingDisplayApply();
        if (ComboDisplayProfiles.SelectedItem is ComboBoxItem item && item.Tag is DisplayProfile dp)
        {
            string targetId = GetSelectedDisplayId();
            RecordUndoSnapshot(targetId);
            ApplyDisplayProfileToControls(dp);
            _lastAppliedDisplayState[targetId] = dp.Clone();
            TxtDisplayProfileName.Text = dp.Name;
            QueueSerializedDisplayApply(targetId, dp,
                res => $"Applied profile '{dp.Name}' (Brightness: {res.bCount}, Color LUT: {res.cCount} screen(s)).");
        }
    }

    private void OnSaveDisplayProfileClick(object sender, RoutedEventArgs e)
    {
        string targetId = GetSelectedDisplayId();
        string enteredName = TxtDisplayProfileName.Text.Trim();
        string profileName = !string.IsNullOrEmpty(enteredName)
            ? enteredName
            : (ComboDisplayProfiles.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Custom";

        var captured = CaptureCurrentScreenProfile(profileName, targetId);
        var existing = _profiles.Settings.DisplayProfiles.FirstOrDefault(p => p.Name.Equals(profileName, StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            existing.TargetDisplayId = captured.TargetDisplayId;
            existing.PanelType = captured.PanelType;
            existing.BrightnessPercent = captured.BrightnessPercent;
            existing.ContrastPercent = captured.ContrastPercent;
            existing.WarmthPercent = captured.WarmthPercent;
            existing.Gamma = captured.Gamma;
            existing.RedGainPercent = captured.RedGainPercent;
            existing.GreenGainPercent = captured.GreenGainPercent;
            existing.BlueGainPercent = captured.BlueGainPercent;
            existing.BlackFloorPercent = captured.BlackFloorPercent;
            existing.ColorEnhancePercent = captured.ColorEnhancePercent;
            existing.IpsOledEmulationEnabled = captured.IpsOledEmulationEnabled;
            BrightnessStatusText.Text = $"Updated display profile '{existing.Name}' for {targetId}.";
        }
        else
        {
            _profiles.Settings.DisplayProfiles.Add(captured);
            BrightnessStatusText.Text = $"Saved new display profile '{captured.Name}' for {targetId}.";
        }

        _profiles.Save();
        RefreshDisplayProfilesCombo();
        RefreshProfileDisplayCombo(_systemCfg.TargetDisplayProfileName);
        for (int i = 0; i < ComboDisplayProfiles.Items.Count; i++)
        {
            if (ComboDisplayProfiles.Items[i] is ComboBoxItem ci && string.Equals(ci.Content?.ToString(), profileName, StringComparison.OrdinalIgnoreCase))
            {
                ComboDisplayProfiles.SelectedIndex = i;
                break;
            }
        }
    }

    private void OnDeleteDisplayProfileClick(object sender, RoutedEventArgs e)
    {
        if (_profiles.Settings.DisplayProfiles.Count <= 1)
        {
            BrightnessStatusText.Text = "At least one display profile must remain.";
            return;
        }

        if (ComboDisplayProfiles.SelectedItem is ComboBoxItem item && item.Tag is DisplayProfile dp)
        {
            _profiles.Settings.DisplayProfiles.Remove(dp);
            _profiles.Save();
            RefreshDisplayProfilesCombo();
            RefreshProfileDisplayCombo(_systemCfg.TargetDisplayProfileName);
            TxtDisplayProfileName.Text = string.Empty;
            BrightnessStatusText.Text = $"Deleted display profile '{dp.Name}'.";
        }
    }

    private void OnResetDisplayClick(object sender, RoutedEventArgs e)
    {
        CancelPendingDisplayApply();
        string targetId = GetSelectedDisplayId();
        var stock = new DisplayProfile
        {
            Name = "Stock",
            TargetDisplayId = targetId,
            PanelType = GetSelectedPanelType(),
            BrightnessPercent = 80,
            ContrastPercent = 100,
            WarmthPercent = 0,
            Gamma = 1.00,
            RedGainPercent = 100,
            GreenGainPercent = 100,
            BlueGainPercent = 100,
            BlackFloorPercent = 0,
            ColorEnhancePercent = 0,
            IpsOledEmulationEnabled = false
        };
        RecordUndoSnapshot(targetId);
        ApplyDisplayProfileToControls(stock);
        _lastAppliedDisplayState[targetId] = stock.Clone();
        QueueSerializedDisplayApply(targetId, stock,
            _ => $"Reset {targetId} to stock (80% brightness, 100% contrast, 0% warmth, 1.00 gamma, RGB 100/100/100%, Black 0%, Enhance 0%).",
            isReset: true);
    }

    private void RefreshPowerPlansUi()
    {
        try
        {
            var plans = PowerPlanService.ListPowerPlans();
            ComboPowerPlans.Items.Clear();
            ComboBoxItem? activeItem = null;
            foreach (var p in plans)
            {
                var item = new ComboBoxItem { Content = p.Name, Tag = p.Guid.ToString() };
                ComboPowerPlans.Items.Add(item);
                if (p.IsActive)
                {
                    activeItem = item;
                    ActivePowerPlanText.Text = $"Active: {p.Name}";
                }
            }
            if (activeItem != null)
            {
                ComboPowerPlans.SelectedItem = activeItem;
            }
        }
        catch (Exception ex)
        {
            ActivePowerPlanText.Text = $"Power plans unavailable: {ex.Message}";
        }
    }

    private void OnRefreshDisplaysClick(object sender, RoutedEventArgs e) => RefreshDisplaysUi(forceRefresh: true);

    private void OnBrightnessPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string s && int.TryParse(s, out int pct))
        {
            SliderBrightness.Value = pct;
        }
    }

    private void OnApplyPowerPlanClick(object sender, RoutedEventArgs e)
    {
        if (ComboPowerPlans.SelectedItem is ComboBoxItem item && item.Tag is string guidStr)
        {
            bool ok = PowerPlanService.SetActivePlan(guidStr);
            if (ok)
            {
                _systemCfg.TargetPowerPlanGuid = guidStr;
                PowerPlanStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
                PowerPlanStatusText.Text = $"Switched to '{item.Content}'.";
                ActivePowerPlanText.Text = $"Active: {item.Content}";
                SaveActiveProfile();
            }
            else
            {
                PowerPlanStatusText.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
                PowerPlanStatusText.Text = "Failed to switch Windows power plan.";
            }
        }
    }

    private void OnSystemProfileOptionChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        _systemCfg.ApplyBrightnessOnSwitch = ChkApplyBrightnessOnSwitch.IsChecked == true;
        _systemCfg.ApplyPowerPlanOnSwitch = ChkApplyPowerPlanOnSwitch.IsChecked == true;
        SaveActiveProfile();
    }

    private void OnTrimBackgroundRamClick(object sender, RoutedEventArgs e)
    {
        var excluded = new HashSet<string>(_profiles.Settings.RamCare.ExcludedProcesses, StringComparer.OrdinalIgnoreCase);
        RamCareStatusText.Text = "Trimming idle background processes...";
        Task.Run(() => MemoryOptimizerService.TrimBackgroundProcesses(_lastForegroundPid, excluded)).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var r = t.Result;
            string msg = r.TrimmedProcesses > 0
                ? $"Trimmed {r.TrimmedProcesses} of {r.ScannedProcesses} idle app(s) — freed {r.FreedMb:F1} MB."
                : $"Checked {r.ScannedProcesses} idle app(s) — RAM already clean.";
            MemMaintStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            MemMaintStatusText.Text = msg;
            RamCareStatusText.Text = msg;
            RefreshTopRamUi();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnTrimSelfRamClick(object sender, RoutedEventArgs e)
    {
        MemoryOptimizerService.TrimSelfWorkingSet(aggressiveGc: true);
        double selfMb = RamCareService.GetSelfWorkingSetMb();
        string msg = $"NOX Toolkit compacted & trimmed — now {selfMb:F1} MB resident.";
        MemMaintStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
        MemMaintStatusText.Text = msg;
        RamCareStatusText.Text = msg;
        SelfRamBadgeText.Text = $"NOX: {selfMb:F1} MB";
        RefreshTopRamUi();
    }

    private void OnSwapSafePurgeClick(object sender, RoutedEventArgs e)
    {
        RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        RamCareStatusText.Text = "Running Swap-Safe Purge + Physical Page Combining...";
        Task.Run(SwapGuardService.RunSmartSwapPurge).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            var res = t.Result;
            RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Succeeded ? "GoodBrush" : "WarnBrush");
            RamCareStatusText.Text = res.Summary;
            MemMaintStatusText.Text = res.Summary;
            RefreshTopRamUi();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnDeepKernelCleanClick(object sender, RoutedEventArgs e)
    {
        RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        RamCareStatusText.Text = "Running Deep Kernel Clean (File Cache + Modified + Combine + Standby)...";
        Task.Run(SwapGuardService.RunDeepKernelClean).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            var res = t.Result;
            RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Succeeded ? "GoodBrush" : "WarnBrush");
            RamCareStatusText.Text = res.Summary;
            MemMaintStatusText.Text = res.Summary;
            RefreshTopRamUi();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnShutdownWslClick(object sender, RoutedEventArgs e)
    {
        RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        RamCareStatusText.Text = "Checking WSL2 (vmmem)...";
        Task.Run(SwapGuardService.TryShutdownIdleWsl).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            var res = t.Result;
            RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Succeeded ? "GoodBrush" : "WarnBrush");
            RamCareStatusText.Text = res.Message;
            RefreshTopRamUi();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnToggleRamSortClick(object sender, RoutedEventArgs e)
    {
        _ramSortByPagedOut = !_ramSortByPagedOut;
        BtnRamSortToggle.Content = _ramSortByPagedOut ? "Sort: Swap" : "Sort: RAM";
        RefreshTopRamUi();
    }

    private void OnRamCapSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LblRamCapMb == null) return;
        int mb = ProcessRamCapService.ClampCapMb((int)Math.Round(SliderRamCapMb.Value));
        LblRamCapMb.Text = mb >= 1024 && mb % 1024 == 0 ? $"{mb / 1024} GB" : $"{mb} MB";
    }

    private void OnCapSelectedProcessClick(object sender, RoutedEventArgs e)
    {
        int idx = TopRamListBox.SelectedIndex;
        if (idx < 0 || idx >= _topRamCache.Count)
        {
            RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
            RamCareStatusText.Text = "Select an app from the process list above first.";
            return;
        }
        var p = _topRamCache[idx];
        int capMb = ProcessRamCapService.ClampCapMb((int)Math.Round(SliderRamCapMb.Value));
        bool hardJob = ChkRamCapHardJob.IsChecked == true;
        var res = _ramCapService.ApplyCap(p.Pid, p.Name, capMb, hardJob);
        RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        RamCareStatusText.Text = res.Summary;
        RefreshTopRamUi();
    }

    private void OnReleaseRamCapsClick(object sender, RoutedEventArgs e)
    {
        var res = _ramCapService.ReleaseAllCaps();
        RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        RamCareStatusText.Text = res.Summary;
        RefreshTopRamUi();
    }

    private void RefreshPagefilePolicyUi()
    {
        if (PagefilePolicyStatusText == null) return;
        var policy = SwapGuardService.GetPagefilePolicy();
        using (SuppressEvents())
        {
            PagefilePolicyStatusText.Text = policy.IsSystemManaged
                ? $"Current: System Managed ({policy.CurrentSettingSummary})"
                : $"Current: Fixed — {policy.CurrentSettingSummary}";
            ChkClearPagefileAtShutdown.IsChecked = policy.ClearPageFileAtShutdown;
        }
    }

    private void OnClearPagefileShutdownChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        bool enable = ChkClearPagefileAtShutdown.IsChecked == true;
        var res = SwapGuardService.SetClearPageFileAtShutdown(enable);
        if (!res.Success)
        {
            using (SuppressEvents()) ChkClearPagefileAtShutdown.IsChecked = !enable;
        }
        PagefileActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        PagefileActionStatusText.Text = res.Message;
    }

    private void OnApplyFixedPagefileClick(object sender, RoutedEventArgs e)
    {
        if (ComboPagefileCap.SelectedItem is not ComboBoxItem ci || ci.Tag is not string tag) return;
        var parts = tag.Split(':');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int initMb) || !int.TryParse(parts[1], out int maxMb)) return;
        var res = SwapGuardService.ApplyFixedPagefileCap(initMb, maxMb);
        PagefileActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        PagefileActionStatusText.Text = res.Message;
        RefreshPagefilePolicyUi();
    }

    private void OnResetPagefileClick(object sender, RoutedEventArgs e)
    {
        var res = SwapGuardService.ResetPagefileToSystemManaged();
        PagefileActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        PagefileActionStatusText.Text = res.Message;
        RefreshPagefilePolicyUi();
    }

    private void OnEndSelectedProcessClick(object sender, RoutedEventArgs e)
    {
        int idx = TopRamListBox.SelectedIndex;
        if (idx < 0 || idx >= _topRamCache.Count) return;
        var p = _topRamCache[idx];
        var res = RamCareService.EndProcessSafe(p.Pid, p.Name);
        RamCareStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        RamCareStatusText.Text = res.Message;
        RefreshTopRamUi();
    }

    private void RefreshAutoRamUi()
    {
        var cfg = _profiles.Settings.RamCare;
        using (SuppressEvents())
        {
            ChkAutoRamTrim.IsChecked = cfg.AutoTrimEnabled;
            ChkAutoRamCombine.IsChecked = cfg.CombinePagesOnAutoTrim;
            ChkAutoRamWsl.IsChecked = cfg.AutoShutdownWslOnHighSwap;
            SliderAutoRamThreshold.Value = Math.Clamp(cfg.AutoTrimThresholdPercent, 50, 95);
            LblAutoRamThreshold.Text = $"{Math.Clamp(cfg.AutoTrimThresholdPercent, 50, 95)}%";
        }
    }

    private void OnAutoRamSettingChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        _profiles.Settings.RamCare.AutoTrimEnabled = ChkAutoRamTrim.IsChecked == true;
        _profiles.Settings.RamCare.CombinePagesOnAutoTrim = ChkAutoRamCombine.IsChecked == true;
        _profiles.Settings.RamCare.AutoShutdownWslOnHighSwap = ChkAutoRamWsl.IsChecked == true;
        _profiles.Save();
    }

    private void OnAutoRamThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblAutoRamThreshold == null) return;
        int pct = (int)Math.Round(SliderAutoRamThreshold.Value);
        _profiles.Settings.RamCare.AutoTrimThresholdPercent = pct;
        LblAutoRamThreshold.Text = $"{pct}%";
        ScheduleSaveSettings();
    }

    private void OnFlushDnsClick(object sender, RoutedEventArgs e)
    {
        bool ok = PcCleanerService.FlushDnsCache();
        string msg = ok ? "Windows DNS resolver cache flushed." : "DNS flush failed.";
        NetActionStatusText.Text = msg;
        FooterStatusText.Text = msg;
    }

    private void OnRefreshHealthClick(object sender, RoutedEventArgs e) => RefreshHealthUi();

    private void RefreshHealthUi()
    {
        BatteryHealthText.Text = "Battery: Reading...";
        DiskHealthText.Text = "Storage: Reading...";

        Task.Run(() =>
        {
            var bat = HardwareHealthService.ReadBatteryHealth();
            var disks = HardwareHealthService.ReadDiskHealth();
            var smart = HardwareHealthService.ReadStorageSmart();

            string batText = bat.HasBattery
                ? $"Battery: {bat.HealthPercent:F0}% health ({bat.WearPercent:F0}% wear)  |  {bat.FullChargeCapacityMwh}/{bat.DesignCapacityMwh} mWh"
                : "Battery: Desktop / Not detected";

            var lines = new List<string>();
            if (disks.Count > 0)
            {
                lines.Add(string.Join("   •   ", disks.Select(d =>
                    $"{d.DriveName} {d.FreeGb:F0}/{d.TotalGb:F0} GB free ({d.FreePercent:F0}%)" + (d.IsLowSpace ? " [LOW]" : ""))));
            }
            if (smart.Count > 0)
            {
                lines.Add("SMART: " + string.Join("   •   ", smart.Select(s =>
                {
                    string t = s.TempCelsius.HasValue ? $"{s.TempCelsius}°C" : "--°C";
                    string w = s.WearPercent.HasValue ? $"Wear {s.WearPercent}%" : "Health OK";
                    return $"{s.DriveName} ({t}, {w}{(s.PredictFailure ? " [WARN]" : "")})";
                })));
            }
            string diskText = lines.Count > 0 ? string.Join("\n", lines) : "Storage: Unavailable";
            return (batText, diskText);
        }).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var (batText, diskText) = t.Result;
            BatteryHealthText.Text = batText;
            DiskHealthText.Text = diskText;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void RefreshScheduleUi()
    {
        var sc = _profiles.Settings.DisplaySchedule;
        using (SuppressEvents())
        {
            ChkScheduleEnabled.IsChecked = sc.Enabled;
            SelectComboTag(ComboNightHour, sc.NightStartHour.ToString());
            SelectComboTag(ComboDayHour, sc.DayStartHour.ToString());
            LblScheduleStatus.Text = sc.Enabled
                ? $"Active: Night '{sc.NightProfileName}' at {sc.NightStartHour:00}:00  •  Day '{sc.DayProfileName}' at {sc.DayStartHour:00}:00"
                : "Disabled — manual screen control active.";
        }
    }

    private void OnScheduleSettingChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed || ComboNightHour == null || ComboDayHour == null) return;
        var sc = _profiles.Settings.DisplaySchedule;
        sc.Enabled = ChkScheduleEnabled.IsChecked == true;
        if (ComboNightHour.SelectedItem is ComboBoxItem ni && ni.Tag is string nt && int.TryParse(nt, out int nh))
            sc.NightStartHour = nh;
        if (ComboDayHour.SelectedItem is ComboBoxItem di && di.Tag is string dt && int.TryParse(dt, out int dh))
            sc.DayStartHour = dh;
        _profiles.Save();
        LblScheduleStatus.Text = sc.Enabled
            ? $"Active: Night '{sc.NightProfileName}' at {sc.NightStartHour:00}:00  •  Day '{sc.DayProfileName}' at {sc.DayStartHour:00}:00"
            : "Disabled — manual screen control active.";
    }

    private void RefreshThermalGuardUi()
    {
        var tg = _profiles.Settings.ThermalGuard;
        using (SuppressEvents())
        {
            ChkThermalGuardEnabled.IsChecked = tg.Enabled;
            ChkThermalAutoThrottle.IsChecked = tg.AutoThrottleCpu;
            SliderThermalThreshold.Value = Math.Clamp(tg.ThresholdCelsius, 75, 96);
            LblThermalThreshold.Text = $"{Math.Clamp(tg.ThresholdCelsius, 75, 96)} °C";
        }
    }

    private void OnThermalGuardChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        _profiles.Settings.ThermalGuard.Enabled = ChkThermalGuardEnabled.IsChecked == true;
        _profiles.Settings.ThermalGuard.AutoThrottleCpu = ChkThermalAutoThrottle.IsChecked == true;
        _profiles.Save();
    }

    private void OnThermalThresholdChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblThermalThreshold == null) return;
        int t = (int)Math.Round(SliderThermalThreshold.Value);
        _profiles.Settings.ThermalGuard.ThresholdCelsius = t;
        LblThermalThreshold.Text = $"{t} °C";
        ScheduleSaveSettings();
    }

    private void OnRefreshRamTopClick(object sender, RoutedEventArgs e) => RefreshTopRamUi();

    private void RefreshTopRamUi()
    {
        double selfMb = RamCareService.GetSelfWorkingSetMb();
        SelfRamBadgeText.Text = $"NOX: {selfMb:F1} MB";

        var swapSnap = SwapGuardService.ReadLiveSnapshot();
        if (SwapTelemetryStripText != null && swapSnap.TotalPhysicalBytes > 0)
        {
            string pfText = swapSnap.PagefileTotalBytes > 0
                ? $"{swapSnap.PagefileUsagePercent:F0}% ({swapSnap.PagefileInUseGb:F1}/{swapSnap.PagefileTotalGb:F1} GB)"
                : "Off";
            SwapTelemetryStripText.Text =
                $"RAM: {swapSnap.PhysicalUsagePercent:F0}% ({swapSnap.UsedPhysicalGb:F1}/{swapSnap.TotalPhysicalGb:F1} GB)  |  Commit: {swapSnap.CommitUsagePercent:F0}% ({swapSnap.UsedCommitGb:F1}/{swapSnap.TotalCommitGb:F1} GB)  |  Pagefile: {pfText}";
        }

        var activeCaps = _ramCapService.GetActiveCaps().ToDictionary(c => c.Pid);
        if (RamCapActiveBadgeText != null)
        {
            RamCapActiveBadgeText.Text = activeCaps.Count > 0
                ? $"Active caps: {activeCaps.Count}"
                : "Active caps: 0";
            RamCapActiveBadgeText.Foreground = (System.Windows.Media.Brush)FindResource(activeCaps.Count > 0 ? "GoodBrush" : "TextMuted");
        }

        _topRamCache.Clear();
        TopRamListBox.Items.Clear();
        foreach (var p in RamCareService.GetTopProcesses(20, _ramSortByPagedOut))
        {
            _topRamCache.Add(p);
            string capTag = activeCaps.TryGetValue(p.Pid, out var cap)
                ? $"  [{(cap.IsHardJobCap ? "HARD" : "SOFT")} {cap.CapMb}MB]"
                : string.Empty;
            TopRamListBox.Items.Add($"{p.WorkingSetMb,6:F0} MB | Swap {p.EstimatedPagedOutMb,5:F0} MB | {p.Name} ({p.Pid}){capTag}");
        }
    }

    private void OnTrimSelectedProcessClick(object sender, RoutedEventArgs e)
    {
        int idx = TopRamListBox.SelectedIndex;
        if (idx < 0 || idx >= _topRamCache.Count) return;
        var p = _topRamCache[idx];
        var (ok, freedMb) = RamCareService.TrimProcess(p.Pid);
        RamCareStatusText.Text = ok
            ? $"Trimmed {p.Name} (PID {p.Pid}) — freed {freedMb:F1} MB."
            : $"Cannot trim {p.Name} (protected or exited).";
        RefreshTopRamUi();
    }

    private void OnScanCleanClick(object sender, RoutedEventArgs e)
    {
        if (_cleanBusy) return;
        RunCleanScan(statusAfterScan: null);
    }

    private void RunCleanScan(string? statusAfterScan)
    {
        _cleanBusy = true;
        BtnRunClean.IsEnabled = false;
        if (string.IsNullOrEmpty(statusAfterScan))
        {
            CleanStatusText.Text = "Scanning safe cleanup locations...";
        }

        Task.Run(PcCleanerService.ScanTargets).ContinueWith(t =>
        {
            _cleanBusy = false;
            if (_allowClose) return;
            BtnRunClean.IsEnabled = true;
            if (t.IsFaulted) return;
            CleanTargetsPanel.Children.Clear();
            _cleanCheckboxes.Clear();
            double totalCheckedMb = 0;

            foreach (var target in t.Result)
            {
                var cb = new System.Windows.Controls.CheckBox
                {
                    Content = $"{target.Name} — {target.SizeMb:F1} MB ({target.FileCount} files)",
                    IsChecked = target.DefaultChecked,
                    ToolTip = $"{target.Description}\n{target.WarningNote}",
                    FontSize = 12
                };
                if (target.DefaultChecked) totalCheckedMb += target.SizeMb;
                _cleanCheckboxes[target.Id] = cb;
                CleanTargetsPanel.Children.Add(cb);
            }

            CleanStatusText.Text = !string.IsNullOrEmpty(statusAfterScan)
                ? statusAfterScan
                : $"Scan done — ~{totalCheckedMb:F1} MB selected (Prefetch left unchecked by default).";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnRunCleanClick(object sender, RoutedEventArgs e)
    {
        if (_cleanBusy) return;
        var selected = _cleanCheckboxes.Where(kv => kv.Value.IsChecked == true).Select(kv => kv.Key).ToList();
        if (selected.Count == 0)
        {
            CleanStatusText.Text = "Click 'Scan' and check at least one category first.";
            return;
        }
        _cleanBusy = true;
        BtnRunClean.IsEnabled = false;
        CleanStatusText.Text = "Cleaning selected items...";
        Task.Run(() => PcCleanerService.CleanTargets(selected)).ContinueWith(t =>
        {
            if (_allowClose)
            {
                _cleanBusy = false;
                return;
            }
            if (t.IsFaulted)
            {
                _cleanBusy = false;
                BtnRunClean.IsEnabled = true;
                CleanStatusText.Text = "Clean failed — check permissions and try again.";
                return;
            }
            var r = t.Result;
            string summary = $"Cleaned {r.DeletedFiles} files (~{r.FreedMb:F1} MB freed, {r.SkippedLockedFiles} in-use skipped).";
            CleanStatusText.Text = summary;
            RunCleanScan(statusAfterScan: summary);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void RefreshSafeTweaksUi()
    {
        SafeTweaksPanel.Children.Clear();
        foreach (var tweak in DebloatAndStartupService.GetSafeTweaks())
        {
            var cb = new System.Windows.Controls.CheckBox
            {
                Content = tweak.Name,
                IsChecked = tweak.IsApplied,
                ToolTip = tweak.Description,
                FontSize = 12
            };
            string id = tweak.Id;
            cb.Checked += (_, _) =>
            {
                if (IsSuppressed) return;
                var r = DebloatAndStartupService.SetSafeTweak(id, true);
                if (!r.Success)
                {
                    using (SuppressEvents()) cb.IsChecked = false;
                }
                DebloatStatusText.Foreground = (System.Windows.Media.Brush)FindResource(r.Success ? "GoodBrush" : "WarnBrush");
                DebloatStatusText.Text = r.Message;
            };
            cb.Unchecked += (_, _) =>
            {
                if (IsSuppressed) return;
                var r = DebloatAndStartupService.SetSafeTweak(id, false);
                if (!r.Success)
                {
                    using (SuppressEvents()) cb.IsChecked = true;
                }
                DebloatStatusText.Foreground = (System.Windows.Media.Brush)FindResource(r.Success ? "GoodBrush" : "WarnBrush");
                DebloatStatusText.Text = r.Message;
            };
            SafeTweaksPanel.Children.Add(cb);
        }
    }

    private void OnCreateRestorePointClick(object sender, RoutedEventArgs e)
    {
        DebloatStatusText.Text = "Creating Windows System Restore Point...";
        Task.Run(() => DebloatAndStartupService.CreateRestorePoint()).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            DebloatStatusText.Text = t.Result.Message;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnRefreshStartupClick(object sender, RoutedEventArgs e) => RefreshStartupUi();

    private void RefreshStartupUi()
    {
        _startupCache.Clear();
        StartupListBox.Items.Clear();
        foreach (var item in DebloatAndStartupService.GetStartupItems())
        {
            _startupCache.Add(item);
            StartupListBox.Items.Add($"[{(item.IsEnabled ? "ON " : "OFF")}] [{item.Scope}] {item.Name}");
        }
    }

    private void OnToggleStartupClick(object sender, RoutedEventArgs e)
    {
        int idx = StartupListBox.SelectedIndex;
        if (idx < 0 || idx >= _startupCache.Count) return;
        var item = _startupCache[idx];
        bool ok = DebloatAndStartupService.SetStartupEnabled(item.Name, item.Scope, !item.IsEnabled);
        DebloatStatusText.Text = ok
            ? $"Startup [{item.Scope}] '{item.Name}' set to {(!item.IsEnabled ? "Enabled" : "Disabled")}."
            : $"Could not modify [{item.Scope}] '{item.Name}'.";
        RefreshStartupUi();
    }

    private async void OnScanBloatwareClick(object sender, RoutedEventArgs e)
    {
        await ScanBloatwareAsync(preserveStatus: null);
    }

    private async Task ScanBloatwareAsync(string? preserveStatus)
    {
        if (_bloatBusy) return;
        _bloatBusy = true;
        try
        {
            if (string.IsNullOrEmpty(preserveStatus))
            {
                DebloatStatusText.Text = "Scanning safe removable apps...";
            }
            var pkgs = await DebloatAndStartupService.GetInstalledOptionalBloatwareAsync();
            if (_allowClose) return;
            _bloatCache.Clear();
            BloatwareListBox.Items.Clear();
            foreach (var p in pkgs)
            {
                _bloatCache.Add(p);
                BloatwareListBox.Items.Add($"{p.Name} — {p.Description}");
            }
            DebloatStatusText.Text = !string.IsNullOrEmpty(preserveStatus)
                ? preserveStatus
                : (pkgs.Count > 0 ? $"Found {pkgs.Count} optional app(s)." : "No optional bloatware apps found.");
        }
        catch (Exception ex)
        {
            DebloatStatusText.Text = $"Scan error: {ex.Message}";
        }
        finally
        {
            _bloatBusy = false;
        }
    }

    private async void OnRemoveBloatwareClick(object sender, RoutedEventArgs e)
    {
        if (_bloatBusy) return;
        int idx = BloatwareListBox.SelectedIndex;
        if (idx < 0 || idx >= _bloatCache.Count) return;

        _bloatBusy = true;
        string? resultMessage = null;
        try
        {
            var pkg = _bloatCache[idx];
            DebloatStatusText.Text = $"Removing {pkg.Name}...";
            var res = await DebloatAndStartupService.RemoveAppxPackageAsync(pkg.PackageFullName);
            resultMessage = res.Message;
            DebloatStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
            DebloatStatusText.Text = res.Message;
        }
        catch (Exception ex)
        {
            DebloatStatusText.Text = $"Remove error: {ex.Message}";
        }
        finally
        {
            _bloatBusy = false;
        }

        if (resultMessage != null && !_allowClose)
        {
            await ScanBloatwareAsync(preserveStatus: resultMessage);
        }
    }

    private void OnExportBundleClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "NOX Toolkit Bundle (*.json)|*.json",
            FileName = $"NOXToolkit_Backup_{DateTime.Now:yyyyMMdd}.json"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                _store.ExportBundle(_profiles.Settings, dlg.FileName);
                SetFooterNotice($"Exported config bundle to {System.IO.Path.GetFileName(dlg.FileName)}");
            }
            catch (Exception ex)
            {
                SetFooterNotice($"Export failed: {ex.Message}");
            }
        }
    }

    private void OnImportBundleClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "NOX Toolkit Bundle (*.json)|*.json"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                var imported = _store.ImportBundle(dlg.FileName);
                if (imported == null)
                {
                    SetFooterNotice("Import failed: invalid or empty NOX Toolkit bundle file.");
                    return;
                }

                _profiles.ReplaceSettings(imported);
                var target = _profiles.Settings;

                LoadActiveProfileIntoUi();
                RefreshModesGrid();
                RefreshProfilesList();
                RefreshDisplayProfilesCombo();
                RefreshProfileDisplayCombo(_systemCfg.TargetDisplayProfileName);
                RefreshThermalGuardUi();
                RefreshScheduleUi();
                RefreshAutoRamUi();
                RefreshCpuHogUi();
                RefreshGameBoostUi();
                _networkTraffic.ApplyConfig(target.Network);
                _perAppNetwork.ExcludeLocalhost = target.Network.ExcludeLocalhost;
                RefreshNetworkTabConfigUi();
                using (SuppressEvents())
                {
                    ChkAutoRestoreScreens.IsChecked = target.AutoRestoreScreenSettingsOnStartup;
                }
                SetFooterNotice($"Imported config bundle from {System.IO.Path.GetFileName(dlg.FileName)}");
            }
            catch (Exception ex)
            {
                SetFooterNotice($"Import failed: {ex.Message}");
            }
        }
    }

    private void OnOpenGameBoosterTabClick(object sender, RoutedEventArgs e)
    {
        MainTabs.SelectedItem = TabGameBooster;
        SyncSidebarToTabIndex(MainTabs.SelectedIndex);
        RefreshGameBoostRunningAppsUi();
    }

    private void RefreshGameBoostUi()
    {
        var cfg = _profiles.Settings.GameBoost;
        using (SuppressEvents())
        {
            ChkGameBoostEnabled.IsChecked = cfg.Enabled;
            ChkGameBoostPriority.IsChecked = cfg.BoostGamePriority;
            ChkGameBoostBgThrottle.IsChecked = cfg.ThrottleBackgroundApps;
            ChkGameBoostTrimRam.IsChecked = cfg.TrimBackgroundRam;
            ChkGameBoostPowerPlan.IsChecked = cfg.SwitchHighPerformancePower;
            ChkGameBoostTimer.IsChecked = cfg.EnableHighResTimer;
            ChkGameBoostFullscreen.IsChecked = cfg.AutoDetectFullscreenGames;
            ChkGbSuspendNox.IsChecked = cfg.SuspendHeavyNoxFeatures;
            ChkGbPauseSearch.IsChecked = cfg.PauseWindowsSearch;
            ChkGbPauseUpdates.IsChecked = cfg.PauseUpdateTransfers;
            ChkGbPauseSysMain.IsChecked = cfg.PauseSysMain;
            ChkGbFreezeApps.IsChecked = cfg.FreezeSelectedApps;
            ChkGbGpuFocus.IsChecked = cfg.ForceHighPerfGpuPreference;
            ChkGbPullGameFromPagefile.IsChecked = cfg.PullGameFromPagefile;
            ChkGbCloseRelaunchApps.IsChecked = cfg.CloseAndRelaunchSelectedApps;
            ChkGbAutoCloseHeavySwap.IsChecked = cfg.AutoCloseHeavySwapApps;
            ChkGbShutdownWsl.IsChecked = cfg.ShutdownWslWhileGaming;
            ChkGbRustMode.IsChecked = cfg.ActivateRustModeInGame;
        }

        RefreshGameBoostListsUi();
        RefreshGameBoostRunningAppsUi();
        ApplyGameBoostStatusToUi(_gameBooster.Status);
    }

    private void RefreshGameBoostListsUi()
    {
        var cfg = _profiles.Settings.GameBoost;
        GameBoostCustomGamesListBox.Items.Clear();
        foreach (var g in cfg.CustomGameProcesses)
        {
            GameBoostCustomGamesListBox.Items.Add(g);
        }

        GameBoostExcludedListBox.Items.Clear();
        foreach (var ex in cfg.ExcludedBackgroundApps)
        {
            GameBoostExcludedListBox.Items.Add(ex);
        }

        GameBoostFreezeListBox.Items.Clear();
        foreach (var fr in cfg.AppsToFreezeWhileGaming)
        {
            GameBoostFreezeListBox.Items.Add(fr);
        }

        GameBoostCloseRelaunchListBox.Items.Clear();
        foreach (var cl in cfg.AppsToCloseAndRelaunchWhileGaming)
        {
            GameBoostCloseRelaunchListBox.Items.Add(cl);
        }
    }

    private void RefreshGameBoostRunningAppsUi()
    {
        _gameBoostRunningCache.Clear();
        GameBoostRunningListBox.Items.Clear();
        foreach (var p in GameBoosterService.GetBoostableRunningProcesses(25))
        {
            _gameBoostRunningCache.Add(p);
            GameBoostRunningListBox.Items.Add($"{p.WorkingSetMb,6:F0} MB   {p.Name}  (PID {p.Pid})");
        }
    }

    private void ApplyGameBoostStatusToUi(GameBoostStatus status)
    {
        if (GameBoostStatusText == null || GameBoostPillText == null) return;
        GameBoostStatusText.Text = status.Summary;
        DashBoostSummaryText.Text = status.Summary;

        GbKpiGameText.Text = status.IsBoosting && !string.IsNullOrEmpty(status.ActiveGameName)
            ? status.ActiveGameName
            : "None";
        GbKpiThrottledText.Text = status.PausedServicesCount > 0 || status.FrozenAppsCount > 0 || status.ClosedAppsCount > 0
            ? $"{status.ThrottledBackgroundCount} (+{status.PausedServicesCount}s/{status.FrozenAppsCount}f/{status.ClosedAppsCount}c)"
            : status.ThrottledBackgroundCount.ToString();
        GbKpiRamText.Text = status.PrefetchedGameMb >= 1.0
            ? $"{status.FreedRamMb:F0} MB (+{status.PrefetchedGameMb:F0} PF)"
            : $"{status.FreedRamMb:F0} MB";
        GbKpiTimerPowerText.Text = status.IsBoosting
            ? $"{(status.HighResTimerActive ? "1 ms" : "Std")} • {(status.PowerPlanBoosted ? "Max Perf" : "Std")}"
            : "Default";

        if (status.IsBoosting)
        {
            var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
            GameBoostPillText.Text = "BOOSTING";
            GameBoostPillText.Foreground = accent;
            GameBoostPillBorder.Background = BoostPillActiveBg;

            DashBoostPillText.Text = $"BOOSTING: {status.ActiveGameName}";
            DashBoostPillText.Foreground = accent;
            DashBoostPillBorder.Background = BoostPillActiveBg;
            if (SidebarBoostStateText != null)
            {
                SidebarBoostStateText.Text = $"Boost: {status.ActiveGameName}";
                SidebarBoostStateText.Foreground = accent;
            }
        }
        else if (_profiles.Settings.GameBoost.Enabled)
        {
            var good = (System.Windows.Media.Brush)FindResource("GoodBrush");
            GameBoostPillText.Text = "WATCHING";
            GameBoostPillText.Foreground = good;
            GameBoostPillBorder.Background = BoostPillIdleBg;

            DashBoostPillText.Text = "GAME BOOST: WATCHING";
            DashBoostPillText.Foreground = good;
            DashBoostPillBorder.Background = BoostPillIdleBg;
            if (SidebarBoostStateText != null)
            {
                SidebarBoostStateText.Text = "Boost: Watching";
                SidebarBoostStateText.Foreground = good;
            }
        }
        else
        {
            var muted = (System.Windows.Media.Brush)FindResource("TextMuted");
            GameBoostPillText.Text = "PAUSED";
            GameBoostPillText.Foreground = muted;
            GameBoostPillBorder.Background = BoostPillPausedBg;

            DashBoostPillText.Text = "GAME BOOST: PAUSED";
            DashBoostPillText.Foreground = muted;
            DashBoostPillBorder.Background = BoostPillPausedBg;
            if (SidebarBoostStateText != null)
            {
                SidebarBoostStateText.Text = "Boost: Paused";
                SidebarBoostStateText.Foreground = muted;
            }
        }
    }

    private void OnGameBoostSettingChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed || _profiles == null) return;
        var cfg = _profiles.Settings.GameBoost;
        cfg.Enabled = ChkGameBoostEnabled.IsChecked == true;
        cfg.BoostGamePriority = ChkGameBoostPriority.IsChecked == true;
        cfg.ThrottleBackgroundApps = ChkGameBoostBgThrottle.IsChecked == true;
        cfg.TrimBackgroundRam = ChkGameBoostTrimRam.IsChecked == true;
        cfg.SwitchHighPerformancePower = ChkGameBoostPowerPlan.IsChecked == true;
        cfg.EnableHighResTimer = ChkGameBoostTimer.IsChecked == true;
        cfg.AutoDetectFullscreenGames = ChkGameBoostFullscreen.IsChecked == true;
        cfg.SuspendHeavyNoxFeatures = ChkGbSuspendNox.IsChecked == true;
        cfg.PauseWindowsSearch = ChkGbPauseSearch.IsChecked == true;
        cfg.PauseUpdateTransfers = ChkGbPauseUpdates.IsChecked == true;
        cfg.PauseSysMain = ChkGbPauseSysMain.IsChecked == true;
        cfg.FreezeSelectedApps = ChkGbFreezeApps.IsChecked == true;
        cfg.ForceHighPerfGpuPreference = ChkGbGpuFocus.IsChecked == true;
        cfg.PullGameFromPagefile = ChkGbPullGameFromPagefile.IsChecked == true;
        cfg.CloseAndRelaunchSelectedApps = ChkGbCloseRelaunchApps.IsChecked == true;
        cfg.AutoCloseHeavySwapApps = ChkGbAutoCloseHeavySwap.IsChecked == true;
        cfg.ShutdownWslWhileGaming = ChkGbShutdownWsl.IsChecked == true;
        cfg.ActivateRustModeInGame = ChkGbRustMode.IsChecked == true;
        _profiles.Save();

        if (!cfg.Enabled && _gameBooster.Status.IsBoosting)
        {
            _ = Task.Run(() => _gameBooster.RestoreNow(enabled: false)).ContinueWith(t =>
            {
                if (!t.IsFaulted) ApplyGameBoostStatusToUi(t.Result);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        else
        {
            ApplyGameBoostStatusToUi(_gameBooster.Status.IsBoosting ? _gameBooster.Status : GameBoostStatus.Idle(cfg.Enabled));
        }
    }

    private void OnGameBoostPresetClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tag) return;
        var cfg = _profiles.Settings.GameBoost;
        cfg.Enabled = true;

        switch (tag)
        {
            case "maxfps":
                cfg.BoostGamePriority = true;
                cfg.ThrottleBackgroundApps = true;
                cfg.TrimBackgroundRam = true;
                cfg.SwitchHighPerformancePower = true;
                cfg.EnableHighResTimer = true;
                cfg.AutoDetectFullscreenGames = true;
                break;
            case "stream":
                cfg.BoostGamePriority = true;
                cfg.ThrottleBackgroundApps = true;
                cfg.TrimBackgroundRam = true;
                cfg.SwitchHighPerformancePower = true;
                cfg.EnableHighResTimer = true;
                cfg.AutoDetectFullscreenGames = true;
                foreach (var keep in new[] { "discord", "obs64", "obs", "streamlabs obs", "voicemeeter" })
                {
                    if (!cfg.ExcludedBackgroundApps.Any(x => x.Equals(keep, StringComparison.OrdinalIgnoreCase)))
                    {
                        cfg.ExcludedBackgroundApps.Add(keep);
                    }
                }
                break;
            case "light":
                cfg.BoostGamePriority = true;
                cfg.ThrottleBackgroundApps = false;
                cfg.TrimBackgroundRam = false;
                cfg.SwitchHighPerformancePower = false;
                cfg.EnableHighResTimer = true;
                cfg.AutoDetectFullscreenGames = true;
                break;
        }

        _profiles.Save();
        RefreshGameBoostUi();
        GameBoostStatusText.Text = $"Applied '{btn.Content}' Game Boost preset.";
    }

    private void OnRefreshGameBoostAppsClick(object sender, RoutedEventArgs e) => RefreshGameBoostRunningAppsUi();

    private void OnBoostSelectedRunningAppClick(object sender, RoutedEventArgs e)
    {
        int idx = GameBoostRunningListBox.SelectedIndex;
        if (idx < 0 || idx >= _gameBoostRunningCache.Count)
        {
            GameBoostStatusText.Text = "Select a running game/app from the list first.";
            return;
        }

        var target = _gameBoostRunningCache[idx];
        var cfgSnapshot = _profiles.Settings.GameBoost.Clone();
        GameBoostStatusText.Text = $"Boosting {target.Name} (PID {target.Pid})...";
        _ = Task.Run(() => _gameBooster.ForceBoostProcess(target.Pid, target.Name, cfgSnapshot)).ContinueWith(t =>
        {
            if (!t.IsFaulted) ApplyGameBoostStatusToUi(t.Result);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnAddSelectedRunningGameClick(object sender, RoutedEventArgs e)
    {
        int idx = GameBoostRunningListBox.SelectedIndex;
        if (idx < 0 || idx >= _gameBoostRunningCache.Count) return;
        string name = GameBoosterService.NormalizeProcessName(_gameBoostRunningCache[idx].Name);
        if (string.IsNullOrEmpty(name)) return;

        var list = _profiles.Settings.GameBoost.CustomGameProcesses;
        if (!list.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(name);
            _profiles.Save();
            RefreshGameBoostListsUi();
            GameBoostStatusText.Text = $"Added '{name}' to Extra Custom Games list.";
        }
    }

    private void OnAddCustomGameClick(object sender, RoutedEventArgs e)
    {
        string name = GameBoosterService.NormalizeProcessName(TxtAddCustomGame.Text);
        if (string.IsNullOrEmpty(name)) return;
        var list = _profiles.Settings.GameBoost.CustomGameProcesses;
        if (!list.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(name);
            _profiles.Save();
            RefreshGameBoostListsUi();
        }
        TxtAddCustomGame.Text = string.Empty;
    }

    private void OnRemoveCustomGameClick(object sender, RoutedEventArgs e)
    {
        int idx = GameBoostCustomGamesListBox.SelectedIndex;
        var list = _profiles.Settings.GameBoost.CustomGameProcesses;
        if (idx < 0 || idx >= list.Count) return;
        list.RemoveAt(idx);
        _profiles.Save();
        RefreshGameBoostListsUi();
    }

    private void OnAddExcludedAppClick(object sender, RoutedEventArgs e)
    {
        string name = GameBoosterService.NormalizeProcessName(TxtAddExcludedApp.Text);
        if (string.IsNullOrEmpty(name)) return;
        var list = _profiles.Settings.GameBoost.ExcludedBackgroundApps;
        if (!list.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(name);
            _profiles.Save();
            RefreshGameBoostListsUi();
        }
        TxtAddExcludedApp.Text = string.Empty;
    }

    private void OnRemoveExcludedAppClick(object sender, RoutedEventArgs e)
    {
        int idx = GameBoostExcludedListBox.SelectedIndex;
        var list = _profiles.Settings.GameBoost.ExcludedBackgroundApps;
        if (idx < 0 || idx >= list.Count) return;
        list.RemoveAt(idx);
        _profiles.Save();
        RefreshGameBoostListsUi();
    }

    private void OnAddFreezeAppClick(object sender, RoutedEventArgs e)
    {
        string name = GameBoosterService.NormalizeProcessName(TxtAddFreezeApp.Text);
        if (string.IsNullOrEmpty(name)) return;
        if (GameBoosterService.IsProtectedBackgroundProcess(name))
        {
            GameBoostStatusText.Text = $"Refused: '{name}' is a protected OS/system/anti-cheat process.";
            return;
        }
        var list = _profiles.Settings.GameBoost.AppsToFreezeWhileGaming;
        if (!list.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(name);
            _profiles.Save();
            RefreshGameBoostListsUi();
        }
        TxtAddFreezeApp.Text = string.Empty;
    }

    private void OnRemoveFreezeAppClick(object sender, RoutedEventArgs e)
    {
        int idx = GameBoostFreezeListBox.SelectedIndex;
        var list = _profiles.Settings.GameBoost.AppsToFreezeWhileGaming;
        if (idx < 0 || idx >= list.Count) return;
        list.RemoveAt(idx);
        _profiles.Save();
        RefreshGameBoostListsUi();
    }

    private void OnAddCloseRelaunchAppClick(object sender, RoutedEventArgs e)
    {
        string name = GameBoosterService.NormalizeProcessName(TxtAddCloseRelaunchApp.Text);
        if (string.IsNullOrEmpty(name)) return;
        if (GameBoosterService.IsProtectedBackgroundProcess(name))
        {
            GameBoostStatusText.Text = $"Refused: '{name}' is a protected OS/system/anti-cheat process.";
            return;
        }
        var list = _profiles.Settings.GameBoost.AppsToCloseAndRelaunchWhileGaming;
        if (!list.Any(x => x.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            list.Add(name);
            _profiles.Save();
            RefreshGameBoostListsUi();
        }
        TxtAddCloseRelaunchApp.Text = string.Empty;
    }

    private void OnRemoveCloseRelaunchAppClick(object sender, RoutedEventArgs e)
    {
        int idx = GameBoostCloseRelaunchListBox.SelectedIndex;
        var list = _profiles.Settings.GameBoost.AppsToCloseAndRelaunchWhileGaming;
        if (idx < 0 || idx >= list.Count) return;
        list.RemoveAt(idx);
        _profiles.Save();
        RefreshGameBoostListsUi();
    }

    // ==================== NETWORK SUITE TAB ====================

    private void RefreshNetworkTabConfigUi()
    {
        if (ComboNetAdapter == null) return;
        var cfg = _profiles.Settings.Network;
        var adapters = NetworkTrafficService.ListAdapters();

        using (SuppressEvents())
        {
            ComboNetAdapter.Items.Clear();
            int selIdx = 0;
            for (int i = 0; i < adapters.Count; i++)
            {
                var a = adapters[i];
                string statusTag = a.Id == "ALL" ? "" : (a.IsUp ? " [UP]" : " [DOWN]");
                ComboNetAdapter.Items.Add(new ComboBoxItem { Content = $"{a.Name}{statusTag}", Tag = a.Id });
                if (a.Id.Equals(cfg.SelectedAdapterId, StringComparison.OrdinalIgnoreCase))
                {
                    selIdx = i;
                }
            }
            if (ComboNetAdapter.Items.Count > 0) ComboNetAdapter.SelectedIndex = selIdx;

            BtnNetToggleUnits.Content = cfg.UseBitsPerSecond ? "Units: Mbps" : "Units: MB/s";
            ChkNetTaskbarMonitor.IsChecked = cfg.ShowTaskbarMonitor;
            ChkNetHideTaskbarInGame.IsChecked = cfg.HideTaskbarMonitorWhileGaming;
            ChkNetFloatingPill.IsChecked = cfg.ShowFloatingPill;
            ChkNetHidePillInGame.IsChecked = cfg.HideFloatingPillWhileGaming;
            ChkNetExcludeLocalhost.IsChecked = cfg.ExcludeLocalhost;
            ChkNetTrackBackground.IsChecked = cfg.TrackPerAppInBackground;
            ChkNetDailyCap.IsChecked = cfg.DailyCapAlertEnabled;
            SliderNetDailyCapGb.Value = Math.Clamp(cfg.DailyCapGb, SliderNetDailyCapGb.Minimum, SliderNetDailyCapGb.Maximum);
            LblNetDailyCapGb.Text = $"{cfg.DailyCapGb:F0} GB";
        }
    }

    private void UpdateNetworkTabLiveUi(NetworkSpeedSnapshot snap, NetworkMetrics? pingMetrics)
    {
        bool useBits = _profiles.Settings.Network.UseBitsPerSecond;
        NetKpiDownText.Text = NetworkFormatHelper.FormatSpeed(snap.DownloadBytesPerSec, useBits);
        NetKpiPeakDownText.Text = $"Peak: {NetworkFormatHelper.FormatSpeed(snap.PeakDownloadBytesPerSec, useBits)}";
        NetKpiUpText.Text = NetworkFormatHelper.FormatSpeed(snap.UploadBytesPerSec, useBits);
        NetKpiPeakUpText.Text = $"Peak: {NetworkFormatHelper.FormatSpeed(snap.PeakUploadBytesPerSec, useBits)}";

        NetKpiTodayText.Text = NetworkFormatHelper.FormatBytes(snap.TodayTotalBytes);
        NetKpiTodayText.Foreground = (System.Windows.Media.Brush)FindResource(snap.DailyCapExceeded ? "DangerBrush" : "AccentBrush");
        NetKpiSessionText.Text = $"Session: {NetworkFormatHelper.FormatBytes(snap.SessionTotalBytes)} (↓{NetworkFormatHelper.FormatBytes(snap.SessionDownloadBytes)} / ↑{NetworkFormatHelper.FormatBytes(snap.SessionUploadBytes)})";

        NetKpiMonthText.Text = NetworkFormatHelper.FormatBytes(snap.MonthTotalBytes);
        string pingTxt = pingMetrics is { IsOnline: true, PingMs: >= 0 } ? $"{pingMetrics.PingMs} ms" : "---";
        NetKpiAllTimeText.Text = $"All-Time: {NetworkFormatHelper.FormatBytes(snap.AllTimeTotalBytes)}  |  Ping: {pingTxt}";

        NetEtwStatusText.Text = $"  •  {_perAppNetwork.StatusMessage}";
        NetEtwStatusText.Foreground = (System.Windows.Media.Brush)FindResource(_perAppNetwork.IsRunning ? "GoodBrush" : "WarnBrush");

        if ((DateTime.UtcNow - _lastPerAppNetUiRefreshUtc).TotalMilliseconds >= 900)
        {
            RefreshPerAppNetworkListUi(force: false);
        }

        if ((DateTime.UtcNow - _lastPeriodHistoryUiRefreshUtc).TotalSeconds >= 4.0)
        {
            RefreshNetPeriodHistoryUi();
        }
    }

    private void OnNetColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is GridViewColumnHeader hdr && hdr.Column != null && hdr.Column.Header is string colName)
        {
            if (_netSortColumn.Equals(colName, StringComparison.OrdinalIgnoreCase))
            {
                _netSortDescending = !_netSortDescending;
            }
            else
            {
                _netSortColumn = colName;
                _netSortDescending = colName is "DOWN/s" or "UP/s" or "TOTAL";
            }
            RefreshPerAppNetworkListUi(force: true);
        }
    }

    private void RefreshPerAppNetworkListUi(bool force)
    {
        if (PerAppNetworkListView == null) return;
        _lastPerAppNetUiRefreshUtc = DateTime.UtcNow;

        IEnumerable<PerAppTrafficRow> query = _perAppNetwork.GetSnapshot(
            pids => _networkActions.IsAnyPidSuspended(pids),
            (exe, svc) => _networkActions.IsRowFirewallBlocked(exe, svc));

        string filter = TxtNetFilter?.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(filter))
        {
            query = query.Where(r =>
                r.DisplayName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.InitiatedBySummary.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.HostedServiceName.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                r.CompanyName.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        query = _netSortColumn switch
        {
            "APP / SERVICE" => _netSortDescending
                ? query.OrderByDescending(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
                : query.OrderBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase),
            "UP/s" => _netSortDescending
                ? query.OrderByDescending(r => r.UploadBytesPerSec).ThenByDescending(r => r.TotalBytes)
                : query.OrderBy(r => r.UploadBytesPerSec).ThenBy(r => r.TotalBytes),
            "TOTAL" => _netSortDescending
                ? query.OrderByDescending(r => r.TotalBytes)
                : query.OrderBy(r => r.TotalBytes),
            "INITIATED BY (ORIGIN)" => _netSortDescending
                ? query.OrderByDescending(r => r.InitiatedBySummary, StringComparer.OrdinalIgnoreCase)
                : query.OrderBy(r => r.InitiatedBySummary, StringComparer.OrdinalIgnoreCase),
            _ => _netSortDescending
                ? query.OrderByDescending(r => r.DownloadBytesPerSec).ThenByDescending(r => r.TotalBytes)
                : query.OrderBy(r => r.DownloadBytesPerSec).ThenBy(r => r.TotalBytes)
        };

        var rows = query.ToList();
        bool useBits = _profiles.Settings.Network.UseBitsPerSecond;
        var dangerBrush = (System.Windows.Media.Brush)FindResource("DangerBrush");
        var warnBrush = (System.Windows.Media.Brush)FindResource("WarnBrush");
        var mutedBrush = (System.Windows.Media.Brush)FindResource("TextMuted");

        using (SuppressEvents())
        {
            _perAppNetCache.Clear();
            PerAppNetworkListView.Items.Clear();

            int restoreIndex = -1;
            long sumDown = 0, sumUp = 0;

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                _perAppNetCache.Add(r);
                sumDown += r.TotalDownloadBytes;
                sumUp += r.TotalUploadBytes;

                string badge = r.IsFirewallBlocked ? "[BLOCK]" : (r.IsSuspended ? "[FROZEN]" : "");
                var badgeBrush = r.IsFirewallBlocked ? dangerBrush : (r.IsSuspended ? warnBrush : mutedBrush);

                PerAppNetworkListView.Items.Add(new NetworkAppGridItem(
                    badge,
                    badgeBrush,
                    r.DisplayName,
                    NetworkFormatHelper.FormatSpeed(r.DownloadBytesPerSec, useBits),
                    NetworkFormatHelper.FormatSpeed(r.UploadBytesPerSec, useBits),
                    NetworkFormatHelper.FormatBytes(r.TotalBytes),
                    r.InitiatedBySummary,
                    r));

                if (_selectedNetGroupKey != null && r.GroupKey.Equals(_selectedNetGroupKey, StringComparison.OrdinalIgnoreCase))
                {
                    restoreIndex = i;
                }
            }

            if (restoreIndex >= 0)
            {
                PerAppNetworkListView.SelectedIndex = restoreIndex;
            }
            NetTotalFooterText.Text = $"Tracked apps: {rows.Count}  |  Total Captured: {NetworkFormatHelper.FormatBytes(sumDown + sumUp)} (↓ {NetworkFormatHelper.FormatBytes(sumDown)} / ↑ {NetworkFormatHelper.FormatBytes(sumUp)})  •  Click any column header to sort";
        }
    }

    private PerAppTrafficRow? GetSelectedNetRow()
    {
        int idx = PerAppNetworkListView.SelectedIndex;
        return idx >= 0 && idx < _perAppNetCache.Count ? _perAppNetCache[idx] : null;
    }

    private void OnPerAppNetworkSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        var row = GetSelectedNetRow();
        if (row == null) return;
        _selectedNetGroupKey = row.GroupKey;
        BtnNetFreezeToggle.Content = row.IsSuspended ? "Resume App" : "Freeze App";
        BtnNetFirewallToggle.Content = row.IsFirewallBlocked ? "Unblock Net" : "Block Net";
        BtnNetEndTask.Content = !string.IsNullOrWhiteSpace(row.HostedServiceName) ? "Stop Service" : "End Task";
        InspectSelectedNetAppAsync(row);
    }

    private void OnNetInspectSelectedClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null)
        {
            NetActionStatusText.Text = "Select an app from the list above first.";
            return;
        }
        InspectSelectedNetAppAsync(row);
    }

    private void OnPerAppNetworkDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (GetSelectedNetRow() != null)
        {
            OpenForensicWindowForSelectedRow();
        }
    }

    private void OnNetKnowMoreClick(object sender, RoutedEventArgs e) =>
        OpenForensicWindowForSelectedRow();

    private void OpenForensicWindowForSelectedRow()
    {
        var row = GetSelectedNetRow();
        if (row == null)
        {
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
            NetActionStatusText.Text = "Select an app or Windows Service from the table first, then click 'I Wanna Know More'.";
            return;
        }

        string groupKey = row.GroupKey;
        var win = new ProcessForensicWindow(
            initialRow: row,
            getLatestRow: () => _perAppNetCache.FirstOrDefault(r => r.GroupKey.Equals(groupKey, StringComparison.OrdinalIgnoreCase)),
            resolver: _perAppNetwork.OriginResolver,
            actions: _networkActions,
            getTotalDownBps: () => _networkTraffic.GetSnapshot().DownloadBytesPerSec,
            onActionCompleted: () => Dispatcher.BeginInvoke(() => RefreshPerAppNetworkListUi(force: true)))
        {
            Owner = this
        };
        win.Show();
    }

    private void InspectSelectedNetAppAsync(PerAppTrafficRow row)
    {
        NetInspectorTitleText.Text = $"INSPECTING: {row.DisplayName}";
        NetOriginDetailsText.Text = "Resolving process owner, launch tree, service triggers & live TCP/UDP endpoints...";
        _remoteConnCache.Clear();
        NetRemoteConnectionsListBox.Items.Clear();

        int primaryPid = row.ActivePids.Length > 0 ? row.ActivePids[0] : 0;
        int[] allPids = [.. row.ActivePids];
        var resolver = _perAppNetwork.OriginResolver;

        Task.Run(async () =>
        {
            var detailed = primaryPid > 0 ? resolver.InspectDetailed(primaryPid) : null;
            var activity = ProcessActivityInspector.Inspect(row, detailed);
            var endpoints = resolver.GetRemoteEndpointsForPids(allPids);
            var enriched = new List<(string RemoteIp, string DisplayLine)>(endpoints.Count);
            int dnsLookups = 0;

            foreach (var ep in endpoints)
            {
                string host = string.Empty;
                if (dnsLookups < 6 && ep.RemoteAddress is not "*" and not "0.0.0.0" and not "::" and not "127.0.0.1" and not "::1")
                {
                    dnsLookups++;
                    host = await resolver.ResolveHostnameAsync(ep.RemoteAddress);
                }
                string remoteTxt = ep.RemotePort > 0 ? $"{ep.RemoteAddress}:{ep.RemotePort}" : ep.RemoteAddress;
                string hostPart = !string.IsNullOrEmpty(host) ? $" ({host})" : "";
                string ipBlockTag = _networkActions.IsIpFirewallBlocked(ep.RemoteAddress) ? "[BLOCKED] " : "";
                enriched.Add((ep.RemoteAddress, $"{ipBlockTag}{ep.Protocol,-4} :{ep.LocalPort,-5} → {remoteTxt}{hostPart} [{ep.State}]"));
            }
            return (Detailed: detailed, Activity: activity, Endpoints: enriched);
        }).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            var (detailed, activity, endpoints) = t.Result;
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"App: {row.DisplayName}  ({row.OriginCategory})");
            sb.AppendLine($"Stored By: {activity.StoredBy}");
            sb.AppendLine($"Requested By / Wants This: {activity.RequestedBy}");
            sb.AppendLine($"Media / Active Window: {activity.ActiveMediaOrWindow}");
            sb.AppendLine($"Installing / Consuming: {activity.ActiveInstallOrTransfer}");
            if (!string.IsNullOrWhiteSpace(activity.DiskIoSummary))
            {
                sb.AppendLine(activity.DiskIoSummary);
            }
            if (detailed != null && (!string.IsNullOrWhiteSpace(detailed.OwnerAccount) || detailed.IsElevated.HasValue))
            {
                string acct = string.IsNullOrWhiteSpace(detailed.OwnerAccount) ? "Unknown" : detailed.OwnerAccount;
                string elev = detailed.IsElevated.HasValue ? (detailed.IsElevated.Value ? "Elevated (Admin)" : "Standard User") : "Unknown";
                sb.AppendLine($"Account: {acct}  |  Privilege: {elev}");
            }
            if (detailed != null && detailed.CreationFileTime > 0)
            {
                try
                {
                    var startedLocal = DateTime.FromFileTime(detailed.CreationFileTime);
                    var age = DateTime.Now - startedLocal;
                    string ageTxt = age.TotalHours >= 1 ? $"{age.TotalHours:F1}h ago" : (age.TotalMinutes >= 1 ? $"{age.TotalMinutes:F0}m ago" : $"{Math.Max(0, age.TotalSeconds):F0}s ago");
                    sb.AppendLine($"Started At: {startedLocal:HH:mm:ss} ({ageTxt})");
                }
                catch { }
            }
            if (detailed != null && detailed.LaunchChain.Count > 0)
            {
                sb.AppendLine($"Launch Chain: {string.Join(" → ", detailed.LaunchChain)}");
            }
            if (detailed != null && !string.IsNullOrWhiteSpace(detailed.ParentExecutablePath))
            {
                sb.AppendLine($"Parent Path: {detailed.ParentExecutablePath}");
            }
            if (!string.IsNullOrWhiteSpace(row.HostedServiceName))
            {
                sb.AppendLine($"Windows Service: {row.HostedServiceName}");
            }
            if (detailed != null && !string.IsNullOrWhiteSpace(detailed.ServiceStartupSummary))
            {
                sb.AppendLine($"Service Trigger/Config: {detailed.ServiceStartupSummary}");
            }
            if (!string.IsNullOrWhiteSpace(row.CompanyName))
            {
                sb.AppendLine($"Publisher: {row.CompanyName}");
            }
            if (!string.IsNullOrWhiteSpace(row.ExecutablePath))
            {
                sb.AppendLine($"Path: {row.ExecutablePath}");
            }
            if (detailed != null && !string.IsNullOrWhiteSpace(detailed.CommandLine))
            {
                string cmd = detailed.CommandLine.Length > 280 ? detailed.CommandLine[..280] + "…" : detailed.CommandLine;
                sb.AppendLine($"CmdLine: {cmd}");
            }
            sb.Append($"PIDs: {(row.ActivePids.Length > 0 ? string.Join(", ", row.ActivePids.Take(8)) : "Exited")}  |  Conns: {row.ConnectionCount:N0}  |  Peak: ↓{NetworkFormatHelper.FormatSpeed(row.PeakDownloadBytesPerSec)} / ↑{NetworkFormatHelper.FormatSpeed(row.PeakUploadBytesPerSec)}");

            NetInspectorTitleText.Text = $"ORIGIN INSPECTOR — {row.DisplayName}";
            NetOriginDetailsText.Text = sb.ToString();

            _remoteConnCache.Clear();
            NetRemoteConnectionsListBox.Items.Clear();
            if (endpoints.Count == 0)
            {
                NetRemoteConnectionsListBox.Items.Add("(No active sockets right now)");
            }
            else
            {
                foreach (var item in endpoints)
                {
                    _remoteConnCache.Add(item);
                    NetRemoteConnectionsListBox.Items.Add(item.DisplayLine);
                }
            }
            UpdateBlockIpButtonText();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnNetCopyOriginClick(object sender, RoutedEventArgs e)
    {
        string text = NetOriginDetailsText?.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            NetActionStatusText.Text = "Copied full Origin & Initiator info to clipboard.";
        }
        catch (Exception ex)
        {
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
            NetActionStatusText.Text = $"Clipboard copy failed: {ex.Message}";
        }
    }

    private void OnNetCopyExePathClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null || string.IsNullOrWhiteSpace(row.ExecutablePath)) return;
        try
        {
            System.Windows.Clipboard.SetText(row.ExecutablePath);
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            NetActionStatusText.Text = $"Copied path: {row.ExecutablePath}";
        }
        catch { }
    }

    private void UpdateBlockIpButtonText()
    {
        if (BtnNetBlockIp == null) return;
        int idx = NetRemoteConnectionsListBox.SelectedIndex;
        if (idx >= 0 && idx < _remoteConnCache.Count && _networkActions.IsIpFirewallBlocked(_remoteConnCache[idx].RemoteIp))
        {
            BtnNetBlockIp.Content = "Unblock IP";
        }
        else
        {
            BtnNetBlockIp.Content = "Block IP";
        }
    }

    private void OnNetRemoteConnectionSelectionChanged(object sender, SelectionChangedEventArgs e) =>
        UpdateBlockIpButtonText();

    private void OnNetCopySelectedIpClick(object sender, RoutedEventArgs e)
    {
        int idx = NetRemoteConnectionsListBox.SelectedIndex;
        if (idx < 0 || idx >= _remoteConnCache.Count)
        {
            NetActionStatusText.Text = "Select an active remote connection on the right first.";
            return;
        }
        string ip = _remoteConnCache[idx].RemoteIp;
        try
        {
            System.Windows.Clipboard.SetText(ip);
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            NetActionStatusText.Text = $"Copied remote IP '{ip}' to clipboard.";
        }
        catch { }
    }

    private void OnNetCopySelectedConnLineClick(object sender, RoutedEventArgs e)
    {
        int idx = NetRemoteConnectionsListBox.SelectedIndex;
        if (idx < 0 || idx >= _remoteConnCache.Count) return;
        try
        {
            System.Windows.Clipboard.SetText(_remoteConnCache[idx].DisplayLine);
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            NetActionStatusText.Text = "Copied connection line to clipboard.";
        }
        catch { }
    }

    private void OnNetCopyAllConnectionsClick(object sender, RoutedEventArgs e)
    {
        if (_remoteConnCache.Count == 0)
        {
            NetActionStatusText.Text = "No active remote connections to copy.";
            return;
        }
        try
        {
            System.Windows.Clipboard.SetText(string.Join(Environment.NewLine, _remoteConnCache.Select(c => c.DisplayLine)));
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            NetActionStatusText.Text = $"Copied {_remoteConnCache.Count} remote connection(s) to clipboard.";
        }
        catch { }
    }

    private void OnNetBlockSelectedIpClick(object sender, RoutedEventArgs e)
    {
        int idx = NetRemoteConnectionsListBox.SelectedIndex;
        if (idx < 0 || idx >= _remoteConnCache.Count)
        {
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
            NetActionStatusText.Text = "Click a remote connection in the right box first to block its IP.";
            return;
        }
        string ip = _remoteConnCache[idx].RemoteIp;
        NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        NetActionStatusText.Text = $"Updating Windows Firewall rule for remote IP {ip}...";

        Task.Run(() => _networkActions.ToggleFirewallBlockIp(ip)).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            var res = t.Result;
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
            NetActionStatusText.Text = res.Message;
            var row = GetSelectedNetRow();
            if (row != null) InspectSelectedNetAppAsync(row);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnNetAdapterChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        if (ComboNetAdapter.SelectedItem is ComboBoxItem ci && ci.Tag is string id)
        {
            _profiles.Settings.Network.SelectedAdapterId = id;
            _profiles.Save();
            _networkTraffic.ApplyConfig(_profiles.Settings.Network);
        }
    }

    private void OnNetToggleUnitsClick(object sender, RoutedEventArgs e)
    {
        _profiles.Settings.Network.UseBitsPerSecond = !_profiles.Settings.Network.UseBitsPerSecond;
        _profiles.Save();
        BtnNetToggleUnits.Content = _profiles.Settings.Network.UseBitsPerSecond ? "Units: Mbps" : "Units: MB/s";
        RefreshPerAppNetworkListUi(force: true);
    }

    private void OnNetOptionChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        var cfg = _profiles.Settings.Network;
        cfg.ShowTaskbarMonitor = ChkNetTaskbarMonitor.IsChecked == true;
        cfg.HideTaskbarMonitorWhileGaming = ChkNetHideTaskbarInGame.IsChecked == true;
        cfg.ShowFloatingPill = ChkNetFloatingPill.IsChecked == true;
        cfg.HideFloatingPillWhileGaming = ChkNetHidePillInGame.IsChecked == true;
        cfg.ExcludeLocalhost = ChkNetExcludeLocalhost.IsChecked == true;
        cfg.TrackPerAppInBackground = ChkNetTrackBackground.IsChecked == true;
        cfg.DailyCapAlertEnabled = ChkNetDailyCap.IsChecked == true;

        _perAppNetwork.ExcludeLocalhost = cfg.ExcludeLocalhost;
        _networkTraffic.ApplyConfig(cfg);
        _setTaskbarMonitorVisible(cfg.ShowTaskbarMonitor);
        _setFloatingPillVisible(cfg.ShowFloatingPill);
        _profiles.Save();

        if (cfg.TrackPerAppInBackground && !_perAppNetwork.IsRunning && !_gameBooster.Status.IsBoosting)
        {
            _ = Task.Run(_perAppNetwork.Start);
        }
    }

    private void OnNetDailyCapSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblNetDailyCapGb == null) return;
        double gb = Math.Round(SliderNetDailyCapGb.Value);
        _profiles.Settings.Network.DailyCapGb = gb;
        LblNetDailyCapGb.Text = $"{gb:F0} GB";
        _networkTraffic.ApplyConfig(_profiles.Settings.Network);
        ScheduleSaveSettings();
    }

    private void OnNetResetSessionClick(object sender, RoutedEventArgs e)
    {
        _networkTraffic.ResetSession();
        NetActionStatusText.Text = "Reset session traffic & peak speed counters.";
    }

    private void OnNetResetTodayClick(object sender, RoutedEventArgs e)
    {
        _networkTraffic.ResetToday();
        NetActionStatusText.Text = "Reset today's traffic counter.";
    }

    private void OnNetClearAppsClick(object sender, RoutedEventArgs e)
    {
        _perAppNetwork.ResetCounters();
        _selectedNetGroupKey = null;
        RefreshPerAppNetworkListUi(force: true);
        NetActionStatusText.Text = "Cleared per-app network table.";
    }

    private void OnNetFilterChanged(object sender, TextChangedEventArgs e)
    {
        if (TxtNetFilterPlaceholder != null)
        {
            TxtNetFilterPlaceholder.Visibility = string.IsNullOrEmpty(TxtNetFilter.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        if (IsSuppressed) return;
        RefreshPerAppNetworkListUi(force: true);
    }

    private void OnNetExportCsvClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV File (*.csv)|*.csv",
            FileName = $"NOXToolkit_Network_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            try
            {
                var rows = _perAppNetwork.GetSnapshot();
                PerAppNetworkMonitor.ExportToCsv(dlg.FileName, rows);
                NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
                NetActionStatusText.Text = $"Exported {rows.Count} app(s) to {System.IO.Path.GetFileName(dlg.FileName)}.";
            }
            catch (Exception ex)
            {
                NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
                NetActionStatusText.Text = $"Export failed: {ex.Message}";
            }
        }
    }

    private void OnNetThrottleSelectedClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null) return;
        var res = _networkActions.ThrottleApp(row.ActivePids, row.DisplayName);
        NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        NetActionStatusText.Text = res.Message;
    }

    private void OnNetFreezeSelectedClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null) return;
        var res = row.IsSuspended
            ? _networkActions.ResumeApp(row.ActivePids, row.DisplayName)
            : _networkActions.SuspendApp(row.ActivePids, row.DisplayName);
        NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
        NetActionStatusText.Text = res.Message;
        RefreshPerAppNetworkListUi(force: true);
    }

    private void OnNetCutConnectionsClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null) return;
        NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        NetActionStatusText.Text = $"Forcibly disconnecting live TCP sockets for {row.DisplayName}...";

        int[] pids = [.. row.ActivePids];
        string name = row.DisplayName;
        Task.Run(() => NetworkAppActionsService.ForceDisconnectNetworkConnections(pids, name)).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            var res = t.Result;
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
            NetActionStatusText.Text = res.Message;
            var refreshed = GetSelectedNetRow();
            if (refreshed != null) InspectSelectedNetAppAsync(refreshed);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnNetFirewallToggleClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null) return;
        NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        NetActionStatusText.Text = $"Updating Windows Firewall rule for {row.DisplayName}...";

        int[] activePids = [.. row.ActivePids];
        Task.Run(() => _networkActions.ToggleFirewallBlockForRow(row.ExecutablePath, row.HostedServiceName, row.DisplayName, activePids)).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            var res = t.Result;
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
            NetActionStatusText.Text = res.Message;
            RefreshPerAppNetworkListUi(force: true);
            var refreshed = GetSelectedNetRow();
            if (refreshed != null)
            {
                BtnNetFirewallToggle.Content = refreshed.IsFirewallBlocked ? "Unblock Net" : "Block Net";
                InspectSelectedNetAppAsync(refreshed);
            }
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnNetPeriodModeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string tag) return;
        if (!Enum.TryParse<NetworkUsagePeriod>(tag, out var period)) return;
        _selectedNetPeriod = period;
        _selectedNetPeriodKey = null;
        UpdatePeriodModeButtonStyles();
        RefreshNetPeriodHistoryUi();
    }

    private void UpdatePeriodModeButtonStyles()
    {
        if (BtnPeriodHourly == null) return;
        var accent = (Style)FindResource("AccentButton");
        var normal = (Style)FindResource(typeof(System.Windows.Controls.Button));
        BtnPeriodHourly.Style = _selectedNetPeriod == NetworkUsagePeriod.Hourly ? accent : normal;
        BtnPeriodDaily.Style = _selectedNetPeriod == NetworkUsagePeriod.Daily ? accent : normal;
        BtnPeriodWeekly.Style = _selectedNetPeriod == NetworkUsagePeriod.Weekly ? accent : normal;
        BtnPeriodMonthly.Style = _selectedNetPeriod == NetworkUsagePeriod.Monthly ? accent : normal;
    }

    private void RefreshNetPeriodHistoryUi()
    {
        if (NetPeriodHistoryListView == null) return;
        _lastPeriodHistoryUiRefreshUtc = DateTime.UtcNow;

        var rows = _networkTraffic.GetUsageByPeriod(_selectedNetPeriod);
        using (SuppressEvents())
        {
            _netPeriodCache.Clear();
            NetPeriodHistoryListView.Items.Clear();
            int restoreIdx = -1;

            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                _netPeriodCache.Add(r);
                NetPeriodHistoryListView.Items.Add(new NetworkPeriodGridItem(
                    r.DisplayLabel,
                    NetworkFormatHelper.FormatBytes(r.DownloadBytes),
                    NetworkFormatHelper.FormatBytes(r.UploadBytes),
                    NetworkFormatHelper.FormatBytes(r.TotalBytes),
                    r.ConnectionCount.ToString("N0"),
                    r));
                if (_selectedNetPeriodKey != null && r.PeriodKey == _selectedNetPeriodKey)
                {
                    restoreIdx = i;
                }
            }

            if (restoreIdx >= 0)
            {
                NetPeriodHistoryListView.SelectedIndex = restoreIdx;
            }
            else if (_netPeriodCache.Count > 0 && NetPeriodHistoryListView.SelectedIndex < 0)
            {
                NetPeriodHistoryListView.SelectedIndex = 0;
                _selectedNetPeriodKey = _netPeriodCache[0].PeriodKey;
            }
        }

        UpdateSelectedPeriodSummaryUi();
    }

    private void OnNetPeriodRowSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed) return;
        int idx = NetPeriodHistoryListView.SelectedIndex;
        if (idx >= 0 && idx < _netPeriodCache.Count)
        {
            _selectedNetPeriodKey = _netPeriodCache[idx].PeriodKey;
        }
        UpdateSelectedPeriodSummaryUi();
    }

    private void UpdateSelectedPeriodSummaryUi()
    {
        if (NetSelectedPeriodSummaryText == null) return;
        int idx = NetPeriodHistoryListView.SelectedIndex;
        if (idx < 0 || idx >= _netPeriodCache.Count)
        {
            NetSelectedPeriodSummaryText.Text = "Select any Hour, Day, Week, or Month row above to inspect its exact traffic & connection count.";
            return;
        }

        var r = _netPeriodCache[idx];
        long grandTotal = _netPeriodCache.Sum(x => x.TotalBytes);
        double share = grandTotal > 0 ? (double)r.TotalBytes / grandTotal * 100.0 : 0.0;
        NetSelectedPeriodSummaryText.Text =
            $"Selected [{_selectedNetPeriod}]: {r.DisplayLabel}  |  Total: {NetworkFormatHelper.FormatBytes(r.TotalBytes)} ({share:F1}% of view)  •  ↓ {NetworkFormatHelper.FormatBytes(r.DownloadBytes)}  /  ↑ {NetworkFormatHelper.FormatBytes(r.UploadBytes)}  •  Connections: {r.ConnectionCount:N0}";
    }

    private void OnNetCopySelectedPeriodClick(object sender, RoutedEventArgs e)
    {
        string text = NetSelectedPeriodSummaryText?.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return;
        try
        {
            System.Windows.Clipboard.SetText(text);
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            NetActionStatusText.Text = "Copied selected period summary to clipboard.";
        }
        catch { }
    }

    private void OnNetEndTaskSelectedClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null) return;

        // If this is a Windows Service (e.g. Delivery Optimization / DoSvc), cleanly stop that exact service via SCM!
        if (!string.IsNullOrWhiteSpace(row.HostedServiceName))
        {
            NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
            NetActionStatusText.Text = $"Stopping Windows Service '{row.HostedServiceName}'...";
            string svcName = row.HostedServiceName;
            Task.Run(() => NetworkAppActionsService.StopWindowsServiceSafe(svcName)).ContinueWith(t =>
            {
                if (t.IsFaulted || _allowClose) return;
                var res = t.Result;
                NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(res.Success ? "GoodBrush" : "WarnBrush");
                NetActionStatusText.Text = res.Message;
                RefreshPerAppNetworkListUi(force: true);
            }, TaskScheduler.FromCurrentSynchronizationContext());
            return;
        }

        if (row.ActivePids.Length == 0)
        {
            NetActionStatusText.Text = $"{row.DisplayName} has no active PIDs running.";
            return;
        }
        int ended = 0;
        string lastMsg = string.Empty;
        foreach (int pid in row.ActivePids)
        {
            var r = RamCareService.EndProcessSafe(pid, row.ExeName);
            lastMsg = r.Message;
            if (r.Success) ended++;
        }
        NetActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(ended > 0 ? "GoodBrush" : "WarnBrush");
        NetActionStatusText.Text = ended > 0 ? $"Ended {ended} process(es) for {row.DisplayName}." : lastMsg;
        RefreshPerAppNetworkListUi(force: true);
    }

    private void OnNetOpenFolderSelectedClick(object sender, RoutedEventArgs e)
    {
        var row = GetSelectedNetRow();
        if (row == null || string.IsNullOrWhiteSpace(row.ExecutablePath) || !File.Exists(row.ExecutablePath))
        {
            NetActionStatusText.Text = "Executable file path is unavailable for this entry.";
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{row.ExecutablePath}\"",
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            NetActionStatusText.Text = $"Could not open folder: {ex.Message}";
        }
    }

    private void OnGameBoostActionClick(object sender, RoutedEventArgs e)
    {
        bool enabled = _profiles.Settings.GameBoost.Enabled;
        GameBoostStatusText.Text = "Restoring normal priorities & power plan...";
        _ = Task.Run(() => _gameBooster.RestoreNow(enabled)).ContinueWith(t =>
        {
            if (!t.IsFaulted) ApplyGameBoostStatusToUi(t.Result);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnAppBehaviorChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        _profiles.Settings.MinimizeToTray = ChkMinimizeToTray.IsChecked == true;
        _profiles.Settings.RestoreAutoFanOnExit = ChkRestoreAutoFan.IsChecked == true;
        _profiles.Save();
    }

    // ==================== BILL2-STYLE AUTO CPU-HOG GUARD & AFFINITY RULES ====================

    private void RefreshCpuHogUi()
    {
        if (ChkCpuHogEnabled == null) return;
        var cfg = _profiles.Settings.CpuHogGuard ??= new CpuHogGuardConfig();
        using (SuppressEvents())
        {
            ChkCpuHogEnabled.IsChecked = cfg.Enabled;
            SliderCpuHogThreshold.Value = Math.Clamp(cfg.CpuThresholdPercent, 10, 80);
            LblCpuHogThreshold.Text = $"{Math.Clamp(cfg.CpuThresholdPercent, 10, 80)}%";
            SliderCpuHogDuration.Value = Math.Clamp(cfg.DurationSeconds, 2, 30);
            LblCpuHogDuration.Text = $"{Math.Clamp(cfg.DurationSeconds, 2, 30)} s";
            ChkCpuHogEco.IsChecked = cfg.UseEcoMode;
            ChkCpuHogSkipFg.IsChecked = cfg.SkipForegroundApp;
            ChkCpuHogAutoRestore.IsChecked = cfg.AutoRestoreWhenCalm;
        }

        RefreshCpuHogRulesAndActiveList();
    }

    private void RefreshCpuHogRulesAndActiveList()
    {
        var cfg = _profiles.Settings.CpuHogGuard ??= new CpuHogGuardConfig();
        CpuHogRulesListBox.Items.Clear();
        foreach (var r in cfg.PerAppRules)
        {
            string cores = r.MaxCores > 0 ? $"{r.MaxCores} cores" : "All cores";
            string eco = r.EnableEcoMode ? " + Eco" : "";
            CpuHogRulesListBox.Items.Add($"{r.ProcessName,-18} → {r.Priority,-11} | {cores}{eco}");
        }

        var snap = _cpuHogGuard.GetSnapshot(cfg.Enabled);
        CpuHogStatusText.Text = snap.Summary;
        CpuHogActiveListBox.Items.Clear();
        if (snap.ActiveHogs.Count == 0)
        {
            CpuHogActiveListBox.Items.Add("(No throttled hogs or active rules right now)");
        }
        else
        {
            foreach (var h in snap.ActiveHogs)
            {
                string cpuPart = h.PeakCpuPercent > 0 ? $" (peak {h.PeakCpuPercent:F0}%)" : "";
                CpuHogActiveListBox.Items.Add($"{h.Name} (PID {h.Pid}){cpuPart} — {h.AppliedAction}");
            }
        }
    }

    private void OnCpuHogSettingChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed || _profiles == null) return;
        var cfg = _profiles.Settings.CpuHogGuard ??= new CpuHogGuardConfig();
        cfg.Enabled = ChkCpuHogEnabled.IsChecked == true;
        cfg.UseEcoMode = ChkCpuHogEco.IsChecked == true;
        cfg.SkipForegroundApp = ChkCpuHogSkipFg.IsChecked == true;
        cfg.AutoRestoreWhenCalm = ChkCpuHogAutoRestore.IsChecked == true;
        _profiles.Save();

        if (!cfg.Enabled)
        {
            _ = Task.Run(() => _cpuHogGuard.RestoreAll()).ContinueWith(_ =>
            {
                if (!_allowClose) RefreshCpuHogRulesAndActiveList();
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }
        else
        {
            RefreshCpuHogRulesAndActiveList();
        }
    }

    private void OnCpuHogSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (IsSuppressed || LblCpuHogThreshold == null || LblCpuHogDuration == null) return;
        var cfg = _profiles.Settings.CpuHogGuard ??= new CpuHogGuardConfig();
        cfg.CpuThresholdPercent = (int)Math.Round(SliderCpuHogThreshold.Value);
        cfg.DurationSeconds = (int)Math.Round(SliderCpuHogDuration.Value);
        LblCpuHogThreshold.Text = $"{cfg.CpuThresholdPercent}%";
        LblCpuHogDuration.Text = $"{cfg.DurationSeconds} s";
        ScheduleSaveSettings();
    }

    private void OnCpuHogTriggerNowClick(object sender, RoutedEventArgs e)
    {
        var cfg = (_profiles.Settings.CpuHogGuard ?? new CpuHogGuardConfig()).Clone();
        int fgPid = _lastForegroundPid;
        int gamePid = _gameBooster.Status.IsBoosting ? _gameBooster.Status.ActiveGamePid : 0;
        CpuHogStatusText.Text = "Scanning running background apps for CPU hogs & applying rules...";

        Task.Run(() =>
        {
            // Two quick passes separated by 650 ms so GetProcessTimes has a live CPU % delta even if 24/7 Guard was OFF
            _ = _cpuHogGuard.EvaluateTick(fgPid, gamePid, cfg, DateTime.UtcNow, manualTriggerNow: true);
            Thread.Sleep(650);
            return _cpuHogGuard.EvaluateTick(fgPid, gamePid, cfg, DateTime.UtcNow, manualTriggerNow: true);
        }).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            RefreshCpuHogRulesAndActiveList();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnCpuHogRestoreAllClick(object sender, RoutedEventArgs e)
    {
        Task.Run(() => _cpuHogGuard.RestoreAll()).ContinueWith(t =>
        {
            if (t.IsFaulted || _allowClose) return;
            RefreshCpuHogRulesAndActiveList();
            CpuHogStatusText.Text = t.Result > 0
                ? $"Restored {t.Result} process(es) back to original priority, Eco Mode & core affinity."
                : "No throttled processes were active.";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnAddCpuRuleClick(object sender, RoutedEventArgs e)
    {
        string name = GameBoosterService.NormalizeProcessName(TxtCpuRuleProcess.Text);
        if (string.IsNullOrEmpty(name)) return;
        if (!CpuHogGuardService.IsSafeRuleTarget(name))
        {
            CpuHogStatusText.Text = $"Refused: '{name}' is a protected OS/system/anti-cheat process.";
            return;
        }

        string prio = (ComboCpuRulePriority.SelectedItem as ComboBoxItem)?.Tag as string ?? "BelowNormal";
        int maxCores = 0;
        if (ComboCpuRuleCores.SelectedItem is ComboBoxItem ci && ci.Tag is string ct && int.TryParse(ct, out int c))
        {
            maxCores = c;
        }
        bool eco = ChkCpuRuleEco.IsChecked == true;

        var rules = (_profiles.Settings.CpuHogGuard ??= new CpuHogGuardConfig()).PerAppRules;
        rules.RemoveAll(r => GameBoosterService.NormalizeProcessName(r.ProcessName).Equals(name, StringComparison.OrdinalIgnoreCase));
        rules.Add(new ProcessCpuRule { ProcessName = name, Priority = prio, MaxCores = maxCores, EnableEcoMode = eco });
        _profiles.Save();
        TxtCpuRuleProcess.Text = string.Empty;
        RefreshCpuHogRulesAndActiveList();
        CpuHogStatusText.Text = $"Saved persistent rule for '{name}' ({prio}, {(maxCores > 0 ? $"{maxCores} cores" : "All cores")}{(eco ? ", Eco" : "")}).";
    }

    private void OnRemoveCpuRuleClick(object sender, RoutedEventArgs e)
    {
        int idx = CpuHogRulesListBox.SelectedIndex;
        var rules = (_profiles.Settings.CpuHogGuard ??= new CpuHogGuardConfig()).PerAppRules;
        if (idx < 0 || idx >= rules.Count) return;
        string removed = rules[idx].ProcessName;
        rules.RemoveAt(idx);
        _profiles.Save();
        RefreshCpuHogRulesAndActiveList();
        CpuHogStatusText.Text = $"Removed rule for '{removed}'. Click 'Restore All' to reset already-running instances.";
    }

    private void OnMainTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsSuppressed || !ReferenceEquals(e.Source, MainTabs)) return;
        SyncSidebarToTabIndex(MainTabs.SelectedIndex);
        if (MainTabs.SelectedItem is TabItem tab)
        {
            string header = tab.Header?.ToString() ?? string.Empty;
            if (header.Equals("Game Booster", StringComparison.OrdinalIgnoreCase))
            {
                RefreshGameBoostRunningAppsUi();
            }
            else if (header.Equals("Network", StringComparison.OrdinalIgnoreCase))
            {
                if (!_perAppNetwork.IsRunning && !_gameBooster.Status.IsBoosting)
                {
                    _ = Task.Run(_perAppNetwork.Start);
                }
                RefreshNetworkTabConfigUi();
                RefreshPerAppNetworkListUi(force: true);
                RefreshNetPeriodHistoryUi();
            }
            else if (header.Equals("CPU Performance", StringComparison.OrdinalIgnoreCase))
            {
                RefreshCpuPerfUi();
                RefreshCpuHogUi();
            }
            else if (header.Equals("PC Care", StringComparison.OrdinalIgnoreCase))
            {
                RefreshTopRamUi();
            }
            else if (header.Equals("Profiles", StringComparison.OrdinalIgnoreCase))
            {
                RefreshStartupTaskCheckboxAsync();
            }
        }
    }

    private void ScheduleSaveSettings()
    {
        if (_saveSettingsDebounce == null)
        {
            _saveSettingsDebounce = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _saveSettingsDebounce.Tick += (_, _) =>
            {
                _saveSettingsDebounce.Stop();
                _profiles?.Save();
            };
        }
        _saveSettingsDebounce.Stop();
        _saveSettingsDebounce.Start();
    }

    private void ScheduleSaveActiveProfile()
    {
        if (_saveProfileDebounce == null)
        {
            _saveProfileDebounce = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _saveProfileDebounce.Tick += (_, _) =>
            {
                _saveProfileDebounce.Stop();
                SaveActiveProfile();
            };
        }
        _saveProfileDebounce.Stop();
        _saveProfileDebounce.Start();
    }

    internal void FlushPendingProfileSave()
    {
        if (_saveProfileDebounce != null && _saveProfileDebounce.IsEnabled)
        {
            _saveProfileDebounce.Stop();
            SaveActiveProfile();
        }
        if (_saveSettingsDebounce != null && _saveSettingsDebounce.IsEnabled)
        {
            _saveSettingsDebounce.Stop();
            _profiles?.Save();
        }
    }

    private void SaveActiveProfile()
    {
        if (_profiles == null) return;
        var active = _profiles.ActiveProfile;
        active.Osd = _osd.Clone();
        active.Tuning = _tuning.Clone();
        active.System = _systemCfg.Clone();
        _profiles.Save();
    }

    private void SelectAnchorCombo(OsdAnchor anchor)
    {
        string target = anchor.ToString();
        foreach (ComboBoxItem item in ComboAnchor.Items)
        {
            if (item.Tag is string tag && tag.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                ComboAnchor.SelectedItem = item;
                break;
            }
        }
    }

    private void AttachButtonTooltips()
    {
        var byContent = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            // Header & Sidebar Navigation
            ["Hide OSD"] = "Show or hide the anti-cheat-safe Borderless OSD overlay (Hotkey: Ctrl + Shift + O).",
            ["Show OSD"] = "Show or hide the anti-cheat-safe Borderless OSD overlay (Hotkey: Ctrl + Shift + O).",
            ["Restart as Admin"] = "Relaunch NOX Toolkit with Administrator rights to unlock ETW FPS, Per-App Network, Firewall, and GPU/CPU tuning.",
            ["Dashboard"] = "Live FPS, CPU/GPU telemetry, System RAM & VRAM strip, frame-time graph, and CSV benchmark comparison.",
            ["Network"] = "Live hardware-NIC speed, Per-App ETW usage, Initiator & Forensic Inspector, Cut Net, Firewall Block, and Period History.",
            ["OSD Layout"] = "Customize every line, metric, color, font, layout mode, and refresh rate of your in-game OSD overlay.",
            ["Game Booster"] = "Universal Auto Game Booster & Level-2 Gaming Focus — gives games maximum CPU/GPU/RAM priority and restores everything on exit.",
            ["Set My PC"] = "9 one-click PC mode presets (Gaming, Work, Programming, Movie, Battery, etc.) that configure Power, CPU %, Brightness & OSD.",
            ["CPU Performance"] = "Lock CPU Max % (30%–100%), switch Windows Power Plans, configure Thermal Guard, apply kernel Hard CPU Caps + Core Affinity, and manage the Bill2-style Auto CPU-Hog Guard.",
            ["GPU Tuning"] = "Adjust GPU Core/Memory clock offsets, strict undervolt cap (≤ 975 mV), Power/Temp limits, and Custom Fan Curve (with auto-restore on exit).",
            ["Screens"] = "Multi-Screen Display Studio (WMI + DDC/CI brightness, OLED/IPS modes, RGB color balance, Display Profiles, and Day/Night Display Schedule).",
            ["PC Care"] = "RAM Care & SwapGuard (pagefile.sys), Memory Maintenance, Hardware Health (Battery & Storage), Per-Process RAM Caps, Dry-Run PC Cleaner, Safe Reversible Tweaks, Startup Apps & Bloatware removal.",
            ["Profiles"] = "Save, activate, and auto-switch named OSD/Tuning/Display profiles per game or app, and export/import full .json config bundles.",
            ["NOX Toolbox"] = "Modular on-demand PC Toolbox: Fast Disk Space Analyzer, File & App Security Scanner, Boot & Services Manager, and PowerToys-style Daily Utilities (0 MB when closed).",
            ["Updates"] = "1-Click Windows App Updater (Winget) and NOX Toolkit GitHub Releases Auto-Updater with SHA-256 verification.",

            // Dashboard & Benchmarks
            ["Game Booster →"] = "Jump to the Game Booster tab to customize automatic game detection, presets, and Level-2 Gaming Focus.",
            ["Start Recording"] = "Start recording per-second FPS, 1% Low, Frame Time, Temp, and Power metrics into a CSV benchmark file.",
            ["Compare"] = "Compare two recorded CSV benchmark runs side-by-side to see exact FPS, 1% Low, Temperature, and Power deltas.",

            // Game Booster
            ["Restore Normal"] = "Immediately end the active game boost and restore all background app priorities, power plan, timer, and paused services.",
            ["Max FPS"] = "Applies aggressive gaming optimizations: High priority, background Eco throttling, RAM trim, fastest power plan, and 1 ms timer.",
            ["Stream Safe"] = "Boosts your game while keeping streaming & voice apps (OBS, Discord, Voicemeeter) completely unthrottled.",
            ["Light Boost"] = "Gentle boost that prioritizes your game with minimal background changes for multitasking.",
            ["+ Add Game"] = "Add the selected running app permanently to your Extra Custom Games list so it auto-boosts whenever launched.",
            ["Boost Selected"] = "Immediately boost the selected running app right now without waiting for auto-detection.",

            // Network
            ["Units: MB/s"] = "Switch live network speed display between Megabytes per second (MB/s) and Megabits per second (Mbps) using Decimal SI (1 MB = 1,000 KB).",
            ["Reset Session"] = "Reset the current session's downloaded/uploaded traffic counter back to zero (does not erase Today, Monthly, or All-Time history).",
            ["Reset Today"] = "Reset today's cumulative traffic counter back to zero.",
            ["Export CSV"] = "Export the current Per-App internet usage table (speeds, totals, initiator, and service details) to a CSV spreadsheet.",
            ["Clear List"] = "Clear inactive rows from the Per-App internet usage list and start a fresh view.",
            ["Throttle"] = "Lower the selected app to BelowNormal priority + Windows Efficiency Mode (EcoQoS) so it stops competing with foreground work.",
            ["Freeze App"] = "Suspend or resume the selected app's threads so it temporarily stops using CPU and network without closing it.",
            ["Open Folder"] = "Open Windows File Explorer directly to the selected process's executable folder.",
            ["Per Hour"] = "Show hourly Download, Upload, Total traffic, and active TCP connection counts (last 168 hours).",
            ["Per Day"] = "Show daily Download, Upload, Total traffic, and active TCP connection counts (last 365 days).",
            ["Per Week"] = "Show weekly aggregated Download, Upload, Total traffic, and active TCP connection counts.",
            ["Per Month"] = "Show monthly Download, Upload, Total traffic, and active TCP connection counts (last 24 months).",

            // Set My PC
            ["Apply Mode"] = "Immediately apply the selected PC mode preset (Power Plan, CPU Max %, Turbo Boost, Brightness, and OSD).",
            ["Save Mode"] = "Save your customized CPU %, Brightness, and option toggles back into the selected PC mode preset.",

            // CPU Performance
            ["30% Eco"] = "Quick preset: cap CPU maximum state to 30% with Turbo disabled for maximum battery life and silent fans.",
            ["50% Silent"] = "Quick preset: cap CPU maximum state to 50% for whisper-quiet browsing, reading, and video playback.",
            ["80% Work"] = "Quick preset: cap CPU maximum state to 80% for cool, responsive everyday work and coding.",
            ["100% Max"] = "Quick preset: unlock 100% CPU performance with Aggressive Turbo Boost for gaming and heavy workloads.",
            ["Apply CPU Lock"] = "Apply the selected CPU Max % cap and Turbo Boost policy to the active Windows Power Plan.",
            ["Reset to 100% + Boost"] = "Restore CPU Max % back to 100% and re-enable Aggressive Turbo Boost immediately.",
            ["Force Hard Cap"] = "Enforce a kernel-level Windows Job Object CPU cap and Core Affinity mask on the selected app (works even if power plans are ignored).",
            ["Release Force Cap"] = "Remove all active kernel Hard CPU Caps and restore full core affinity to every capped process.",
            ["+ Add Rule"] = "Save a permanent per-app CPU Priority, Max Core Affinity, and Eco Mode rule for the specified executable.",
            ["− Remove Selected"] = "Delete the selected permanent per-app CPU rule from your saved rules list.",

            // OSD Layout
            ["All"] = "Load the full OSD preset showing all major CPU, GPU, VRAM, RAM, FPS, and process metrics.",
            ["Default"] = "Load the balanced default multi-line OSD layout.",
            ["Compact"] = "Load a tight, low-footprint OSD layout that takes minimal screen space.",
            ["Minimal"] = "Load an ultra-minimal FPS-focused OSD layout.",
            ["+ Line"] = "Add a new custom row to your OSD overlay.",
            ["Remove"] = "Remove the selected item or line from your OSD overlay.",
            ["+ Add Item"] = "Append the chosen live hardware or network metric to the currently selected OSD line.",
            ["Save Current Layout & Style to Profile"] = "Save your current OSD lines, colors, fonts, and style settings into the active profile.",

            // GPU Tuning
            ["Apply Tuning"] = "Apply your GPU Core/Memory clock offsets, Temp/Power limits, and strict undervolt cap (≤ 975 mV) safely via NVAPI.",
            ["Reset to Defaults"] = "Restore stock GPU clocks, clear any voltage cap, and return GPU fans to automatic control.",
            ["Reset Curve"] = "Reset the custom GPU fan curve nodes back to the safe default curve (30% floor, 100% override ≥ 88°C).",

            // Display & Power
            ["Detect Screens"] = "Re-scan all connected internal laptop panels (WMI) and external monitors (DDC/CI) after plugging or unplugging a display.",
            ["Configure as OLED"] = "Apply rich true-black tone and balanced contrast tuned for OLED displays.",
            ["Enhance Color"] = "Apply a photographic S-curve color vibrancy boost to the selected screen.",
            ["Apply Profile"] = "Apply the selected Display Profile (brightness, contrast, warmth, gamma, RGB, and black floor) to the target screen.",
            ["Save / Update"] = "Save your current screen sliders as a new named Display Profile or update the existing one.",
            ["Delete"] = "Delete the selected custom profile (built-in presets and Default are protected).",
            ["Night 25%"] = "Set target screen brightness immediately to 25% for dark rooms.",
            ["Work 55%"] = "Set target screen brightness immediately to 55% for comfortable office lighting.",
            ["Game 85%"] = "Set target screen brightness immediately to 85% for vivid gameplay.",
            ["Max 100%"] = "Set target screen brightness immediately to 100% maximum brightness.",
            ["Save Current Screen Settings"] = "Persist the current per-screen calibration so it can be restored automatically on Windows startup.",
            ["Reset Screen to Stock"] = "Reset brightness, contrast, warmth, gamma, and RGB color LUTs back to factory neutral stock values.",
            ["Apply Power Plan"] = "Switch Windows immediately to the selected Power Plan.",
            ["Trim Background RAM"] = "Gently trim working sets of idle background apps while skipping critical Windows processes and your active game.",
            ["Trim App RAM"] = "Compact and trim NOX Toolkit's own working memory (GC + LOH compact).",

            // PC Care & SwapGuard
            ["Refresh"] = "Refresh this live list with up-to-date readings from Windows.",
            ["Trim Selected"] = "Trim the physical working set of only the selected process.",
            ["Trim All Idle"] = "Trim all idle non-system background processes and report only those that actually freed ≥ 0.25 MB.",
            ["Cap Selected"] = "Apply the configured Soft Working-Set Cap (or Hard Job Cap if checked) to the selected process.",
            ["Release All Caps"] = "Release all active per-process RAM caps immediately.",
            ["Flush DNS"] = "Clear the Windows DNS resolver cache (ipconfig /flushdns) to fix stale domain lookups.",
            ["Scan"] = "Dry-run scan all selected temp/cache folders and preview exact reclaimable space without deleting anything yet.",
            ["Clean Selected"] = "Safely delete files in the checked cleanup targets (protects junctions/symlinks and active system files).",
            ["Apply Cap"] = "Configure a fixed Windows C:\\pagefile.sys min/max size cap in the registry (requires Admin; reboot to apply).",
            ["System Managed"] = "Reset Windows pagefile.sys back to automatic System Managed sizing (reboot to apply).",
            ["Create Restore Point"] = "Create a Windows System Restore Point so you can safely roll back system changes anytime.",
            ["Toggle On/Off"] = "Enable or disable the selected Windows startup entry (HKCU / HKLM).",
            ["Scan Apps"] = "Scan installed optional Windows Store bloatware apps from the safe list (never touches Store, Defender, or Update).",
            ["Remove Selected"] = "Uninstall the selected optional bloatware package safely for the current user.",

            // Profiles
            ["Activate"] = "Switch immediately to the selected saved profile (OSD layout, GPU tuning, display, and CPU rules).",
            ["Save Current OSD & Tuning to Profile"] = "Save your current OSD layout, GPU tuning, and auto-switch rules into the named profile.",
            ["Open Config & Benchmarks Folder"] = "Open the %AppData%\\NOXtuner folder containing your profiles, network stats, and CSV benchmarks.",
            ["Export Bundle (.json)"] = "Export all profiles, OSD layouts, 9 mode presets, and settings into one portable .json file for backup or another PC.",
            ["Import Bundle (.json)"] = "Import a previously exported NOX Toolkit .json configuration bundle."
        };

        ApplyTooltipsRecursive(this, byContent);
    }

    private static void ApplyTooltipsRecursive(DependencyObject root, Dictionary<string, string> byContent)
    {
        if (root is System.Windows.Controls.Primitives.ButtonBase btn && btn.ToolTip is null)
        {
            string? text = btn.Content?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(text))
            {
                if (byContent.TryGetValue(text, out string? tip))
                {
                    btn.ToolTip = tip;
                }
                else
                {
                    int sep = text.IndexOf("  ", StringComparison.Ordinal);
                    if (sep >= 0 && byContent.TryGetValue(text[(sep + 2)..].Trim(), out string? strippedTip))
                    {
                        btn.ToolTip = strippedTip;
                    }
                }
            }
        }

        foreach (object child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is DependencyObject dep)
            {
                ApplyTooltipsRecursive(dep, byContent);
            }
        }
    }

    private async void OnCheckForUpdatesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            BtnCheckUpdates.IsEnabled = false;
            LblUpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
            LblUpdateStatus.Text = "Checking GitHub Releases...";

            var ver = typeof(MainWindow).Assembly.GetName().Version;
            string current = ver != null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "3.1.0";
            string appDir = AppContext.BaseDirectory;

            var check = await AutoUpdateService.CheckForUpdateAsync(current, appDir);
            LblUpdateStatus.Text = check.Message;

            if (!check.UpdateAvailable || check.SelectedAsset == null)
            {
                LblUpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
                return;
            }

            LblUpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            var dlg = new UpdateDialogWindow(check) { Owner = this };
            dlg.ShowDialog();
        }
        catch (Exception ex)
        {
            LblUpdateStatus.Text = $"Update check error: {ex.Message}";
            LblUpdateStatus.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
        }
        finally
        {
            BtnCheckUpdates.IsEnabled = true;
        }
    }

    private async void OnToolboxDiskScanClick(object sender, RoutedEventArgs e)
    {
        string path = TxtDiskScanPath.Text.Trim();
        if (string.IsNullOrWhiteSpace(path))
        {
            LblDiskScanSummary.Text = "Please enter a valid folder or drive path.";
            return;
        }
        try
        {
            BtnDiskScan.IsEnabled = false;
            LblDiskScanSummary.Text = $"Scanning {path}...";
            var report = await DiskSpaceAnalyzerService.ScanAsync(path, 25);
            if (!IsLoaded) return;
            LblDiskScanSummary.Text = $"Scanned {report.TotalFiles:N0} files ({report.TotalBytes / 1_000_000_000.0:F2} GB) in {report.ElapsedSeconds:F2}s";
            ToolboxDiskListBox.Items.Clear();
            foreach (var f in report.TopFolders)
            {
                ToolboxDiskListBox.Items.Add($"{f.Bytes / 1_000_000.0,8:F1} MB | {f.FileCount,6} files | {f.Path}");
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded) LblDiskScanSummary.Text = $"Scan error: {ex.Message}";
        }
        finally
        {
            if (IsLoaded) BtnDiskScan.IsEnabled = true;
        }
    }

    private async void OnToolboxWingetScanClick(object sender, RoutedEventArgs e)
    {
        try
        {
            BtnWingetScan.IsEnabled = false;
            LblWingetStatus.Text = "Querying winget upgrades...";
            var (ok, items, msg) = await WingetUpdaterService.ListUpgradesAsync();
            if (!IsLoaded) return;
            _wingetCache.Clear();
            _wingetCache.AddRange(items);
            ToolboxWingetListBox.Items.Clear();
            foreach (var it in _wingetCache)
            {
                ToolboxWingetListBox.Items.Add($"{it.Name} ({it.Id})  {it.CurrentVersion} -> {it.AvailableVersion}");
            }
            LblWingetStatus.Text = msg;
            LblWingetStatus.Foreground = (System.Windows.Media.Brush)FindResource(ok ? "GoodBrush" : "WarnBrush");
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                LblWingetStatus.Text = $"Winget scan error: {ex.Message}";
                LblWingetStatus.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            }
        }
        finally
        {
            if (IsLoaded) BtnWingetScan.IsEnabled = true;
        }
    }

    private async void OnToolboxWingetUpgradeClick(object sender, RoutedEventArgs e)
    {
        int idx = ToolboxWingetListBox.SelectedIndex;
        if (idx < 0 || idx >= _wingetCache.Count) return;
        var item = _wingetCache[idx];
        try
        {
            BtnWingetUpgrade.IsEnabled = false;
            LblWingetStatus.Text = $"Upgrading {item.Id}...";
            var (ok, output) = await WingetUpdaterService.UpgradePackageAsync(item.Id);
            if (!IsLoaded) return;
            LblWingetStatus.Text = output;
            LblWingetStatus.Foreground = (System.Windows.Media.Brush)FindResource(ok ? "GoodBrush" : "DangerBrush");
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                LblWingetStatus.Text = $"Winget upgrade error: {ex.Message}";
                LblWingetStatus.Foreground = (System.Windows.Media.Brush)FindResource("DangerBrush");
            }
        }
        finally
        {
            if (IsLoaded) BtnWingetUpgrade.IsEnabled = true;
        }
    }

    private async void OnToolboxAnalyzeBootClick(object sender, RoutedEventArgs e)
    {
        try
        {
            LblBootSummary.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            LblBootSummary.Text = "Reading Windows boot diagnostics...";
            var summary = await Task.Run(BootTimeAnalyzerService.Analyze);
            if (!IsLoaded) return;
            string dur = summary.TotalBootDurationMs > 0 ? $"{summary.TotalBootDurationMs / 1000.0:F1}s" : "N/A";
            LblBootSummary.Text = $"Boot: {dur} ({summary.HealthLabel}) | Enabled Startups: {summary.EnabledStartupCount}";
        }
        catch (Exception ex)
        {
            LblBootSummary.Text = $"Boot analysis error: {ex.Message}";
        }
    }

    private async void OnToolboxScanServicesClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var list = await Task.Run(() => ServiceAndTaskManagerService.ListServices(onlyRunningOrCandidates: true));
            if (!IsLoaded) return;
            _toolboxServicesCache.Clear();
            _toolboxServicesCache.AddRange(list);
            ToolboxServicesListBox.Items.Clear();
            foreach (var s in _toolboxServicesCache)
            {
                string tag = s.IsProtected ? "[CORE]" : (s.IsTelemetryCandidate ? "[OPT ]" : "[SVC ]");
                ToolboxServicesListBox.Items.Add($"{tag} {s.Status,-8} | {s.ServiceName,-24} | {s.DisplayName}");
            }
        }
        catch (Exception ex)
        {
            LblBootSummary.Text = $"Service scan error: {ex.Message}";
        }
    }

    private void OnToolboxStopServiceClick(object sender, RoutedEventArgs e)
    {
        int idx = ToolboxServicesListBox.SelectedIndex;
        if (idx < 0 || idx >= _toolboxServicesCache.Count) return;
        var svc = _toolboxServicesCache[idx];
        var (ok, msg) = ServiceAndTaskManagerService.StopServiceSafe(svc.ServiceName);
        LblBootSummary.Text = msg;
        LblBootSummary.Foreground = (System.Windows.Media.Brush)FindResource(ok ? "GoodBrush" : "WarnBrush");
        if (ok) OnToolboxScanServicesClick(sender, e);
    }

    private async void OnToolboxPinWindowClick(object sender, RoutedEventArgs e)
    {
        try
        {
            LblPickedColor.Text = "Click the target window within 2 seconds...";
            await Task.Delay(2000);
            if (!IsLoaded) return;
            var (ok, topmost) = DailyUtilitiesService.ToggleForegroundAlwaysOnTop();
            LblPickedColor.Text = ok
                ? (topmost ? "Pinned target window Always-on-Top." : "Unpinned target window.")
                : "Could not toggle Always-on-Top on target window.";
        }
        catch (Exception ex)
        {
            LblPickedColor.Text = $"Pin window error: {ex.Message}";
        }
    }

    private async void OnToolboxPickColorClick(object sender, RoutedEventArgs e)
    {
        try
        {
            LblPickedColor.Text = "Hover over any pixel within 2 seconds...";
            await Task.Delay(2000);
            if (!IsLoaded) return;
            var c = DailyUtilitiesService.SampleColorAtCursor();
            if (c == null)
            {
                LblPickedColor.Text = "Could not sample screen pixel.";
                return;
            }
            ColorSwatchBorder.Background = new SolidColorBrush(WpfColor.FromRgb(c.R, c.G, c.B));
            LblPickedColor.Text = $"{c.Hex}  |  {c.Rgb}  |  {c.Hsl}  (copied HEX)";
            try { System.Windows.Clipboard.SetText(c.Hex); } catch { }
        }
        catch (Exception ex)
        {
            LblPickedColor.Text = $"Color picker error: {ex.Message}";
        }
    }

    private void OnToolboxCaptureClipboardClick(object sender, RoutedEventArgs e)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                _clipboardHistory.Add(System.Windows.Clipboard.GetText());
                RefreshToolboxClipboardList();
            }
        }
        catch { }
    }

    private void OnToolboxClearClipboardClick(object sender, RoutedEventArgs e)
    {
        _clipboardHistory.ClearUnpinned();
        RefreshToolboxClipboardList();
    }

    private void OnToolboxClipboardDoubleClick(object sender, MouseButtonEventArgs e)
    {
        int idx = ToolboxClipboardListBox.SelectedIndex;
        if (idx < 0 || idx >= _clipboardHistory.Items.Count) return;
        try { System.Windows.Clipboard.SetText(_clipboardHistory.Items[idx].Text); } catch { }
    }

    private void RefreshToolboxClipboardList()
    {
        ToolboxClipboardListBox.Items.Clear();
        foreach (var item in _clipboardHistory.Items)
        {
            string preview = item.Text.Replace("\r", " ").Replace("\n", " ");
            if (preview.Length > 90) preview = preview[..90] + "...";
            ToolboxClipboardListBox.Items.Add($"{(item.IsPinned ? "[PIN] " : "")}{preview}");
        }
    }

    private void LoadFeatureManagerUi()
    {
        using var _ = SuppressEvents();
        var f = _profiles.Settings.Features ??= new FeatureFlagsConfig();
        ChkFeatureEtwFps.IsChecked = f.EnableEtwFpsMonitor;
        ChkFeaturePerAppNet.IsChecked = f.EnablePerAppNetworkEtw;
        ChkFeatureAutoUpdate.IsChecked = f.EnableAutoUpdateCheckOnStartup;
        ChkFeatureSelfTrim.IsChecked = f.EnableAutoSelfRamTrim;
        RefreshOfflineAvPackLabel();
    }

    private void RefreshOfflineAvPackLabel()
    {
        try
        {
            var status = OfflineSignatureEngine.GetPackStatus();
            if (LblOfflinePackStatus != null)
                LblOfflinePackStatus.Text = status.Summary;
        }
        catch { }
    }

    private void OnFeatureManagerChanged(object sender, RoutedEventArgs e)
    {
        if (IsSuppressed) return;
        var f = _profiles.Settings.Features ??= new FeatureFlagsConfig();
        f.EnableEtwFpsMonitor = ChkFeatureEtwFps.IsChecked == true;
        f.EnablePerAppNetworkEtw = ChkFeaturePerAppNet.IsChecked == true;
        f.EnableAutoUpdateCheckOnStartup = ChkFeatureAutoUpdate.IsChecked == true;
        f.EnableAutoSelfRamTrim = ChkFeatureSelfTrim.IsChecked == true;
        _profiles.Save();

        // Apply Per-App Network ETW toggle live to free/reclaim RAM immediately
        if (f.EnablePerAppNetworkEtw && _profiles.Settings.Network.TrackPerAppInBackground)
        {
            _perAppNetwork.Start();
        }
        else if (!f.EnablePerAppNetworkEtw)
        {
            _perAppNetwork.Pause();
        }

        LblStartupTaskStatus.Text = "Feature Manager settings saved (ETW FPS toggle takes full effect on next restart).";
    }

    private void OnCreateBrandNewProfileClick(object sender, RoutedEventArgs e)
    {
        string template = (ComboNewProfileTemplate.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "stock";
        string requestedName = TxtProfileName.Text.Trim();
        if (string.IsNullOrWhiteSpace(requestedName) || requestedName.Equals("Default", StringComparison.OrdinalIgnoreCase))
        {
            requestedName = template switch
            {
                "gaming" => "Competitive Gaming",
                "silent" => "Silent Battery",
                "work" => "Work Creator",
                _ => "Custom Profile"
            };
        }

        // Ensure unique name so we create a brand-new profile instead of clobbering an existing one
        string finalName = requestedName;
        int suffix = 2;
        while (_profiles.Settings.Profiles.Any(p => p.Name.Equals(finalName, StringComparison.OrdinalIgnoreCase)))
        {
            finalName = $"{requestedName} {suffix++}";
        }

        var profile = new AppProfile
        {
            Name = finalName,
            AutoAttachProcessName = TxtAutoProcess.Text.Trim(),
            Osd = new OsdConfig(),
            Tuning = new GpuTuningConfig()
        };

        switch (template)
        {
            case "gaming":
                profile.Osd.PerformanceMode = OsdPerformanceMode.Balanced;
                profile.System.ApplyCpuCapOnSwitch = true;
                profile.System.TargetCpuCapPercent = 100;
                break;
            case "silent":
                profile.Osd.PerformanceMode = OsdPerformanceMode.Light;
                profile.Osd.ShowFrameTimeGraph = false;
                profile.System.ApplyCpuCapOnSwitch = true;
                profile.System.TargetCpuCapPercent = 50;
                break;
            case "work":
                profile.Osd.PerformanceMode = OsdPerformanceMode.Light;
                profile.System.ApplyCpuCapOnSwitch = true;
                profile.System.TargetCpuCapPercent = 85;
                break;
        }

        _profiles.CreateOrUpdate(profile);
        LoadActiveProfileIntoUi();
        TxtProfileName.Text = finalName;
        LblStartupTaskStatus.Text = $"Created & activated brand-new profile '{finalName}'.";
    }

    private void OnToolboxBrowseScanFileClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Select an Executable or DLL to Scan",
            Filter = "Programs & Libraries (*.exe;*.dll;*.sys)|*.exe;*.dll;*.sys|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtSecurityScanPath.Text = dlg.FileName;
        }
    }

    private async void OnToolboxOfflineScanFileClick(object sender, RoutedEventArgs e)
    {
        string path = TxtSecurityScanPath.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ToolboxSecurityResultBox.Text = "Please enter or browse a valid .exe or .dll file path first.";
            return;
        }
        try
        {
            BtnToolboxOfflineScan.IsEnabled = false;
            ToolboxSecurityResultBox.Text = $"Running offline PE/DLL static analysis on {System.IO.Path.GetFileName(path)}...";
            var report = await Task.Run(() => FileThreatScannerService.AnalyzeFileOffline(path));
            if (!IsLoaded) return;
            ToolboxSecurityResultBox.Text = $"OFFLINE PE/DLL SCAN — {System.IO.Path.GetFileName(path)}\n{report.FormattedSummary}";
        }
        catch (Exception ex)
        {
            if (IsLoaded) ToolboxSecurityResultBox.Text = $"Offline scan error: {ex.Message}";
        }
        finally
        {
            if (IsLoaded) BtnToolboxOfflineScan.IsEnabled = true;
        }
    }

    private async void OnToolboxDefenderScanFileClick(object sender, RoutedEventArgs e)
    {
        string path = TxtSecurityScanPath.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ToolboxSecurityResultBox.Text = "Please enter or browse a valid file path first.";
            return;
        }
        try
        {
            BtnToolboxDefenderScan.IsEnabled = false;
            ToolboxSecurityResultBox.Text = $"Running Windows Defender offline scan on {System.IO.Path.GetFileName(path)}...";
            var res = await FileThreatScannerService.RunWindowsDefenderOfflineScanAsync(path);
            if (!IsLoaded) return;
            ToolboxSecurityResultBox.Text = res.Summary;
        }
        catch (Exception ex)
        {
            if (IsLoaded) ToolboxSecurityResultBox.Text = $"Defender scan error: {ex.Message}";
        }
        finally
        {
            if (IsLoaded) BtnToolboxDefenderScan.IsEnabled = true;
        }
    }

    private async void OnToolboxOnlineHashFileClick(object sender, RoutedEventArgs e)
    {
        string path = TxtSecurityScanPath.Text.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            ToolboxSecurityResultBox.Text = "Please enter or browse a valid file path first.";
            return;
        }
        try
        {
            BtnToolboxOnlineHash.IsEnabled = false;
            ToolboxSecurityResultBox.Text = "Computing SHA-256 and checking MalwareBazaar + VirusTotal (hash-only)...";
            string sha = await Task.Run(() => AutoUpdateService.ComputeFileSha256(path));
            var res = await FileThreatScannerService.QueryMalwareBazaarHashAsync(sha);
            if (!IsLoaded) return;
            ToolboxSecurityResultBox.Text = $"{res.Summary}\nSHA-256: {sha}\nVirusTotal: {res.VirusTotalUrl}";
            try { Process.Start(new ProcessStartInfo(res.VirusTotalUrl) { UseShellExecute = true }); } catch { }
        }
        catch (Exception ex)
        {
            if (IsLoaded) ToolboxSecurityResultBox.Text = $"Online hash check error: {ex.Message}";
        }
        finally
        {
            if (IsLoaded) BtnToolboxOnlineHash.IsEnabled = true;
        }
    }

    private async void OnToolboxUpdateAvPackClick(object sender, RoutedEventArgs e)
    {
        try
        {
            BtnToolboxUpdateAvPack.IsEnabled = false;
            ToolboxSecurityResultBox.Text = "Downloading latest MalwareBazaar SHA-256 threat pack for offline scanning...";
            var (ok, msg, status) = await OfflineSignatureEngine.DownloadLatestSignaturePackAsync();
            if (!IsLoaded) return;
            LblOfflinePackStatus.Text = status.Summary;
            ToolboxSecurityResultBox.Text = msg;
        }
        catch (Exception ex)
        {
            if (IsLoaded) ToolboxSecurityResultBox.Text = $"Pack update error: {ex.Message}";
        }
        finally
        {
            if (IsLoaded) BtnToolboxUpdateAvPack.IsEnabled = true;
        }
    }

    private void OnToolboxImportAvPackClick(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Import Offline YARA Rules (.yar/.yara) or SHA-256 Hash List (.txt)",
            Filter = "YARA Rules & Hash Lists (*.yar;*.yara;*.txt)|*.yar;*.yara;*.txt|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;

        var (_, msg, status) = OfflineSignatureEngine.ImportLocalPackFile(dlg.FileName);
        LblOfflinePackStatus.Text = status.Summary;
        ToolboxSecurityResultBox.Text = msg;
    }

    private async void OnToolboxOcrExtractClick(object sender, RoutedEventArgs e)
    {
        string? tempPng = null;
        try
        {
            BtnToolboxOcrExtract.IsEnabled = false;
            LblPickedColor.Text = "Drag a rectangle over any text on screen (Esc to cancel)...";

            var prevState = WindowState;
            WindowState = WindowState.Minimized;
            await Task.Delay(180);

            var snip = new ScreenSnipWindow();
            bool? ok = snip.ShowDialog();

            WindowState = prevState;
            Activate();

            if (ok != true || snip.SelectedPhysicalRect is not { } rect)
            {
                LblPickedColor.Text = "OCR text extraction canceled.";
                return;
            }

            tempPng = ScreenSnipWindow.CaptureRegionToTempPng(rect);
            LblPickedColor.Text = "Running built-in Windows OCR...";

            var res = await ScreenOcrService.RecognizeImageFileAsync(tempPng);
            if (!IsLoaded) return;

            LblPickedColor.Text = res.StatusMessage;
            if (res.Success && !string.IsNullOrWhiteSpace(res.ExtractedText))
            {
                try { System.Windows.Clipboard.SetText(res.ExtractedText); } catch { }
                _clipboardHistory.Add(res.ExtractedText);
                RefreshToolboxClipboardList();
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded) LblPickedColor.Text = $"OCR error: {ex.Message}";
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempPng))
            {
                try { File.Delete(tempPng); } catch { }
            }
            if (IsLoaded) BtnToolboxOcrExtract.IsEnabled = true;
        }
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        CancelPendingDisplayApply();
        FlushPendingProfileSave();

        if (!_allowClose && _profiles.Settings.MinimizeToTray)
        {
            // Let MainWindow actually close & release all 10 WPF visual trees for ultra-low tray RAM!
            // App.ShutdownMode is OnExplicitShutdown and recreates MainWindow on demand.
            return;
        }

        if (!_allowClose)
        {
            _exitCallback();
        }
    }
}
