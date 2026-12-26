using System.Runtime.InteropServices;

namespace NOXtuner.Core.Services.Toolbox;

public sealed record PickedColorInfo(byte R, byte G, byte B, int ScreenX, int ScreenY)
{
    public string Hex => $"#{R:X2}{G:X2}{B:X2}";
    public string Rgb => $"rgb({R}, {G}, {B})";
    public string Hsl => DailyUtilitiesService.FormatHsl(R, G, B);
}

public sealed record ClipboardHistoryItem(string Text, DateTime CapturedUtc, bool IsPinned);

/// <summary>
/// Stage 6 (v3.4.0) — PowerToys-Style Daily Utilities (100% opt-in, 0% overhead when unused):
/// Always-on-Top Window Pin, Screen Color Picker (HEX/RGB/HSL), and Lightweight Clipboard Ring Buffer.
/// </summary>
public static class DailyUtilitiesService
{
    private const int GWL_EXSTYLE = -20;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOSIZE = 0x0001;
    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern uint GetPixel(IntPtr hdc, int nXPos, int nYPos);

    public static (bool Ok, bool IsNowTopmost) ToggleForegroundAlwaysOnTop()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return (false, false);
        long ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
        bool wasTopmost = (ex & WS_EX_TOPMOST) != 0;
        bool ok = SetWindowPos(hwnd, wasTopmost ? HWND_NOTOPMOST : HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
        return (ok, !wasTopmost);
    }

    public static PickedColorInfo? SampleColorAtCursor()
    {
        if (!GetCursorPos(out POINT pt)) return null;
        IntPtr hdc = GetDC(IntPtr.Zero);
        if (hdc == IntPtr.Zero) return null;
        try
        {
            uint pixel = GetPixel(hdc, pt.X, pt.Y);
            if (pixel == 0xFFFFFFFF) return null;
            byte r = (byte)(pixel & 0xFF);
            byte g = (byte)((pixel >> 8) & 0xFF);
            byte b = (byte)((pixel >> 16) & 0xFF);
            return new PickedColorInfo(r, g, b, pt.X, pt.Y);
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, hdc);
        }
    }

    public static string FormatHsl(byte rByte, byte gByte, byte bByte)
    {
        double r = rByte / 255.0;
        double g = gByte / 255.0;
        double b = bByte / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double l = (max + min) / 2.0;
        double h = 0, s = 0;

        if (Math.Abs(max - min) > 1e-6)
        {
            double d = max - min;
            s = l > 0.5 ? d / (2.0 - max - min) : d / (max + min);
            if (Math.Abs(max - r) < 1e-6)
                h = (g - b) / d + (g < b ? 6 : 0);
            else if (Math.Abs(max - g) < 1e-6)
                h = (b - r) / d + 2;
            else
                h = (r - g) / d + 4;
            h *= 60.0;
        }

        return $"hsl({Math.Round(h):0}, {Math.Round(s * 100):0}%, {Math.Round(l * 100):0}%)";
    }
}

public sealed class ClipboardHistoryBuffer
{
    private readonly int _capacity;
    private readonly List<ClipboardHistoryItem> _items = [];

    public ClipboardHistoryBuffer(int capacity = 25)
    {
        _capacity = Math.Clamp(capacity, 5, 200);
    }

    public IReadOnlyList<ClipboardHistoryItem> Items => _items;

    public void Add(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        string trimmed = text.Length > 4096 ? text[..4096] : text;
        bool wasPinned = false;
        int existingIdx = _items.FindIndex(i => string.Equals(i.Text, trimmed, StringComparison.Ordinal));
        if (existingIdx >= 0)
        {
            wasPinned = _items[existingIdx].IsPinned;
            _items.RemoveAt(existingIdx);
        }
        _items.Insert(0, new ClipboardHistoryItem(trimmed, DateTime.UtcNow, wasPinned));

        while (_items.Count > _capacity)
        {
            int removeIdx = _items.FindLastIndex(i => !i.IsPinned);
            if (removeIdx < 0) break;
            _items.RemoveAt(removeIdx);
        }
    }

    public bool TogglePin(int index)
    {
        if (index < 0 || index >= _items.Count) return false;
        var item = _items[index];
        _items[index] = item with { IsPinned = !item.IsPinned };
        return _items[index].IsPinned;
    }

    public void ClearUnpinned() => _items.RemoveAll(i => !i.IsPinned);
}
