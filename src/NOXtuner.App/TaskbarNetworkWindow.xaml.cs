using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using NOXtuner.App.Interop;
using NOXtuner.Core.Models;
using WpfColor = System.Windows.Media.Color;

namespace NOXtuner.App;

/// <summary>
/// Native Windows 11 / 10 Taskbar Network Monitor widget (TrafficMonitor-style).
/// Docks cleanly left of TrayNotifyWnd, displays live ↑ Up / ↓ Down speed + Total Traffic (Today or Session),
/// adapts to DPI &amp; light/dark taskbar theme, never steals focus, and auto-hides in fullscreen games.
/// </summary>
public partial class TaskbarNetworkWindow : Window
{
    private const double WidthWithTotal = 166.0;
    private const double WidthSpeedOnly = 100.0;

    private static readonly IntPtr HwndTopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint MonitorDefaultToNearest = 2;

    private static readonly SolidColorBrush HoverDarkBrush = CreateFrozen(WpfColor.FromArgb(36, 255, 255, 255));
    private static readonly SolidColorBrush HoverLightBrush = CreateFrozen(WpfColor.FromArgb(26, 0, 0, 0));
    private static readonly SolidColorBrush TransparentHitBrush = CreateFrozen(WpfColor.FromArgb(1, 0, 0, 0));
    private static readonly SolidColorBrush TextDarkThemeBrush = CreateFrozen(WpfColor.FromRgb(242, 244, 248));
    private static readonly SolidColorBrush TextLightThemeBrush = CreateFrozen(WpfColor.FromRgb(20, 24, 31));
    private static readonly SolidColorBrush MutedDarkBrush = CreateFrozen(WpfColor.FromRgb(154, 164, 178));
    private static readonly SolidColorBrush MutedLightBrush = CreateFrozen(WpfColor.FromRgb(82, 92, 108));
    private static readonly SolidColorBrush DividerDarkBrush = CreateFrozen(WpfColor.FromArgb(55, 255, 255, 255));
    private static readonly SolidColorBrush DividerLightBrush = CreateFrozen(WpfColor.FromArgb(45, 0, 0, 0));
    private static readonly SolidColorBrush UpDarkBrush = CreateFrozen(WpfColor.FromRgb(56, 189, 248));
    private static readonly SolidColorBrush UpLightBrush = CreateFrozen(WpfColor.FromRgb(3, 105, 161));
    private static readonly SolidColorBrush DownDarkBrush = CreateFrozen(WpfColor.FromRgb(52, 211, 153));
    private static readonly SolidColorBrush DownLightBrush = CreateFrozen(WpfColor.FromRgb(4, 120, 87));
    private static readonly SolidColorBrush TotalDarkBrush = CreateFrozen(WpfColor.FromRgb(255, 132, 77));
    private static readonly SolidColorBrush TotalLightBrush = CreateFrozen(WpfColor.FromRgb(217, 78, 20));
    private static readonly SolidColorBrush CapWarnBrush = CreateFrozen(WpfColor.FromRgb(248, 113, 113));

    private readonly Action _onToggleUnits;
    private readonly Action _onToggleTotalScope;
    private readonly Action _onToggleShowTotal;
    private readonly Action _onOpenNetworkTab;
    private readonly Action _onHideRequested;
    private readonly DispatcherTimer _dockTimer;

    private bool _allowClose;
    private bool _desiredVisible;
    private bool _showTotal = true;
    private bool _showSessionTotal;
    private bool _isLightTaskbar;
    private DateTime _lastThemeCheckUtc = DateTime.MinValue;

