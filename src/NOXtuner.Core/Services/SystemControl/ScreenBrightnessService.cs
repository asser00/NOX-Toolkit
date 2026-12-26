using System.Management;
using System.Runtime.InteropServices;
using NOXtuner.Core.Models;

namespace NOXtuner.Core.Services.SystemControl;

public enum BrightnessTransport
{
    WmiInternal,
    DdcCiExternal
}

public sealed record DisplayBrightnessInfo(
    string Id,
    string Name,
    BrightnessTransport Transport,
    int CurrentPercent);

public sealed record DetectedDisplay(
    string DeviceName,
    string FriendlyName,
    int Width,
    int Height,
    bool IsPrimary,
    bool SupportsWmiBrightness,
    bool SupportsDdcBrightness,
    bool SupportsDdcContrast,
    int CurrentBrightnessPercent,
    int CurrentContrastPercent);

/// <summary>
/// Universal multi-screen Windows display controller (zero background polling).
/// Auto-detects all connected screens and supports per-screen or all-screen:
///   • Brightness (WMI internal + DDC/CI external)
///   • Contrast (DDC/CI hardware + RGB Gamma LUT)
///   • Warmth / Blue-Light Filter (RGB Gamma LUT)
///   • Gamma (RGB Gamma LUT via GDI SetDeviceGammaRamp)
/// </summary>
public static class ScreenBrightnessService
{
    public const string AllDisplaysId = "ALL";
    public const int SafeMinContrast = 50;
    public const int SafeMaxContrast = 150;
    public const double SafeMinGamma = 0.70;
    public const double SafeMaxGamma = 1.50;
    public const int SafeMinColorGain = 50;
    public const int SafeMaxColorGain = 150;
    public const int SafeMaxBlackFloor = 20;
    public const int SafeMaxColorEnhance = 100;

    private static readonly object CacheLock = new();
    private static IReadOnlyList<DetectedDisplay>? _cachedDisplays;
    private static DateTime _cacheExpiresUtc = DateTime.MinValue;

