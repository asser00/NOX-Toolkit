using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using NOXtuner.App.Interop;
using NOXtuner.Core.Models;
using NOXtuner.Core.Services;
using WpfBrush = System.Windows.Media.Brush;
using WpfColor = System.Windows.Media.Color;
using WpfColorConverter = System.Windows.Media.ColorConverter;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfPoint = System.Windows.Point;
using WpfTextBlock = System.Windows.Controls.TextBlock;

namespace NOXtuner.App;

public partial class OverlayWindow : Window
{
    private const int MaxPooledRows = 16;
    private static readonly DropShadowEffect SharedShadow = CreateFrozenShadow();
    private static readonly PointCollection EmptyPoints = CreateFrozenEmptyPoints();

    private readonly WpfTextBlock[] _rowPool = new WpfTextBlock[MaxPooledRows];
    private readonly Dictionary<string, WpfBrush> _brushCache = new(StringComparer.OrdinalIgnoreCase);

    private OsdConfig _config = new();
    private bool _unlocked;
    private bool _allowClose;
    private IntPtr _hwnd;

    public event Action<double, double>? CustomPositionChanged;

    public OverlayWindow()
    {
        InitializeComponent();

        // Pre-allocate reusable TextBlocks once — zero per-tick WPF object allocation
        for (int i = 0; i < MaxPooledRows; i++)
        {
            var tb = new WpfTextBlock
            {
                Visibility = Visibility.Collapsed
            };
            _rowPool[i] = tb;
            DynamicLinesStack.Children.Add(tb);
        }

        SourceInitialized += (_, _) =>
        {
            _hwnd = new WindowInteropHelper(this).Handle;
            ApplyWindowStyle();
            PositionOverlay();
        };
        SizeChanged += (_, _) =>
        {
            if (_config.Anchor != OsdAnchor.Custom && !_unlocked)
            {
                PositionOverlay();
            }
        };
        DpiChanged += (_, _) => PositionOverlay();
        Closing += (_, e) =>
        {
            if (!_allowClose)
            {
                e.Cancel = true;
                Hide();
            }
        };
    }

    public void AllowShutdown() => _allowClose = true;

    public void ApplyConfig(OsdConfig config, bool unlocked)
    {
        _config = config.Clone();
        _unlocked = unlocked;

        var bgBase = ParseColor(_config.BackgroundColorHex, WpfColor.FromRgb(11, 13, 18));
        byte alpha = (byte)Math.Clamp(Math.Round(_config.BackgroundOpacity * 255), 0, 255);
        RootBorder.Background = Freeze(new SolidColorBrush(WpfColor.FromArgb(alpha, bgBase.R, bgBase.G, bgBase.B)));

        double pad = Math.Clamp(_config.PaddingSize, 2, 18);
        RootBorder.Padding = new Thickness(pad, Math.Max(2, pad - 2), pad, Math.Max(2, pad - 2));
        RootBorder.CornerRadius = new CornerRadius(Math.Clamp(_config.CornerRadius, 0, 14));

        var accent = GetCachedBrush(_config.AccentColorHex, WpfColor.FromRgb(255, 107, 43));

        if (unlocked)
        {
            RootBorder.BorderBrush = accent;
            RootBorder.BorderThickness = new Thickness(1.5);
        }
        else if (_config.ShowBorder)
        {
            RootBorder.BorderBrush = Freeze(new SolidColorBrush(WpfColor.FromArgb(0x38, 0xFF, 0xFF, 0xFF)));
            RootBorder.BorderThickness = new Thickness(1);
        }
        else
        {
            RootBorder.BorderThickness = new Thickness(0);
        }

        DragHintText.Visibility = unlocked ? Visibility.Visible : Visibility.Collapsed;

        var fontFamily = new WpfFontFamily(string.IsNullOrWhiteSpace(_config.FontFamilyName) ? "Consolas" : _config.FontFamilyName);
        var fontWeight = ParseFontWeight(_config.FontWeightName);
        double fontSize = Math.Clamp(_config.FontSize, 9, 26);
        double spacing = Math.Clamp(_config.LineSpacing, 0, 8);
        Effect? shadow = _config.EnableTextShadow ? SharedShadow : null;

        foreach (var tb in _rowPool)
        {
            tb.FontFamily = fontFamily;
            tb.FontWeight = fontWeight;
            tb.FontSize = fontSize;
            tb.Margin = new Thickness(0, 0, 0, spacing);
            tb.Effect = shadow;
        }

        FrameTimePolyline.Stroke = accent;
        GraphCanvas.Width = Math.Clamp(_config.GraphWidth, 90, 360);
        GraphCanvas.Height = Math.Clamp(_config.GraphHeight, 14, 70);
        GraphCanvas.Margin = new Thickness(0, spacing + 1, 0, 1);
        GraphCanvas.Visibility = _config.ShowFrameTimeGraph ? Visibility.Visible : Visibility.Collapsed;

        ApplyWindowStyle();
        PositionOverlay();

        if (_config.OverlayVisible)
        {
            if (!IsVisible) Show();
        }
        else
        {
            if (IsVisible) Hide();
        }
    }

