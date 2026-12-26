using System.Management;

namespace NOXtuner.Core.Services.Diagnostics;

public sealed record BatteryHealthInfo(
    bool HasBattery,
    uint DesignCapacityMwh,
    uint FullChargeCapacityMwh,
    double HealthPercent,
    double WearPercent);

public sealed record DiskHealthInfo(
    string DriveName,
    double FreeGb,
    double TotalGb,
    double FreePercent,
    bool IsLowSpace);

public sealed record StorageSmartInfo(
    string DriveName,
    int? TempCelsius,
    int? WearPercent,
    bool PredictFailure);

/// <summary>
/// Read-only hardware diagnostics: laptop battery wear % (WMI) and SSD/HDD free space health.
/// </summary>
public static class HardwareHealthService
{
    private const double BytesPerGb = 1024.0 * 1024.0 * 1024.0;

    public static BatteryHealthInfo ReadBatteryHealth()
    {
        try
        {
            var designedByInstance = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
            var fullByInstance = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);

            using (var s1 = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, DesignedCapacity FROM BatteryStaticData"))
            using (var r1 = s1.Get())
            {
                foreach (ManagementObject obj in r1)
                {
                    try
                    {
                        string inst = obj["InstanceName"]?.ToString() ?? string.Empty;
                        uint val = Convert.ToUInt32(obj["DesignedCapacity"] ?? 0u);
                        if (val > 0 && val != uint.MaxValue) designedByInstance[inst] = val;
                    }
                    catch { }
                    finally { obj.Dispose(); }
                }
            }

            using (var s2 = new ManagementObjectSearcher(@"root\WMI", "SELECT InstanceName, FullChargedCapacity FROM BatteryFullChargedCapacity"))
            using (var r2 = s2.Get())
            {
                foreach (ManagementObject obj in r2)
                {
                    try
                    {
                        string inst = obj["InstanceName"]?.ToString() ?? string.Empty;
                        uint val = Convert.ToUInt32(obj["FullChargedCapacity"] ?? 0u);
                        if (val > 0 && val != uint.MaxValue) fullByInstance[inst] = val;
                    }
                    catch { }
                    finally { obj.Dispose(); }
                }
            }

            ulong design = 0;
            ulong full = 0;
            foreach (var kv in designedByInstance)
            {
                if (fullByInstance.TryGetValue(kv.Key, out uint f) && f > 0)
                {
                    design += kv.Value;
                    full += f;
                }
            }

            // Fallback only when both WMI tables contain exactly one unmatched entry
            if ((design == 0 || full == 0) && designedByInstance.Count == 1 && fullByInstance.Count == 1)
            {
                design = designedByInstance.Values.First();
                full = fullByInstance.Values.First();
            }

            if (design == 0 || full == 0)
            {
                return new BatteryHealthInfo(false, 0, 0, 0, 0);
            }

            double healthPct = Math.Clamp(full * 100.0 / design, 0.0, 100.0);
            double wearPct = Math.Max(0.0, 100.0 - healthPct);
            uint designClamped = (uint)Math.Min(design, uint.MaxValue);
            uint fullClamped = (uint)Math.Min(full, uint.MaxValue);
            return new BatteryHealthInfo(true, designClamped, fullClamped, healthPct, wearPct);
        }
        catch
        {
            return new BatteryHealthInfo(false, 0, 0, 0, 0);
        }
    }

    public static IReadOnlyList<DiskHealthInfo> ReadDiskHealth()
    {
        var list = new List<DiskHealthInfo>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed) continue;
                    double totalGb = drive.TotalSize / BytesPerGb;
                    double freeGb = drive.AvailableFreeSpace / BytesPerGb;
                    if (totalGb <= 0) continue;
                    double freePct = freeGb * 100.0 / totalGb;
                    list.Add(new DiskHealthInfo(drive.Name.TrimEnd('\\'), freeGb, totalGb, freePct, freePct < 15.0));
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    public static IReadOnlyList<StorageSmartInfo> ReadStorageSmart()
    {
        var list = new List<StorageSmartInfo>();
        try
        {
            var diskNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, FriendlyName FROM MSFT_PhysicalDisk"))
            using (var r = s.Get())
            {
                foreach (ManagementObject obj in r)
                {
                    try
                    {
                        string id = obj["DeviceId"]?.ToString() ?? string.Empty;
                        string name = obj["FriendlyName"]?.ToString() ?? $"Disk {id}";
                        if (!string.IsNullOrEmpty(id)) diskNames[id] = name;
                    }
                    catch { }
                    finally { obj.Dispose(); }
                }
            }

            using (var s = new ManagementObjectSearcher(@"root\Microsoft\Windows\Storage", "SELECT DeviceId, Temperature, Wear FROM MSFT_StorageReliabilityCounter"))
            using (var r = s.Get())
            {
                foreach (ManagementObject obj in r)
                {
                    try
                    {
                        string id = obj["DeviceId"]?.ToString() ?? string.Empty;
                        string label = diskNames.TryGetValue(id, out var n) ? n : $"Disk {id}";
                        int? temp = null;
                        int? wear = null;
                        if (obj["Temperature"] != null)
                        {
                            int t = Convert.ToInt32(obj["Temperature"]);
                            if (t > 0 && t < 120) temp = t;
                        }
                        if (obj["Wear"] != null)
                        {
                            int w = Convert.ToInt32(obj["Wear"]);
                            if (w >= 0 && w <= 100) wear = w;
                        }
                        list.Add(new StorageSmartInfo(label, temp, wear, PredictFailure: wear.HasValue && wear.Value >= 90));
                    }
                    catch { }
                    finally { obj.Dispose(); }
                }
            }
        }
        catch { }
        return list;
    }
}
