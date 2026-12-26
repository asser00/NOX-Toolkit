using System.Runtime.InteropServices;
using System.Text;

namespace NOXtuner.Core.Services.SystemControl;

public sealed record PowerPlanInfo(Guid Guid, string Name, bool IsActive);

/// <summary>
/// Universal Windows power scheme manager using native powrprof.dll (works on any Windows 10/11 PC).
/// </summary>
public static class PowerPlanService
{
    private const uint AccessScheme = 16; // ACCESS_SCHEME

    public static Guid? GetActivePlanGuid()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
            {
                try
                {
                    return Marshal.PtrToStructure<Guid>(ptr);
                }
                finally
                {
                    _ = LocalFree(ptr);
                }
            }
        }
        catch { }
        return null;
    }

    public static IReadOnlyList<PowerPlanInfo> ListPowerPlans()
    {
        var results = new List<PowerPlanInfo>();
        Guid? activeGuid = GetActivePlanGuid();

        try
        {
            uint index = 0;
            while (true)
            {
                uint size = (uint)Marshal.SizeOf<Guid>();
                var buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint status = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, AccessScheme, index, buffer, ref size);
                    if (status != 0)
                    {
                        break;
                    }

                    Guid guid = Marshal.PtrToStructure<Guid>(buffer);
                    string name = ReadFriendlyName(guid);
                    results.Add(new PowerPlanInfo(guid, name, activeGuid.HasValue && activeGuid.Value == guid));
                    index++;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        catch { }

        return results;
    }

    public static bool SetActivePlan(Guid schemeGuid)
    {
        if (schemeGuid == Guid.Empty) return false;
        try
        {
            return PowerSetActiveScheme(IntPtr.Zero, ref schemeGuid) == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetActivePlan(string guidText) =>
        Guid.TryParse(guidText, out Guid guid) && SetActivePlan(guid);

    private static string ReadFriendlyName(Guid schemeGuid)
    {
        uint bufferSize = 0;
        _ = PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, null, ref bufferSize);
        if (bufferSize == 0)
        {
            return schemeGuid.ToString();
        }

        var buffer = new byte[bufferSize];
        uint status = PowerReadFriendlyName(IntPtr.Zero, ref schemeGuid, IntPtr.Zero, IntPtr.Zero, buffer, ref bufferSize);
        if (status != 0)
        {
            return schemeGuid.ToString();
        }

        return Encoding.Unicode.GetString(buffer, 0, (int)bufferSize).TrimEnd('\0');
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid, IntPtr subGroupOfPowerSettingsGuid, uint accessFlags, uint index, IntPtr buffer, ref uint bufferSize);

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(IntPtr rootPowerKey, ref Guid schemeGuid, IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, byte[]? buffer, ref uint bufferSize);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