    public static IReadOnlyList<DetectedDisplay> DetectAllDisplays(bool forceRefresh = false)
    {
        lock (CacheLock)
        {
            if (!forceRefresh && _cachedDisplays != null && DateTime.UtcNow < _cacheExpiresUtc)
            {
                return _cachedDisplays;
            }
        }

        var rawList = new List<(string DevName, string HardwareId, int Width, int Height, bool IsPrimary, bool DdcBright, bool DdcContrast, int CurBright, int CurContrast, string DdcName)>();

        // Read WMI internal panel brightness (present on laptops)
        int? wmiBrightness = null;
        string wmiPanelName = string.Empty;
        string wmiHardwareId = string.Empty;
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                try
                {
                    string inst = obj["InstanceName"]?.ToString() ?? string.Empty;
                    wmiPanelName = ShortenDisplayName(inst, "Internal Panel");
                    wmiHardwareId = ExtractMonitorHardwareId(inst);
                    wmiBrightness = Math.Clamp(Convert.ToInt32(obj["CurrentBrightness"] ?? 100), 0, 100);
                }
                finally { obj.Dispose(); }
                if (wmiBrightness.HasValue) break;
            }
        }
        catch { }

        try
        {
            var hMonitors = new List<IntPtr>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
            {
                hMonitors.Add(hMon);
                return true;
            }, IntPtr.Zero);

            int idx = 1;
            foreach (var hMon in hMonitors)
            {
                var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>() };
                if (!GetMonitorInfo(hMon, ref info)) continue;

                string devName = info.DeviceName ?? $@"\\.\DISPLAY{idx}";
                int width = Math.Abs(info.Monitor.Right - info.Monitor.Left);
                int height = Math.Abs(info.Monitor.Bottom - info.Monitor.Top);
                bool isPrimary = (info.Flags & 1) != 0;

                bool ddcBright = false, ddcContrast = false;
                int curBright = 80;
                int curContrast = 100;
                string ddcName = string.Empty;

                if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
                {
                    var physicals = new PhysicalMonitor[count];
                    if (GetPhysicalMonitorsFromHMONITOR(hMon, count, physicals))
                    {
                        try
                        {
                            var pm = physicals[0];
                            ddcName = pm.Description?.Trim() ?? string.Empty;

                            if (GetMonitorBrightness(pm.PhysicalMonitorHandle, out uint bMin, out uint bCur, out uint bMax) && bMax > bMin)
                            {
                                ddcBright = true;
                                curBright = Math.Clamp((int)Math.Round(((double)bCur - bMin) * 100.0 / (bMax - bMin)), 0, 100);
                            }

                            if (GetMonitorContrast(pm.PhysicalMonitorHandle, out uint cMin, out uint cCur, out uint cMax) && cMax > cMin)
                            {
                                ddcContrast = true;
                                curContrast = Math.Clamp((int)Math.Round(50 + ((double)cCur - cMin) * 100.0 / (cMax - cMin)), 50, 150);
                            }
                        }
                        finally
                        {
                            _ = DestroyPhysicalMonitors(count, physicals);
                        }
                    }
                }

                string hwId = GetDisplayMonitorHardwareId(devName);
                rawList.Add((devName, hwId, width, height, isPrimary, ddcBright, ddcContrast, curBright, curContrast, ddcName));
                idx++;
            }
        }
        catch { }

        // Pass 1: build DetectedDisplay entries with real DDC/CI flags (no WMI stealing external primary!)
        var initial = new List<DetectedDisplay>(rawList.Count);
        var monitorHwIds = new List<string>(rawList.Count);
        for (int i = 0; i < rawList.Count; i++)
        {
            var m = rawList[i];
            monitorHwIds.Add(m.HardwareId);
            string label = !string.IsNullOrWhiteSpace(m.DdcName) ? m.DdcName : $"Display {i + 1}";
            string primTag = m.IsPrimary ? " [Primary]" : "";
            string typeTag = m.DdcBright ? " [DDC/CI]" : "";
            initial.Add(new DetectedDisplay(
                m.DevName,
                $"Screen {i + 1} — {label} ({m.Width}×{m.Height}){typeTag}{primTag}",
                m.Width,
                m.Height,
                m.IsPrimary,
                SupportsWmiBrightness: false,
                SupportsDdcBrightness: m.DdcBright,
                SupportsDdcContrast: m.DdcContrast,
                CurrentBrightnessPercent: m.CurBright,
                CurrentContrastPercent: m.CurContrast));
        }

        // Pass 2: assign WMI internal laptop panel cleanly using PnP ID match first, then non-DDC/CI fallback
        var list = AssignWmiInternalPanel(initial, wmiBrightness, wmiPanelName, monitorHwIds, wmiHardwareId);

        lock (CacheLock)
        {
            _cachedDisplays = list;
            _cacheExpiresUtc = DateTime.UtcNow.AddSeconds(10);
        }

        return list;
    }

    private static void UpdateCachedBrightnessForDevices(ISet<string> updatedDeviceNames, int brightnessPercent)
    {
        if (updatedDeviceNames.Count == 0) return;
        lock (CacheLock)
        {
            if (_cachedDisplays == null || _cachedDisplays.Count == 0) return;
            var updated = new List<DetectedDisplay>(_cachedDisplays.Count);
            foreach (var d in _cachedDisplays)
            {
                if (updatedDeviceNames.Contains(d.DeviceName))
                {
                    updated.Add(d with { CurrentBrightnessPercent = brightnessPercent });
                }
                else
                {
                    updated.Add(d);
                }
            }
            _cachedDisplays = updated;
        }
    }

    /// <summary>
    /// Assigns WMI internal laptop brightness to the matching PnP internal monitor (or the monitor lacking DDC/CI support)
    /// so an external monitor set as Primary never steals WMI from the laptop panel.
    /// </summary>
    public static List<DetectedDisplay> AssignWmiInternalPanel(
        IReadOnlyList<DetectedDisplay> monitors,
        int? wmiBrightness,
        string wmiPanelName,
        IReadOnlyList<string>? monitorHardwareIds = null,
        string? wmiHardwareId = null)
    {
        var result = new List<DetectedDisplay>(monitors);
        if (!wmiBrightness.HasValue || result.Count == 0)
        {
            return result;
        }

        int targetIndex = -1;
        if (!string.IsNullOrWhiteSpace(wmiHardwareId) && monitorHardwareIds != null)
        {
            int limit = Math.Min(result.Count, monitorHardwareIds.Count);
            for (int i = 0; i < limit; i++)
            {
                if (!string.IsNullOrWhiteSpace(monitorHardwareIds[i]) &&
                    monitorHardwareIds[i].Equals(wmiHardwareId, StringComparison.OrdinalIgnoreCase))
                {
                    targetIndex = i;
                    break;
                }
            }
        }

        if (targetIndex < 0)
        {
            targetIndex = result.FindIndex(d => !d.SupportsDdcBrightness);
        }
        if (targetIndex < 0 && result.Count == 1)
        {
            // Only assign WMI to a single active monitor if PnP IDs didn't actively prove it's a DIFFERENT external monitor (e.g. lid-closed laptop!)
            string? onlyHwId = (monitorHardwareIds != null && monitorHardwareIds.Count > 0) ? monitorHardwareIds[0] : null;
            bool knownDifferentExternal = !string.IsNullOrWhiteSpace(wmiHardwareId)
                && !string.IsNullOrWhiteSpace(onlyHwId)
                && !onlyHwId.Equals(wmiHardwareId, StringComparison.OrdinalIgnoreCase);
            if (!knownDifferentExternal)
            {
                targetIndex = 0;
            }
        }

        if (targetIndex >= 0)
        {
            var old = result[targetIndex];
            string label = !string.IsNullOrWhiteSpace(wmiPanelName) ? wmiPanelName : "Internal Panel";
            string primTag = old.IsPrimary ? " [Primary]" : "";
            result[targetIndex] = old with
            {
                SupportsWmiBrightness = true,
                SupportsDdcBrightness = false, // Prefer native WMI over stub DDC/CI wrappers on internal panels
                CurrentBrightnessPercent = wmiBrightness.Value,
                FriendlyName = $"Screen {targetIndex + 1} — {label} ({old.Width}×{old.Height}) [Internal WMI]{primTag}"
            };
        }

        return result;
    }

    public static IReadOnlyList<DisplayBrightnessInfo> GetDisplays()
    {
        var list = new List<DisplayBrightnessInfo>();

        var wmiHwIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, CurrentBrightness FROM WmiMonitorBrightness");
            using var results = searcher.Get();
            foreach (ManagementObject obj in results)
            {
                try
                {
                    string instanceName = obj["InstanceName"]?.ToString() ?? "Internal Display";
                    string hwId = ExtractMonitorHardwareId(instanceName);
                    if (!string.IsNullOrWhiteSpace(hwId)) wmiHwIds.Add(hwId);
                    int level = Convert.ToInt32(obj["CurrentBrightness"] ?? 100);
                    string shortName = ShortenDisplayName(instanceName, "Internal Display");
                    list.Add(new DisplayBrightnessInfo(instanceName, shortName, BrightnessTransport.WmiInternal, Math.Clamp(level, 0, 100)));
                }
                catch { }
                finally { obj.Dispose(); }
            }
        }
        catch { }

        try
        {
            var hMonitors = new List<IntPtr>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
            {
                hMonitors.Add(hMon);
                return true;
            }, IntPtr.Zero);

            int extIndex = 1;
            foreach (var hMon in hMonitors)
            {
                // Skip monitors whose active PnP ID matches an already-enumerated WMI internal panel
                var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>() };
                if (GetMonitorInfo(hMon, ref info) && !string.IsNullOrWhiteSpace(info.DeviceName))
                {
                    string devHwId = GetDisplayMonitorHardwareId(info.DeviceName);
                    if (!string.IsNullOrWhiteSpace(devHwId) && wmiHwIds.Contains(devHwId))
                    {
                        continue;
                    }
                }

                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0) continue;
                var physicals = new PhysicalMonitor[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, physicals)) continue;

                try
                {
                    foreach (var pm in physicals)
                    {
                        if (GetMonitorBrightness(pm.PhysicalMonitorHandle, out uint min, out uint current, out uint max) && max > min)
                        {
                            int pct = (int)Math.Round(((double)current - min) * 100.0 / (max - min));
                            string name = string.IsNullOrWhiteSpace(pm.Description) ? $"External Monitor {extIndex}" : pm.Description.Trim();
                            list.Add(new DisplayBrightnessInfo($"DDCCI:{extIndex}:{name}", name, BrightnessTransport.DdcCiExternal, Math.Clamp(pct, 0, 100)));
                            extIndex++;
                        }
                    }
                }
                finally { _ = DestroyPhysicalMonitors(count, physicals); }
            }
        }
        catch { }

        return list;
    }

    /// <summary>
    /// Builds a safe, clamped 3x256 RGB Gamma Ramp LUT (flat 768-element array) for
    /// Contrast (50–150%), Warmth/Blue-Light Filter (0–100%), Gamma (0.70–1.50),
    /// per-channel RGB Color Balance (50–150%), Deep Black Floor (0–20%),
    /// Color Enhancement S-Curve (0–100%), and IPS→OLED-Like mode.
    /// </summary>
    public static ushort[] BuildGammaRamp(
        int contrastPercent,
        int warmthPercent,
        double gamma,
        int redGainPercent = 100,
        int greenGainPercent = 100,
        int blueGainPercent = 100,
        int blackFloorPercent = 0,
        int colorEnhancePercent = 0,
        bool ipsOledMode = false)
    {
        double c = Math.Clamp(contrastPercent, SafeMinContrast, SafeMaxContrast) / 100.0;
        double w = Math.Clamp(warmthPercent, 0, 100) / 100.0;
        double g = Math.Clamp(gamma, SafeMinGamma, SafeMaxGamma);
        double invGamma = 1.0 / g;

        double rGain = Math.Clamp(redGainPercent, SafeMinColorGain, SafeMaxColorGain) / 100.0;
        double gGain = Math.Clamp(greenGainPercent, SafeMinColorGain, SafeMaxColorGain) / 100.0;
        double bGain = Math.Clamp(blueGainPercent, SafeMinColorGain, SafeMaxColorGain) / 100.0;

        double bf = Math.Clamp(ipsOledMode ? Math.Max(blackFloorPercent, 10) : blackFloorPercent, 0, SafeMaxBlackFloor) / 100.0;
        double enh = Math.Clamp(ipsOledMode ? Math.Max(colorEnhancePercent, 65) : colorEnhancePercent, 0, SafeMaxColorEnhance) / 100.0;

        // Warmth reduces blue & gently softens green (eye-care amber shift)
        double rScale = rGain;
        double gScale = (1.0 - (0.14 * w)) * gGain;
        double bScale = (1.0 - (0.42 * w)) * bGain;

        var ramp = new ushort[256 * 3];
        for (int i = 0; i < 256; i++)
        {
            double x = i / 255.0;
            if (bf > 0)
            {
                double cut = bf * 0.65;
                x = Math.Clamp((x - cut) / (1.0 - cut), 0.0, 1.0);
                x = Math.Pow(x, 1.0 + bf * 0.75);
            }
            if (enh > 0)
            {
                double sCurve = x * x * (3.0 - 2.0 * x);
                x = x + (sCurve - x) * (enh * 0.55);
            }

            double curved = Math.Pow(x, invGamma);
            double contrasted = ((curved - 0.5) * c) + 0.5;
            contrasted = Math.Clamp(contrasted, 0.0, 1.0);

            ramp[i] = (ushort)Math.Clamp(Math.Round(contrasted * rScale * 65535.0), 0, 65535);
            ramp[256 + i] = (ushort)Math.Clamp(Math.Round(contrasted * gScale * 65535.0), 0, 65535);
            ramp[512 + i] = (ushort)Math.Clamp(Math.Round(contrasted * bScale * 65535.0), 0, 65535);
        }

        return ramp;
    }

    public static int SetBrightnessAll(int percent) =>
        ApplyBrightnessOnly(AllDisplaysId, percent);

    public static int ApplyBrightnessOnly(string targetDisplayId, int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        bool targetAll = string.IsNullOrWhiteSpace(targetDisplayId) || targetDisplayId.Equals(AllDisplaysId, StringComparison.OrdinalIgnoreCase);
        int updated = 0;
        var updatedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var displays = DetectAllDisplays();
        foreach (var disp in displays)
        {
            if (!targetAll && !disp.DeviceName.Equals(targetDisplayId, StringComparison.OrdinalIgnoreCase)) continue;
            bool ok = disp.SupportsWmiBrightness
                ? SetWmiBrightness(clamped)
                : (disp.SupportsDdcBrightness && SetDdcProperty(disp.DeviceName, clamped, isContrast: false));
            if (ok)
            {
                updated++;
                updatedDevices.Add(disp.DeviceName);
            }
        }

        // Fallback if DetectAllDisplays found 0 monitors
        if (updated == 0 && targetAll)
        {
            if (SetWmiBrightness(clamped)) updated++;
        }

        if (updatedDevices.Count > 0)
        {
            UpdateCachedBrightnessForDevices(updatedDevices, clamped);
        }

        return updated;
    }

    public static (int BrightUpdated, int ColorUpdated) ApplyDisplayProfile(string targetDisplayId, DisplayProfile profile)
    {
        bool ipsOnly = profile.IpsOledEmulationEnabled && profile.PanelType == DisplayPanelType.Ips;
        return ApplyDisplaySettings(
            targetDisplayId,
            profile.BrightnessPercent,
            profile.ContrastPercent,
            profile.WarmthPercent,
            profile.Gamma,
            profile.RedGainPercent,
            profile.GreenGainPercent,
            profile.BlueGainPercent,
            profile.BlackFloorPercent,
            profile.ColorEnhancePercent,
            ipsOnly);
    }

    public static (int BrightUpdated, int ColorUpdated) ApplyDisplaySettings(
        string targetDisplayId,
        int brightnessPercent,
        int contrastPercent,
        int warmthPercent,
        double gamma,
        int redGainPercent = 100,
        int greenGainPercent = 100,
        int blueGainPercent = 100,
        int blackFloorPercent = 0,
        int colorEnhancePercent = 0,
        bool ipsOledMode = false)
    {
        bool targetAll = string.IsNullOrWhiteSpace(targetDisplayId) || targetDisplayId.Equals(AllDisplaysId, StringComparison.OrdinalIgnoreCase);
        int bPct = Math.Clamp(brightnessPercent, 0, 100);
        int cPct = Math.Clamp(contrastPercent, SafeMinContrast, SafeMaxContrast);
        int wPct = Math.Clamp(warmthPercent, 0, 100);
        double gVal = Math.Clamp(gamma, SafeMinGamma, SafeMaxGamma);
        int rPct = Math.Clamp(redGainPercent, SafeMinColorGain, SafeMaxColorGain);
        int grPct = Math.Clamp(greenGainPercent, SafeMinColorGain, SafeMaxColorGain);
        int blPct = Math.Clamp(blueGainPercent, SafeMinColorGain, SafeMaxColorGain);
        int bfPct = Math.Clamp(blackFloorPercent, 0, SafeMaxBlackFloor);
        int enhPct = Math.Clamp(colorEnhancePercent, 0, SafeMaxColorEnhance);

        var ramp = BuildGammaRamp(cPct, wPct, gVal, rPct, grPct, blPct, bfPct, enhPct, ipsOledMode);
        int brightUpdated = 0;
        int colorUpdated = 0;
        var updatedDevices = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var disp in DetectAllDisplays())
        {
            if (!targetAll && !disp.DeviceName.Equals(targetDisplayId, StringComparison.OrdinalIgnoreCase)) continue;

            bool bOk = disp.SupportsWmiBrightness
                ? SetWmiBrightness(bPct)
                : (disp.SupportsDdcBrightness && SetDdcProperty(disp.DeviceName, bPct, isContrast: false));
            if (bOk)
            {
                brightUpdated++;
                updatedDevices.Add(disp.DeviceName);
            }

            // Apply contrast solely via the GDI gamma LUT so hardware OSD contrast is not double-applied or overwritten
            if (ApplyGammaRampToDevice(disp.DeviceName, ramp))
            {
                colorUpdated++;
            }
        }

        if (updatedDevices.Count > 0)
        {
            UpdateCachedBrightnessForDevices(updatedDevices, bPct);
        }
        return (brightUpdated, colorUpdated);
    }

    public static (int BrightUpdated, int ColorUpdated) ResetDisplay(string targetDisplayId) =>
        ApplyDisplaySettings(targetDisplayId, brightnessPercent: 80, contrastPercent: 100, warmthPercent: 0, gamma: 1.00, redGainPercent: 100, greenGainPercent: 100, blueGainPercent: 100, blackFloorPercent: 0, colorEnhancePercent: 0, ipsOledMode: false);

    private static bool SetWmiBrightness(int percent)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\WMI", "SELECT * FROM WmiMonitorBrightnessMethods");
            using var results = searcher.Get();
            bool any = false;
            foreach (ManagementObject obj in results)
            {
                try
                {
                    _ = obj.InvokeMethod("WmiSetBrightness", [1u, (byte)Math.Clamp(percent, 0, 100)]);
                    any = true;
                }
                catch { }
                finally { obj.Dispose(); }
            }
            return any;
        }
        catch { return false; }
    }

    private static bool SetDdcProperty(string targetDeviceName, int value, bool isContrast)
    {
        try
        {
            var hMonitors = new List<IntPtr>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
            {
                hMonitors.Add(hMon);
                return true;
            }, IntPtr.Zero);

            foreach (var hMon in hMonitors)
            {
                var info = new MonitorInfoEx { CbSize = Marshal.SizeOf<MonitorInfoEx>() };
                if (!GetMonitorInfo(hMon, ref info)) continue;
                if (!string.Equals(info.DeviceName, targetDeviceName, StringComparison.OrdinalIgnoreCase)) continue;

                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0) return false;
                var physicals = new PhysicalMonitor[count];
                if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, physicals)) return false;

                try
                {
                    bool anyOk = false;
                    foreach (var pm in physicals)
                    {
                        if (isContrast)
                        {
                            if (GetMonitorContrast(pm.PhysicalMonitorHandle, out uint min, out _, out uint max) && max > min)
                            {
                                double t = Math.Clamp((value - 50) / 100.0, 0.0, 1.0);
                                uint raw = min + (uint)Math.Round(t * (max - min));
                                if (SetMonitorContrast(pm.PhysicalMonitorHandle, raw)) anyOk = true;
                            }
                        }
                        else
                        {
                            if (GetMonitorBrightness(pm.PhysicalMonitorHandle, out uint min, out _, out uint max) && max > min)
                            {
                                uint raw = min + (uint)Math.Round(Math.Clamp(value, 0, 100) / 100.0 * (max - min));
                                if (SetMonitorBrightness(pm.PhysicalMonitorHandle, raw)) anyOk = true;
                            }
                        }
                    }
                    return anyOk;
                }
                finally { _ = DestroyPhysicalMonitors(count, physicals); }
            }
        }
        catch { }
        return false;
    }

    internal static ushort[] ClampRampToGdiSafeBand(ushort[] ramp768)
    {
        var safe = new ushort[768];
        for (int ch = 0; ch < 3; ch++)
        {
            int offset = ch * 256;
            for (int i = 0; i < 256; i++)
            {
                int identity = i * 256;
                int minAllowed = Math.Max(0, identity - 32767);
                int maxAllowed = Math.Min(65535, identity + 32767);
                safe[offset + i] = (ushort)Math.Clamp(ramp768[offset + i], minAllowed, maxAllowed);
            }
        }
        return safe;
    }

    private static bool ApplyGammaRampToDevice(string deviceName, ushort[] ramp768)
    {
        IntPtr hdc = IntPtr.Zero;
        try
        {
            hdc = CreateDC("DISPLAY", deviceName, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero)
            {
                hdc = CreateDC(null, deviceName, null, IntPtr.Zero);
            }
            if (hdc == IntPtr.Zero) return false;
            if (SetDeviceGammaRamp(hdc, ramp768))
            {
                return true;
            }
            // Retry with GDI's default ±32767 band clamp when GdiICMGammaRange is not widened in registry
            return SetDeviceGammaRamp(hdc, ClampRampToGdiSafeBand(ramp768));
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hdc != IntPtr.Zero) _ = DeleteDC(hdc);
        }
    }

    private static string ExtractMonitorHardwareId(string? deviceOrInstanceId)
    {
        if (string.IsNullOrWhiteSpace(deviceOrInstanceId)) return string.Empty;
        var parts = deviceOrInstanceId.Split('\\');
        return parts.Length >= 2 ? parts[1].Trim() : string.Empty;
    }

    private static string GetDisplayMonitorHardwareId(string deviceName)
    {
        const uint DisplayDeviceActive = 0x1;
        string fallback = string.Empty;
        try
        {
            for (uint i = 0; i < 16; i++)
            {
                var dd = new DisplayDevice { Cb = Marshal.SizeOf<DisplayDevice>() };
                if (!EnumDisplayDevices(deviceName, i, ref dd, 0)) break;
                string id = ExtractMonitorHardwareId(dd.DeviceID);
                if (string.IsNullOrEmpty(id)) continue;
                if ((dd.StateFlags & DisplayDeviceActive) != 0)
                {
                    return id;
                }
                if (string.IsNullOrEmpty(fallback)) fallback = id;
            }
        }
        catch { }
        return fallback;
    }

    private static string ShortenDisplayName(string instanceName, string fallback)
    {
        if (string.IsNullOrWhiteSpace(instanceName)) return fallback;
        var parts = instanceName.Split('\\');
        if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
        {
            return $"Internal Panel ({parts[1]})";
        }
        return fallback;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct DisplayDevice
    {
        public int Cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DisplayDevice lpDisplayDevice, uint dwFlags);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MonitorInfoEx
    {
        public int CbSize;
        public Rect Monitor;
        public Rect WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct PhysicalMonitor
    {
        public IntPtr PhysicalMonitorHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("gdi32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr CreateDC(string? lpszDriver, string lpszDevice, string? lpszOutput, IntPtr lpInitData);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetDeviceGammaRamp(IntPtr hdc, ushort[] lpRamp);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint dwPhysicalMonitorArraySize, [Out] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint pdwMinimumBrightness, out uint pdwCurrentBrightness, out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorContrast(IntPtr hMonitor, out uint pdwMinimumContrast, out uint pdwCurrentContrast, out uint pdwMaximumContrast);

    [DllImport("dxva2.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMonitorContrast(IntPtr hMonitor, uint dwNewContrast);
}
