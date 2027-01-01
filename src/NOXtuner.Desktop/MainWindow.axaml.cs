using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NOXtuner.CrossPlatform.Models;
using NOXtuner.CrossPlatform.Services;

namespace NOXtuner.Desktop;

public partial class MainWindow : Window
{
    private readonly SystemPlatformProvider _platform = new();
    private readonly CrossPlatformNetworkTracker _netTracker = new();
    private readonly DispatcherTimer _timer;
    private readonly List<CrossPlatformProcessItem> _procCache = [];
    private readonly List<CrossPlatformPeriodBucket> _periodCache = [];
    private readonly List<CrossPlatformConnection> _connCache = [];
    private CrossPlatformPeriodMode _periodMode = CrossPlatformPeriodMode.Hourly;
    private bool _sortBySwap;

    public MainWindow()
    {
        InitializeComponent();
        OsBadgeText.Text = SystemPlatformProvider.GetOsDisplayName();
        BackendSummaryText.Text = CrossPlatformSystemControls.GetBackendCapabilitiesSummary();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => TickSample();
        _timer.Start();

        Closed += (_, _) =>
        {
            _timer.Stop();
            _netTracker.Dispose();
        };

        TickSample();
        RefreshProcesses();
        RefreshPeriodHistory();
        RefreshConnections();
    }