    public void UpdateTelemetry(TelemetrySnapshot snapshot)
    {
        var rows = OsdFormatter.FormatRenderedRows(snapshot, _config);
        int count = Math.Min(rows.Count, MaxPooledRows);

        for (int i = 0; i < count; i++)
        {
            var tb = _rowPool[i];
            var row = rows[i];

            if (tb.Text != row.Text)
            {
                tb.Text = row.Text;
            }

            var brush = GetCachedBrush(row.ColorHex, WpfColor.FromRgb(255, 255, 255));
            if (!ReferenceEquals(tb.Foreground, brush))
            {
                tb.Foreground = brush;
            }

            if (tb.Visibility != Visibility.Visible)
            {
                tb.Visibility = Visibility.Visible;
            }
        }

        for (int i = count; i < MaxPooledRows; i++)
        {
            if (_rowPool[i].Visibility != Visibility.Collapsed)
            {
                _rowPool[i].Visibility = Visibility.Collapsed;
            }
        }

        var graphVis = _config.ShowFrameTimeGraph ? Visibility.Visible : Visibility.Collapsed;
        if (GraphCanvas.Visibility != graphVis)
        {
            GraphCanvas.Visibility = graphVis;
        }

        if (_config.ShowFrameTimeGraph)
        {
            UpdateFrameTimeGraph(snapshot.Frame.RecentFrameTimesMs);
        }
    }

    public void PositionOverlay()
    {
        var workArea = SystemParameters.WorkArea;
        const double margin = 14;

        double w = ActualWidth > 0 ? ActualWidth : 240;
        double h = ActualHeight > 0 ? ActualHeight : 110;

        if (_config.LayoutMode == OsdLayoutMode.HorizontalBar && _config.Anchor != OsdAnchor.Custom)
        {
            Left = workArea.Left + Math.Max(0, (workArea.Width - w) / 2);
            Top = _config.Anchor is OsdAnchor.BottomLeft or OsdAnchor.BottomRight
                ? workArea.Bottom - h - 6
                : workArea.Top + 6;
            return;
        }

        switch (_config.Anchor)
        {
            case OsdAnchor.TopLeft:
                Left = workArea.Left + margin;
                Top = workArea.Top + margin;
                break;
            case OsdAnchor.TopRight:
                Left = workArea.Right - w - margin;
                Top = workArea.Top + margin;
                break;
            case OsdAnchor.BottomLeft:
                Left = workArea.Left + margin;
                Top = workArea.Bottom - h - margin;
                break;
            case OsdAnchor.BottomRight:
                Left = workArea.Right - w - margin;
                Top = workArea.Bottom - h - margin;
                break;
            case OsdAnchor.Custom:
                // Clamp against full Virtual Screen in this window's DPI coordinates so mixed-DPI multi-monitor setups persist cleanly
                var dpi = VisualTreeHelper.GetDpi(this);
                double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
                double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;
                var vsPx = System.Windows.Forms.SystemInformation.VirtualScreen;
                double vLeft = vsPx.Left / scaleX;
                double vTop = vsPx.Top / scaleY;
                double vRight = vsPx.Right / scaleX;
                double vBottom = vsPx.Bottom / scaleY;
                Left = Math.Clamp(_config.CustomX, vLeft, Math.Max(vLeft, vRight - 60));
                Top = Math.Clamp(_config.CustomY, vTop, Math.Max(vTop, vBottom - 40));
                break;
        }
    }

