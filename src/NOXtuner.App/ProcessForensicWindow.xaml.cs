using System.Windows;
using System.Windows.Interop;
using NOXtuner.App.Interop;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services.Diagnostics;
using NOXtuner.Core.Services.PcCare;

namespace NOXtuner.App;

public partial class ProcessForensicWindow : Window
{
    private readonly Func<PerAppTrafficRow?> _getLatestRow;
    private readonly ProcessOriginResolver _resolver;
    private readonly NetworkAppActionsService _actions;
    private readonly Func<double> _getTotalDownBps;
    private readonly Action _onActionCompleted;
    private PerAppTrafficRow _currentRow;
    private bool _closed;

    public ProcessForensicWindow(
        PerAppTrafficRow initialRow,
        Func<PerAppTrafficRow?> getLatestRow,
        ProcessOriginResolver resolver,
        NetworkAppActionsService actions,
        Func<double> getTotalDownBps,
        Action onActionCompleted)
    {
        InitializeComponent();

        _currentRow = initialRow;
        _getLatestRow = getLatestRow;
        _resolver = resolver;
        _actions = actions;
        _getTotalDownBps = getTotalDownBps;
        _onActionCompleted = onActionCompleted;

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Interop.EnableDarkTitleBar(hwnd);
        };
        Closed += (_, _) => _closed = true;

        UpdateButtonsForRow(_currentRow);
        RefreshReportAsync();
    }

    private void UpdateButtonsForRow(PerAppTrafficRow row)
    {
        TitleAppText.Text = row.DisplayName;
        BtnBlockNet.Content = _actions.IsRowFirewallBlocked(row.ExecutablePath, row.HostedServiceName)
            ? "Unblock Net"
            : "Block Net";
        BtnStopOrEnd.Content = !string.IsNullOrWhiteSpace(row.HostedServiceName)
            ? "Stop Service"
            : "End Task";
    }

    private void RefreshReportAsync()
    {
        var latest = _getLatestRow();
        if (latest != null) _currentRow = latest;
        UpdateButtonsForRow(_currentRow);

        var rowSnapshot = _currentRow;
        double downBps = _getTotalDownBps();
        ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextMuted");
        ActionStatusText.Text = $"Inspecting {rowSnapshot.DisplayName} (Authenticode, Active Downloads, DNS, I/O)...";

        Task.Run(() => ProcessActivityInspector.BuildForensicReportAsync(rowSnapshot, _resolver, downBps)).ContinueWith(t =>
        {
            if (_closed) return;
            if (t.IsFaulted)
            {
                ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
                ActionStatusText.Text = $"Inspection failed: {t.Exception?.GetBaseException().Message}";
                return;
            }

            var report = t.Result;
            ReportTextBox.Text = report.FormattedReport;
            ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            ActionStatusText.Text = "Report ready — highlight any text to copy, or click 'Copy Full Report'.";
            FooterTimestampText.Text = $"Captured {DateTime.Now:yyyy-MM-dd HH:mm:ss}  •  Signature: {report.Metrics.SignatureSummary}";
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshReportAsync();

    private void OnCopyReportClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ReportTextBox.Text)) return;
        try
        {
            System.Windows.Clipboard.SetText(ReportTextBox.Text);
            ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("GoodBrush");
            ActionStatusText.Text = "Copied full forensic report to clipboard.";
        }
        catch (Exception ex)
        {
            ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource("WarnBrush");
            ActionStatusText.Text = $"Clipboard error: {ex.Message}";
        }
    }

    private void OnCutNetClick(object sender, RoutedEventArgs e)
    {
        int[] pids = [.. _currentRow.ActivePids];
        string name = _currentRow.DisplayName;
        ActionStatusText.Text = $"Forcibly disconnecting TCP sockets for {name}...";
        Task.Run(() => NetworkAppActionsService.ForceDisconnectNetworkConnections(pids, name)).ContinueWith(t =>
        {
            if (_closed || t.IsFaulted) return;
            ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(t.Result.Success ? "GoodBrush" : "WarnBrush");
            ActionStatusText.Text = t.Result.Message;
            _onActionCompleted();
            RefreshReportAsync();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnBlockNetClick(object sender, RoutedEventArgs e)
    {
        var row = _currentRow;
        int[] pids = [.. row.ActivePids];
        ActionStatusText.Text = $"Updating Windows Firewall rule for {row.DisplayName}...";
        Task.Run(() => _actions.ToggleFirewallBlockForRow(row.ExecutablePath, row.HostedServiceName, row.DisplayName, pids)).ContinueWith(t =>
        {
            if (_closed || t.IsFaulted) return;
            ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(t.Result.Success ? "GoodBrush" : "WarnBrush");
            ActionStatusText.Text = t.Result.Message;
            _onActionCompleted();
            UpdateButtonsForRow(_currentRow);
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    private void OnStopOrEndClick(object sender, RoutedEventArgs e)
    {
        var row = _currentRow;
        if (!string.IsNullOrWhiteSpace(row.HostedServiceName))
        {
            string svc = row.HostedServiceName;
            ActionStatusText.Text = $"Stopping Windows Service '{svc}'...";
            Task.Run(() => NetworkAppActionsService.StopWindowsServiceSafe(svc)).ContinueWith(t =>
            {
                if (_closed || t.IsFaulted) return;
                ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(t.Result.Success ? "GoodBrush" : "WarnBrush");
                ActionStatusText.Text = t.Result.Message;
                _onActionCompleted();
            }, TaskScheduler.FromCurrentSynchronizationContext());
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
        ActionStatusText.Foreground = (System.Windows.Media.Brush)FindResource(ended > 0 ? "GoodBrush" : "WarnBrush");
        ActionStatusText.Text = ended > 0 ? $"Ended {ended} process(es) for {row.DisplayName}." : lastMsg;
        _onActionCompleted();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
