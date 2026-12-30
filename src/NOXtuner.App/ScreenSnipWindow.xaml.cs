using System.Drawing;
using System.Drawing.Imaging;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace NOXtuner.App;

/// <summary>
/// Full virtual-screen translucent drag-to-snip overlay for PowerToys-style Windows OCR Text Extraction.
/// </summary>
public partial class ScreenSnipWindow : Window
{
    private System.Windows.Point _startDip;
    private bool _dragging;

    public System.Drawing.Rectangle? SelectedPhysicalRect { get; private set; }

    public ScreenSnipWindow()
    {
        InitializeComponent();

        // Span entire virtual desktop across all monitors
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
    }

    private void OnWindowKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SelectedPhysicalRect = null;
            DialogResult = false;
            Close();
        }
    }

    private void OnCanvasMouseDown(object sender, MouseButtonEventArgs e)
    {
        _startDip = e.GetPosition(SnipCanvas);
        _dragging = true;
        HintBanner.Visibility = Visibility.Collapsed;
        SelectionRect.Visibility = Visibility.Visible;
        Canvas.SetLeft(SelectionRect, _startDip.X);
        Canvas.SetTop(SelectionRect, _startDip.Y);
        SelectionRect.Width = 0;
        SelectionRect.Height = 0;
        CaptureMouse();
    }

    private void OnCanvasMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_dragging) return;
        var current = e.GetPosition(SnipCanvas);
        double x = Math.Min(_startDip.X, current.X);
        double y = Math.Min(_startDip.Y, current.Y);
        double w = Math.Abs(current.X - _startDip.X);
        double h = Math.Abs(current.Y - _startDip.Y);

        Canvas.SetLeft(SelectionRect, x);
        Canvas.SetTop(SelectionRect, y);
        SelectionRect.Width = w;
        SelectionRect.Height = h;
    }

    private void OnCanvasMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        ReleaseMouseCapture();

        var endDip = e.GetPosition(SnipCanvas);
        double x = Math.Min(_startDip.X, endDip.X);
        double y = Math.Min(_startDip.Y, endDip.Y);
        double w = Math.Abs(endDip.X - _startDip.X);
        double h = Math.Abs(endDip.Y - _startDip.Y);

        if (w < 8 || h < 8)
        {
            SelectedPhysicalRect = null;
            DialogResult = false;
            Close();
            return;
        }

        // Convert DIP coordinates to physical screen pixels for accurate multi-DPI CopyFromScreen
        var p1 = PointToScreen(new System.Windows.Point(x, y));
        var p2 = PointToScreen(new System.Windows.Point(x + w, y + h));

        int px = (int)Math.Round(Math.Min(p1.X, p2.X));
        int py = (int)Math.Round(Math.Min(p1.Y, p2.Y));
        int pw = Math.Max(1, (int)Math.Round(Math.Abs(p2.X - p1.X)));
        int ph = Math.Max(1, (int)Math.Round(Math.Abs(p2.Y - p1.Y)));

        SelectedPhysicalRect = new System.Drawing.Rectangle(px, py, pw, ph);
        DialogResult = true;
        Close();
    }

    public static string CaptureRegionToTempPng(System.Drawing.Rectangle rect)
    {
        string tempPng = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nox_ocr_{Guid.NewGuid():N}.png");
        using var bmp = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.CopyFromScreen(rect.Left, rect.Top, 0, 0, rect.Size, CopyPixelOperation.SourceCopy);
        bmp.Save(tempPng, ImageFormat.Png);
        return tempPng;
    }
}