    private void TickSample()
    {
        Task.Run(() => (_platform.SampleTelemetry(), _netTracker.Sample(_platform))).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var (tel, net) = t.Result;

            Dispatcher.UIThread.Post(() =>
            {
                CpuUsageText.Text = $"{tel.CpuUsagePercent:F1}%";
                CpuDetailText.Text = tel.CpuTempCelsius.HasValue
                    ? $"Temp: {tel.CpuTempCelsius.Value:F0} °C  |  {tel.LogicalCores} threads"
                    : $"Threads: {tel.LogicalCores}";
                CpuNameText.Text = tel.CpuName;

                RamUsageText.Text = $"{tel.UsedRamGb:F1} / {tel.TotalRamGb:F1} GB ({tel.RamUsagePercent:F0}%)";
                SwapDetailText.Text = tel.TotalSwapGb > 0
                    ? $"Swap: {tel.UsedSwapGb:F1} / {tel.TotalSwapGb:F1} GB"
                    : "Swap: System Managed";
                TcpConnText.Text = $"Active TCP Connections: {tel.ActiveTcpConnections}";

                GpuTempText.Text = tel.GpuTempCelsius.HasValue ? $"{tel.GpuTempCelsius.Value:F0} °C" : "-- °C";
                GpuDetailText.Text = tel.GpuVramTotalMb.HasValue
                    ? $"Usage: {tel.GpuUsagePercent ?? 0:F0}%  |  VRAM: {tel.GpuVramUsedMb ?? 0:F0}/{tel.GpuVramTotalMb:F0} MB"
                    : "Usage: --%  |  VRAM: --";
                GpuNameText.Text = tel.GpuName;

                string dn = SiFormatHelper.FormatSpeed(net.DownloadBytesPerSec);
                string up = SiFormatHelper.FormatSpeed(net.UploadBytesPerSec);
                DashNetSummaryText.Text = $"↓ {dn}   ↑ {up}   |   Today: {SiFormatHelper.FormatBytes(net.TodayTotalBytes)}   |   All-Time: {SiFormatHelper.FormatBytes(net.AllTimeTotalBytes)}";

                NetDownText.Text = dn;
                NetPeakDownText.Text = $"Peak: {SiFormatHelper.FormatSpeed(net.PeakDownloadBytesPerSec)}";
                NetUpText.Text = up;
                NetPeakUpText.Text = $"Peak: {SiFormatHelper.FormatSpeed(net.PeakUploadBytesPerSec)}";
                NetTodayText.Text = SiFormatHelper.FormatBytes(net.TodayTotalBytes);
                NetSessionText.Text = $"Session: {SiFormatHelper.FormatBytes(net.SessionTotalBytes)}";
                NetMonthText.Text = SiFormatHelper.FormatBytes(net.MonthTotalBytes);
                NetAllTimeText.Text = $"All-Time: {SiFormatHelper.FormatBytes(net.AllTimeTotalBytes)}";
            });
        });
    }

    private void RefreshProcesses()
    {
        var list = SystemPlatformProvider.GetTopProcesses(30, _sortBySwap);
        _procCache.Clear();
        _procCache.AddRange(list);
        ProcessListBox.ItemsSource = list
            .Select(p => $"{p.WorkingSetMb,7:F1} MB  |  Swap {p.EstimatedSwapMb,6:F1} MB  |  {p.Name} (PID {p.Pid})")
            .ToList();
    }

    private void RefreshPeriodHistory()
    {
        var rows = _netTracker.GetPeriodHistory(_periodMode);
        _periodCache.Clear();
        _periodCache.AddRange(rows);
        PeriodHistoryListBox.ItemsSource = rows
            .Select(r => $"{r.DisplayLabel,-30}  ↓ {SiFormatHelper.FormatBytes(r.DownloadBytes),10}  ↑ {SiFormatHelper.FormatBytes(r.UploadBytes),10}  Total {SiFormatHelper.FormatBytes(r.TotalBytes),10}  Conns: {r.ConnectionCount,5:N0}")
            .ToList();
    }

    private void OnRefreshClick(object? sender, RoutedEventArgs e)
    {
        TickSample();
        RefreshProcesses();
        RefreshPeriodHistory();
        RefreshConnections();
    }

    private void OnPeriodModeClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<CrossPlatformPeriodMode>(tag, out var mode))
        {
            _periodMode = mode;
            RefreshPeriodHistory();
        }
    }

    private void OnPeriodSelected(object? sender, SelectionChangedEventArgs e)
    {
        int idx = PeriodHistoryListBox.SelectedIndex;
        if (idx < 0 || idx >= _periodCache.Count) return;
        var r = _periodCache[idx];
        SelectedPeriodSummaryText.Text =
            $"Selected [{_periodMode}]: {r.DisplayLabel}  |  Total: {SiFormatHelper.FormatBytes(r.TotalBytes)} (↓ {SiFormatHelper.FormatBytes(r.DownloadBytes)} / ↑ {SiFormatHelper.FormatBytes(r.UploadBytes)})  •  Peak Conns: {r.ConnectionCount:N0}";
    }

    private void OnResetSessionClick(object? sender, RoutedEventArgs e)
    {
        _netTracker.ResetSession();
        TickSample();
    }

    private void OnToggleSortClick(object? sender, RoutedEventArgs e)
    {
        _sortBySwap = !_sortBySwap;
        BtnSortToggle.Content = _sortBySwap ? "Sort: Swap" : "Sort: RAM";
        RefreshProcesses();
    }

    private void OnRefreshProcessesClick(object? sender, RoutedEventArgs e) => RefreshProcesses();

    private void OnEndSelectedProcessClick(object? sender, RoutedEventArgs e)
    {
        int idx = ProcessListBox.SelectedIndex;
        if (idx < 0 || idx >= _procCache.Count) return;
        var p = _procCache[idx];
        var res = SystemPlatformProvider.SafeEndProcess(p.Pid, p.Name);
        ProcessStatusText.Text = res.Message;
        RefreshProcesses();
    }

    private void RefreshConnections()
    {
        Task.Run(() => CrossPlatformSystemControls.GetActiveConnections(50)).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var rows = t.Result;
            Dispatcher.UIThread.Post(() =>
            {
                _connCache.Clear();
                _connCache.AddRange(rows);
                ConnectionsListBox.ItemsSource = rows
                    .Select(c => $"{c.Protocol,-4} | {c.State,-11} | {c.ProcessInfo,-20} | {c.LocalEndpoint} -> {c.RemoteEndpoint}")
                    .ToList();
                FirewallStatusText.Text = $"Loaded {rows.Count} active connections.";
            });
        });
    }

    private void OnRefreshConnectionsClick(object? sender, RoutedEventArgs e) => RefreshConnections();

    private void OnConnectionSelected(object? sender, SelectionChangedEventArgs e)
    {
        int idx = ConnectionsListBox.SelectedIndex;
        if (idx < 0 || idx >= _connCache.Count) return;
        string? ip = CrossPlatformSystemControls.ExtractIpAddress(_connCache[idx].RemoteEndpoint);
        if (!string.IsNullOrEmpty(ip))
        {
            BlockIpTextBox.Text = ip;
        }
    }

    private void OnBlockIpClick(object? sender, RoutedEventArgs e)
    {
        string ip = BlockIpTextBox.Text ?? string.Empty;
        Task.Run(() => CrossPlatformSystemControls.ExecuteBlockIp(ip)).ContinueWith(t =>
        {
            if (t.IsFaulted) return;
            var res = t.Result;
            Dispatcher.UIThread.Post(() => FirewallStatusText.Text = res.Message);
        });
    }

    private void OnBrightnessPresetClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && int.TryParse(tag, out int pct))
        {
            Task.Run(() => CrossPlatformSystemControls.ExecuteBrightness(pct)).ContinueWith(t =>
            {
                if (t.IsFaulted) return;
                var res = t.Result;
                Dispatcher.UIThread.Post(() => DisplayStatusText.Text = res.Message);
            });
        }
    }
}