    public TaskbarNetworkWindow(
        Action onToggleUnits,
        Action onToggleTotalScope,
        Action onToggleShowTotal,
        Action onOpenNetworkTab,
        Action onHideRequested)
    {
        InitializeComponent();
        _onToggleUnits = onToggleUnits;
        _onToggleTotalScope = onToggleTotalScope;
        _onToggleShowTotal = onToggleShowTotal;
        _onOpenNetworkTab = onOpenNetworkTab;
        _onHideRequested = onHideRequested;

        SourceInitialized += (_, _) =>
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd != IntPtr.Zero)
            {
                Win32Interop.SetToolWindowNoActivate(hwnd);
            }
            ApplyTaskbarThemeColors();
            SyncTaskbarDock();
        };

        DpiChanged += (_, _) => SyncTaskbarDock();

        _dockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _dockTimer.Tick += (_, _) =>
        {
            if (_desiredVisible)
            {
                SyncTaskbarDock();
            }
        };
    }

    public void AllowShutdown()
    {
        _allowClose = true;
        _dockTimer.Stop();
    }

    public void ApplyDisplayOptions(bool showTotal, bool showSession)
    {
        bool widthChanged = _showTotal != showTotal;
        _showTotal = showTotal;
        _showSessionTotal = showSession;

        TotalDivider.Visibility = showTotal ? Visibility.Visible : Visibility.Collapsed;
        TotalPanel.Visibility = showTotal ? Visibility.Visible : Visibility.Collapsed;
        TotalLabelText.Text = showSession ? "SESSION" : "TODAY";
        Width = showTotal ? WidthWithTotal : WidthSpeedOnly;

        if (widthChanged && _desiredVisible)
        {
            SyncTaskbarDock();
        }
    }

    public void SetDesiredVisible(bool visible)
    {
        _desiredVisible = visible;
        if (visible)
        {
            if (!_dockTimer.IsEnabled) _dockTimer.Start();
            SyncTaskbarDock();
        }
        else
        {
            _dockTimer.Stop();
            if (IsVisible) Hide();
        }
    }

    public void UpdateSpeed(NetworkSpeedSnapshot snap, bool useBitsPerSecond)
    {
        if (!_desiredVisible) return;

        SpeedUpText.Text = NetworkFormatHelper.FormatSpeed(snap.UploadBytesPerSec, useBitsPerSecond);
        SpeedDownText.Text = NetworkFormatHelper.FormatSpeed(snap.DownloadBytesPerSec, useBitsPerSecond);

        if (_showTotal)
        {
            long totalBytes = _showSessionTotal ? snap.SessionTotalBytes : snap.TodayTotalBytes;
            TotalLabelText.Text = _showSessionTotal ? "SESSION" : "TODAY";
            TotalValueText.Text = NetworkFormatHelper.FormatBytes(totalBytes);
            TotalValueText.Foreground = snap.DailyCapExceeded && !_showSessionTotal
                ? CapWarnBrush
                : (_isLightTaskbar ? TotalLightBrush : TotalDarkBrush);
        }

        RootBorder.ToolTip =
            $"NOX Network Monitor ({snap.AdapterName})\n" +
            $"Download: {NetworkFormatHelper.FormatSpeed(snap.DownloadBytesPerSec, useBitsPerSecond)}  (Peak: {NetworkFormatHelper.FormatSpeed(snap.PeakDownloadBytesPerSec, useBitsPerSecond)})\n" +
            $"Upload:   {NetworkFormatHelper.FormatSpeed(snap.UploadBytesPerSec, useBitsPerSecond)}  (Peak: {NetworkFormatHelper.FormatSpeed(snap.PeakUploadBytesPerSec, useBitsPerSecond)})\n" +
            $"Session:  {NetworkFormatHelper.FormatBytes(snap.SessionTotalBytes)}  (↓{NetworkFormatHelper.FormatBytes(snap.SessionDownloadBytes)} / ↑{NetworkFormatHelper.FormatBytes(snap.SessionUploadBytes)})\n" +
            $"Today:    {NetworkFormatHelper.FormatBytes(snap.TodayTotalBytes)}  (↓{NetworkFormatHelper.FormatBytes(snap.TodayDownloadBytes)} / ↑{NetworkFormatHelper.FormatBytes(snap.TodayUploadBytes)})\n" +
            $"Month:    {NetworkFormatHelper.FormatBytes(snap.MonthTotalBytes)}\n" +
            "Click to open Network tab • Right-click for options";
    }

    private void SyncTaskbarDock()
    {
        if (!_desiredVisible || _allowClose) return;

        if ((DateTime.UtcNow - _lastThemeCheckUtc).TotalSeconds >= 10.0)
        {
            _lastThemeCheckUtc = DateTime.UtcNow;
            ApplyTaskbarThemeColors();
        }

        IntPtr hTaskbar = FindWindow("Shell_TrayWnd", null);
        if (hTaskbar == IntPtr.Zero || !GetWindowRect(hTaskbar, out Rect tbRect) || IsFullscreenCoveringTaskbar(hTaskbar))
        {
            if (IsVisible) Hide();
            return;
        }

        IntPtr hTray = FindWindowEx(hTaskbar, IntPtr.Zero, "TrayNotifyWnd", null);
        Rect trayRect = default;
        if (hTray != IntPtr.Zero)
        {
            _ = GetWindowRect(hTray, out trayRect);
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        var (visible, leftDip, topDip) = NetworkFormatHelper.ComputeTaskbarWidgetPlacement(
            tbRect.Left, tbRect.Top, tbRect.Right, tbRect.Bottom,
            trayRect.Left, trayRect.Top, trayRect.Right, trayRect.Bottom,
            dpi.DpiScaleX, dpi.DpiScaleY,
            Width, Height);

        if (!visible)
        {
            if (IsVisible) Hide();
            return;
        }

        if (Math.Abs(Left - leftDip) > 0.5) Left = leftDip;
        if (Math.Abs(Top - topDip) > 0.5) Top = topDip;

        if (!IsVisible)
        {
            Show();
        }

        IntPtr hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _ = SetWindowPos(hwnd, HwndTopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate | SwpShowWindow);
        }
    }

    private void ApplyTaskbarThemeColors()
    {
        bool light = false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int v)
            {
                light = v == 1;
            }
        }
        catch { }

        _isLightTaskbar = light;
        SpeedUpText.Foreground = light ? TextLightThemeBrush : TextDarkThemeBrush;
        SpeedDownText.Foreground = light ? TextLightThemeBrush : TextDarkThemeBrush;
        ArrowUpText.Foreground = light ? UpLightBrush : UpDarkBrush;
        ArrowDownText.Foreground = light ? DownLightBrush : DownDarkBrush;
        TotalLabelText.Foreground = light ? MutedLightBrush : MutedDarkBrush;
        TotalDivider.Background = light ? DividerLightBrush : DividerDarkBrush;
        TotalValueText.Foreground = light ? TotalLightBrush : TotalDarkBrush;
    }

    private bool IsFullscreenCoveringTaskbar(IntPtr hTaskbar)
    {
        try
        {
            IntPtr fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == hTaskbar) return false;
            IntPtr selfHwnd = new WindowInteropHelper(this).Handle;
            if (fg == selfHwnd) return false;

            var cls = new System.Text.StringBuilder(64);
            _ = GetClassName(fg, cls, cls.Capacity);
            string className = cls.ToString();
            if (className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            {
                return false;
            }

            if (!GetWindowRect(fg, out Rect fgRect)) return false;

            IntPtr hMonTaskbar = MonitorFromWindow(hTaskbar, MonitorDefaultToNearest);
            IntPtr hMonFg = MonitorFromWindow(fg, MonitorDefaultToNearest);
            if (hMonTaskbar == IntPtr.Zero || hMonFg != hMonTaskbar) return false;

            var mi = new MonitorInfo { cbSize = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfo(hMonTaskbar, ref mi)) return false;

            return fgRect.Left <= mi.rcMonitor.Left + 2 &&
                   fgRect.Top <= mi.rcMonitor.Top + 2 &&
                   fgRect.Right >= mi.rcMonitor.Right - 2 &&
                   fgRect.Bottom >= mi.rcMonitor.Bottom - 2;
        }
        catch
        {
            return false;
        }
    }

    private static SolidColorBrush CreateFrozen(WpfColor c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void OnTaskbarWidgetClick(object sender, MouseButtonEventArgs e) => _onOpenNetworkTab();

    private void OnWidgetMouseEnter(object sender, System.Windows.Input.MouseEventArgs e) =>
        RootBorder.Background = _isLightTaskbar ? HoverLightBrush : HoverDarkBrush;

    private void OnWidgetMouseLeave(object sender, System.Windows.Input.MouseEventArgs e) =>
        RootBorder.Background = TransparentHitBrush;

    private void OnToggleUnitsClick(object sender, RoutedEventArgs e) => _onToggleUnits();

    private void OnToggleTotalScopeClick(object sender, RoutedEventArgs e) => _onToggleTotalScope();

    private void OnToggleShowTotalClick(object sender, RoutedEventArgs e) => _onToggleShowTotal();

    private void OnOpenNetworkTabClick(object sender, RoutedEventArgs e) => _onOpenNetworkTab();

    private void OnHideClick(object sender, RoutedEventArgs e) => _onHideRequested();

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            _onHideRequested();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo lpmi);
}