    private void ApplyWindowStyle()
    {
        if (_hwnd != IntPtr.Zero)
        {
            Win32Interop.SetClickThrough(_hwnd, _config.ClickThrough && !_unlocked);
        }
    }

    private void UpdateFrameTimeGraph(double[] samples)
    {
        if (samples == null || samples.Length < 2)
        {
            if (!ReferenceEquals(FrameTimePolyline.Points, EmptyPoints))
            {
                FrameTimePolyline.Points = EmptyPoints;
            }
            return;
        }

        double maxMs = Math.Max(33.3, samples.Max() * 1.15);
        double width = GraphCanvas.Width;
        double height = GraphCanvas.Height - 2;
        double stepX = width / Math.Max(1, samples.Length - 1);

        var points = new PointCollection(samples.Length);
        for (int i = 0; i < samples.Length; i++)
        {
            double x = i * stepX;
            double norm = Math.Clamp(samples[i] / maxMs, 0.0, 1.0);
            double y = height - (norm * height) + 1;
            points.Add(new WpfPoint(x, y));
        }

        points.Freeze();
        FrameTimePolyline.Points = points;
    }

    private void OnOverlayMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!_unlocked) return;

        try
        {
            DragMove();
            _config.Anchor = OsdAnchor.Custom;
            _config.CustomX = Left;
            _config.CustomY = Top;
            CustomPositionChanged?.Invoke(Left, Top);
        }
        catch
        {
            // Ignore interrupted drag
        }
    }

    private WpfBrush GetCachedBrush(string? hex, WpfColor fallback)
    {
        string key = string.IsNullOrWhiteSpace(hex) ? fallback.ToString() : hex.Trim();
        if (_brushCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var brush = Freeze(new SolidColorBrush(ParseColor(hex, fallback)));
        if (_brushCache.Count < 64)
        {
            _brushCache[key] = brush;
        }
        return brush;
    }

    private static FontWeight ParseFontWeight(string? weight) => weight switch
    {
        "Normal" => FontWeights.Normal,
        "SemiBold" => FontWeights.SemiBold,
        "Bold" => FontWeights.Bold,
        "ExtraBold" => FontWeights.ExtraBold,
        "Black" => FontWeights.Black,
        _ => FontWeights.Bold
    };

    private static WpfColor ParseColor(string? hex, WpfColor fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                var obj = WpfColorConverter.ConvertFromString(hex);
                if (obj is WpfColor c)
                {
                    return c;
                }
            }
        }
        catch { }
        return fallback;
    }

    private static WpfBrush Freeze(SolidColorBrush brush)
    {
        brush.Freeze();
        return brush;
    }

    private static PointCollection CreateFrozenEmptyPoints()
    {
        var pts = new PointCollection(0);
        pts.Freeze();
        return pts;
    }

    private static DropShadowEffect CreateFrozenShadow()
    {
        var effect = new DropShadowEffect
        {
            Color = Colors.Black,
            BlurRadius = 2,
            ShadowDepth = 1,
            Opacity = 0.9
        };
        effect.Freeze();
        return effect;
    }
}
