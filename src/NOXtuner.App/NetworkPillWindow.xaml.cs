using System.Windows;
using System.Windows.Input;
using NOXtuner.Core.Models;

namespace NOXtuner.App;

public partial class NetworkPillWindow : Window
{
    private readonly Action _onToggleUnits;
    private readonly Action _onOpenNetworkTab;
    private readonly Action _onHideRequested;
    private readonly Action<double, double> _onPositionChanged;
    private bool _allowClose;

    public NetworkPillWindow(
        Action onToggleUnits,
        Action onOpenNetworkTab,
        Action onHideRequested,
        Action<double, double> onPositionChanged)
    {
        InitializeComponent();
        _onToggleUnits = onToggleUnits;
        _onOpenNetworkTab = onOpenNetworkTab;
        _onHideRequested = onHideRequested;
        _onPositionChanged = onPositionChanged;
    }

    public void AllowShutdown() => _allowClose = true;

    public void RestorePosition(double x, double y)
    {
        var wa = SystemParameters.WorkArea;
        if (x >= SystemParameters.VirtualScreenLeft && y >= SystemParameters.VirtualScreenTop &&
            x < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth - 40 &&
            y < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight - 20)
        {
            Left = x;
            Top = y;
        }
        else
        {
            // Default to clean bottom-right corner just above taskbar
            Left = Math.Max(wa.Left + 16, wa.Right - 285);
            Top = Math.Max(wa.Top + 16, wa.Bottom - 44);
        }
    }

    public void UpdateSpeed(NetworkSpeedSnapshot snap, bool useBitsPerSecond)
    {
        PillDownText.Text = NetworkFormatHelper.FormatSpeed(snap.DownloadBytesPerSec, useBitsPerSecond);
        PillUpText.Text = NetworkFormatHelper.FormatSpeed(snap.UploadBytesPerSec, useBitsPerSecond);
        PillTodayText.Text = $"Today {NetworkFormatHelper.FormatBytes(snap.TodayTotalBytes)}";
        PillTodayText.Foreground = (System.Windows.Media.Brush)FindResource(snap.DailyCapExceeded ? "WarnBrush" : "TextMuted");
    }

    private void OnPillMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            try
            {
                DragMove();
                _onPositionChanged(Left, Top);
            }
            catch { }
        }
    }

    private void OnToggleUnitsClick(object sender, RoutedEventArgs e) => _onToggleUnits();

    private void OnOpenNetworkTabClick(object sender, RoutedEventArgs e) => _onOpenNetworkTab();

    private void OnHidePillClick(object sender, RoutedEventArgs e) => _onHideRequested();

    private void OnPillClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            _onHideRequested();
        }
    }
}
