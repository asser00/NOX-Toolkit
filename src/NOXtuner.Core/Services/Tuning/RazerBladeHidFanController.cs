using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace NOXtuner.Core.Services.Tuning;

/// <summary>
/// Pure-Windows USB HID fan controller for Razer Blade laptops (VID_1532, e.g. PID_0224).
/// Uses standard HidD_SetFeature / HidD_GetFeature feature reports (no custom kernel driver).
/// Always enforces safe RPM bounds (never 0 RPM under manual control) and restores EC Auto on exit.
/// </summary>
public sealed class RazerBladeHidFanController : IDisposable
{
    public const ushort RazerVendorId = 0x1532;
    public const int ReportLength = 91; // 1 byte Report ID (0x00) + 90 byte Razer payload
    public const int SafeMinRpm = 2400;
    public const int SafeMaxRpm = 5300;
    public const int SafeMinPercent = 30;
    public const int SafeMaxPercent = 100;

    private const byte TransactionIdBlade = 0x1F;
    private const byte CommandClassFan = 0x0D;
    private const byte CommandIdSetFanMode = 0x02;
    private const byte CommandIdSetFanRpm = 0x01;
    private const byte CommandIdGetFanRpm = 0x81;

    private static readonly HashSet<ushort> KnownRazerBladePids =
    [
        0x0116, 0x0117, 0x0118, 0x011A, 0x011C,
        0x0205, 0x0209, 0x020F, 0x0210, 0x0214, 0x0217, 0x0220, 0x0224, 0x0225, 0x0226, 0x0227,
        0x0232, 0x0233, 0x0234, 0x0235, 0x0236, 0x0237, 0x0238, 0x0239, 0x023A, 0x023B, 0x023C, 0x023D, 0x023E, 0x023F,
        0x0240, 0x0241, 0x0243, 0x0245, 0x0246, 0x024A, 0x024C, 0x024D, 0x024E, 0x024F, 0x0250, 0x0253, 0x0255, 0x0256,
        0x0257, 0x0258, 0x0259, 0x025A, 0x025B, 0x025C, 0x025D, 0x025E, 0x0264, 0x0265, 0x0268, 0x0269, 0x026A, 0x026B,
        0x026D, 0x026E, 0x026F, 0x0270, 0x0271, 0x0276, 0x0277, 0x0279, 0x027A, 0x027B, 0x0282, 0x0283, 0x0284, 0x0285,
        0x0286, 0x0287, 0x0288, 0x0289, 0x028A, 0x028B, 0x028C, 0x028D, 0x028F, 0x0290, 0x0292, 0x0293, 0x0294, 0x0295,
        0x0296, 0x029E, 0x029F, 0x02A0, 0x02A2, 0x02A3, 0x02A4, 0x02A5, 0x02A6, 0x02A7, 0x02AA, 0x02AB, 0x02B4, 0x02B5,
        0x02B6, 0x02B7, 0x02B8, 0x02BC, 0x02BD
    ];

    private readonly object _ioLock = new();
    private string? _devicePath;
    private ushort _productId;
    private bool _manualActive;
    private bool _disposed;

    public bool IsSupported { get; private set; }
    public bool IsManualActive
    {
        get
        {
            lock (_ioLock) return _manualActive;
        }
    }
    public ushort ProductId => _productId;
    public string? DevicePath => _devicePath;
    public int FeatureReportLength { get; private set; }
    public string StatusMessage { get; private set; } = "No Razer Blade HID control interface detected.";

    public RazerBladeHidFanController()
    {
        TryDetectDevice();
    }

    public bool TryDetectDevice()
    {
        lock (_ioLock)
        {
            if (_disposed) return false;
            IsSupported = false;
            _devicePath = null;
            _productId = 0;
            FeatureReportLength = 0;

            try
            {
                HidD_GetHidGuid(out Guid hidGuid);
                IntPtr deviceInfoSet = SetupDiGetClassDevs(ref hidGuid, null, IntPtr.Zero, DigcfPresent | DigcfDeviceInterface);
                if (deviceInfoSet == IntPtr.Zero || deviceInfoSet == new IntPtr(-1))
                {
                    StatusMessage = "HID enumeration failed.";
                    return false;
                }

                try
                {
                    var ifaceData = new SpDeviceInterfaceData { CbSize = Marshal.SizeOf<SpDeviceInterfaceData>() };
                    uint index = 0;
                    int minDetailSize = IntPtr.Size == 8 ? 8 : 6;

                    while (SetupDiEnumDeviceInterfaces(deviceInfoSet, IntPtr.Zero, ref hidGuid, index++, ref ifaceData))
                    {
                        _ = SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifaceData, IntPtr.Zero, 0, out int requiredSize, IntPtr.Zero);
                        if (requiredSize < minDetailSize) continue;

                        IntPtr detailBuf = Marshal.AllocHGlobal(requiredSize);
                        try
                        {
                            Marshal.WriteInt32(detailBuf, minDetailSize);
                            if (!SetupDiGetDeviceInterfaceDetail(deviceInfoSet, ref ifaceData, detailBuf, requiredSize, out _, IntPtr.Zero))
                            {
                                continue;
                            }

                            string path = Marshal.PtrToStringAuto(detailBuf + 4) ?? string.Empty;
                            if (!path.Contains($"vid_{RazerVendorId:x4}", StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            using var handle = OpenHidDevice(path);
                            if (handle == null || handle.IsInvalid) continue;

                            var attrs = new HiddAttributes { Size = Marshal.SizeOf<HiddAttributes>() };
                            if (!HidD_GetAttributes(handle, ref attrs)) continue;
                            if (attrs.VendorID != RazerVendorId || !KnownRazerBladePids.Contains(attrs.ProductID)) continue;

                            if (!HidD_GetPreparsedData(handle, out IntPtr preparsed)) continue;
                            try
                            {
                                if (HidP_GetCaps(preparsed, out var caps) != HidpStatusSuccess) continue;
                                if (caps.FeatureReportByteLength >= ReportLength &&
                                    ProbeFanEc(path, caps.FeatureReportByteLength))
                                {
                                    _devicePath = path;
                                    _productId = attrs.ProductID;
                                    FeatureReportLength = caps.FeatureReportByteLength;
                                    IsSupported = true;
                                    StatusMessage = $"Razer Blade EC ready (VID_1532 PID_{_productId:X4}, ReportLen={FeatureReportLength})";
                                    return true;
                                }
                            }
                            finally
                            {
                                _ = HidD_FreePreparsedData(preparsed);
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(detailBuf);
                        }
                    }
                }
                finally
                {
                    _ = SetupDiDestroyDeviceInfoList(deviceInfoSet);
                }
            }
            catch (Exception ex)
            {
                StatusMessage = $"Razer HID probe error: {ex.Message}";
                return false;
            }

            StatusMessage = "No Razer Blade HID feature-report interface found.";
            return false;
        }
    }

    public static int PercentToSafeRpm(int percent)
    {
        int clampedPct = Math.Clamp(percent, SafeMinPercent, SafeMaxPercent);
        double t = (clampedPct - SafeMinPercent) / (double)(SafeMaxPercent - SafeMinPercent);
        int rpm = (int)Math.Round(SafeMinRpm + t * (SafeMaxRpm - SafeMinRpm));
        return Math.Clamp((rpm / 100) * 100, SafeMinRpm, SafeMaxRpm);
    }

    public static int RpmToPercent(int rpm)
    {
        if (rpm <= 0) return 0;
        double t = (rpm - SafeMinRpm) / (double)(SafeMaxRpm - SafeMinRpm);
        return Math.Clamp((int)Math.Round(SafeMinPercent + t * (SafeMaxPercent - SafeMinPercent)), 0, 100);
    }

    /// <summary>
    /// Builds a 91-byte Razer USB HID feature report (Report ID 0x00 + 90-byte payload) with XOR CRC.
    /// </summary>
    public static byte[] BuildRazerReport(byte commandClass, byte commandId, byte dataSize, byte[]? args = null, byte transactionId = TransactionIdBlade)
    {
        var buf = new byte[ReportLength];
        buf[0] = 0x00; // HID Report ID
        buf[1] = 0x00; // Status: new command
        buf[2] = transactionId;
        buf[3] = 0x00; // Remaining packets (hi)
        buf[4] = 0x00; // Remaining packets (lo)
        buf[5] = 0x00; // Protocol type
        buf[6] = dataSize;
        buf[7] = commandClass;
        buf[8] = commandId;

        if (args != null)
        {
            int copy = Math.Min(args.Length, 80);
            Array.Copy(args, 0, buf, 9, copy);
        }

        buf[89] = ComputeChecksum(buf);
        buf[90] = 0x00;
        return buf;
    }

    public static byte ComputeChecksum(byte[] report91)
    {
        if (report91 == null || report91.Length < 89)
        {
            throw new ArgumentException("Razer HID report buffer must be at least 89 bytes.", nameof(report91));
        }

        byte crc = 0;
        // Razer CRC is XOR of payload bytes [2..87] (offset +1 here because buf[0] is Report ID)
        for (int i = 3; i <= 88; i++)
        {
            crc ^= report91[i];
        }
        return crc;
    }

    internal static int? ParseRpmFromReport(byte[] resp)
    {
        if (resp == null || resp.Length < ReportLength || resp[1] != 0x02) return null;

        // Check 16-bit big-endian encoding first whenever dataSize >= 4 or low byte is non-zero
        if (resp[6] >= 0x04 || resp[12] != 0)
        {
            int rpmBe = (resp[11] << 8) | resp[12];
            if (rpmBe is >= 500 and <= 8000) return rpmBe;
        }

        int rpm = resp[11] * 100;
        return rpm is >= 500 and <= 8000 ? rpm : null;
    }

    public int? ReadFanRpm(byte fanZone = 0x01)
    {
        lock (_ioLock)
        {
            if (_disposed || !IsSupported || string.IsNullOrEmpty(_devicePath)) return null;
            try
            {
                var req = BuildRazerReport(CommandClassFan, CommandIdGetFanRpm, 0x03, [0x01, fanZone, 0x00]);
                var resp = SendAndReceive(_devicePath, FeatureReportLength, req);
                return resp == null ? null : ParseRpmFromReport(resp);
            }
            catch
            {
                return null;
            }
        }
    }

    public TuningResult SetFanPercent(int percent)
    {
        int targetRpm = PercentToSafeRpm(percent);
        byte rpmArg = (byte)Math.Clamp(targetRpm / 100, 24, 53);

        lock (_ioLock)
        {
            if (_disposed) return TuningResult.Fail("Razer HID fan controller has been disposed.");
            if (!IsSupported || string.IsNullOrEmpty(_devicePath))
            {
                return TuningResult.Fail(StatusMessage);
            }

            try
            {
                // 1) Switch EC fan mode to Manual (0x01) for both fan zones
                var mode1 = BuildRazerReport(CommandClassFan, CommandIdSetFanMode, 0x03, [0x01, 0x01, 0x01]);
                var mode2 = BuildRazerReport(CommandClassFan, CommandIdSetFanMode, 0x03, [0x01, 0x02, 0x01]);
                if (!SendVerified(mode1))
                {
                    return TuningResult.Fail("Razer EC rejected manual fan mode command (zone 1).");
                }
                // Zone 1 is now in Manual mode — mark active immediately and roll back on any partial failure
                _manualActive = true;
                if (!SendVerified(mode2))
                {
                    _ = SetFanAutoUnlocked();
                    return TuningResult.Fail("Razer EC rejected manual fan mode command (zone 2) — restored EC Auto.");
                }

                // 2) Set target RPM (both fan zones stay balanced for safe laptop cooling)
                var set1 = BuildRazerReport(CommandClassFan, CommandIdSetFanRpm, 0x03, [0x01, 0x01, rpmArg]);
                var set2 = BuildRazerReport(CommandClassFan, CommandIdSetFanRpm, 0x03, [0x01, 0x02, rpmArg]);
                if (!SendVerified(set1))
                {
                    _ = SetFanAutoUnlocked();
                    return TuningResult.Fail("Razer EC rejected fan RPM command (zone 1) — restored EC Auto.");
                }
                if (!SendVerified(set2))
                {
                    _ = SetFanAutoUnlocked();
                    return TuningResult.Fail("Razer EC rejected fan RPM command (zone 2) — restored EC Auto.");
                }

                StatusMessage = $"Razer Blade EC: {Math.Clamp(percent, SafeMinPercent, SafeMaxPercent)}% (~{targetRpm} RPM)";
                return TuningResult.Ok(StatusMessage);
            }
            catch (Exception ex)
            {
                if (_manualActive)
                {
                    _ = SetFanAutoUnlocked();
                }
                return TuningResult.Fail($"Razer HID fan error: {ex.Message}");
            }
        }
    }

    public TuningResult SetFanAuto()
    {
        lock (_ioLock)
        {
            if (!IsSupported || string.IsNullOrEmpty(_devicePath))
            {
                return TuningResult.Ok("EC Auto (no Razer HID control active).");
            }
            if (_disposed) return TuningResult.Ok("EC Auto already restored.");
            return SetFanAutoUnlocked();
        }
    }

    private TuningResult SetFanAutoUnlocked()
    {
        try
        {
            var auto1 = BuildRazerReport(CommandClassFan, CommandIdSetFanMode, 0x03, [0x01, 0x01, 0x00]);
            var auto2 = BuildRazerReport(CommandClassFan, CommandIdSetFanMode, 0x03, [0x01, 0x02, 0x00]);
            bool ok1 = SendVerified(auto1);
            bool ok2 = SendVerified(auto2);
            bool ok = ok1 && ok2;
            if (ok) _manualActive = false;
            StatusMessage = ok ? "Auto (Razer EC Controlled)" : "Razer EC auto restore failed.";
            return ok ? TuningResult.Ok(StatusMessage) : TuningResult.Fail(StatusMessage);
        }
        catch (Exception ex)
        {
            return TuningResult.Fail($"Razer EC auto restore error: {ex.Message}");
        }
    }

    private static bool ProbeFanEc(string devicePath, int featureReportLen)
    {
        try
        {
            var req = BuildRazerReport(CommandClassFan, CommandIdGetFanRpm, 0x03, [0x01, 0x01, 0x00]);
            var resp = SendAndReceive(devicePath, featureReportLen, req);
            return resp != null && resp.Length >= ReportLength && resp[1] == 0x02;
        }
        catch
        {
            return false;
        }
    }

    private bool SendVerified(byte[] report)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var resp = SendAndReceive(_devicePath!, FeatureReportLength, report);
            if (resp != null && resp.Length >= ReportLength)
            {
                if (resp[1] == 0x02) return true;
                if (resp[1] == 0x01)
                {
                    Thread.Sleep(25);
                    continue;
                }
            }
            return false;
        }
        return false;
    }

    private static byte[]? SendAndReceive(string devicePath, int featureReportLen, byte[] report)
    {
        int bufLen = Math.Max(ReportLength, featureReportLen);
        byte[] tx = report.Length == bufLen ? report : ResizeReport(report, bufLen);
        using var handle = OpenHidDevice(devicePath);
        if (handle == null || handle.IsInvalid) return null;
        if (!HidD_SetFeature(handle, tx, tx.Length)) return null;
        Thread.Sleep(25);
        var resp = new byte[bufLen];
        resp[0] = 0x00;
        return HidD_GetFeature(handle, resp, resp.Length) ? resp : null;
    }

    private static byte[] ResizeReport(byte[] source, int targetLen)
    {
        var buf = new byte[targetLen];
        Array.Copy(source, buf, Math.Min(source.Length, targetLen));
        return buf;
    }

    private static SafeFileHandle? OpenHidDevice(string path)
    {
        var handle = CreateFile(
            path,
            GenericRead | GenericWrite,
            FileShareRead | FileShareWrite,
            IntPtr.Zero,
            OpenExisting,
            0,
            IntPtr.Zero);
        if (!handle.IsInvalid) return handle;

        // Fallback to zero-access query handle for attribute/caps inspection
        handle.Dispose();
        handle = CreateFile(path, 0, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return null;
        }
        return handle;
    }

    public void Dispose() => Dispose(restoreAuto: true);

    public void Dispose(bool restoreAuto)
    {
        lock (_ioLock)
        {
            if (_disposed) return;
            _disposed = true;
            if (restoreAuto && _manualActive && IsSupported && !string.IsNullOrEmpty(_devicePath))
            {
                _ = SetFanAutoUnlocked();
            }
        }
    }

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 1;
    private const uint FileShareWrite = 2;
    private const uint OpenExisting = 3;
    private const uint DigcfPresent = 0x02;
    private const uint DigcfDeviceInterface = 0x10;
    private const int HidpStatusSuccess = 0x00110000;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDeviceInterfaceData
    {
        public int CbSize;
        public Guid InterfaceClassGuid;
        public int Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HiddAttributes
    {
        public int Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidpCaps
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetAttributes(SafeFileHandle hidDeviceObject, ref HiddAttributes attributes);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle hidDeviceObject, out IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsedData);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr preparsedData, out HidpCaps capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_SetFeature(SafeFileHandle hidDeviceObject, byte[] lpReportBuffer, int reportBufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool HidD_GetFeature(SafeFileHandle hidDeviceObject, byte[] lpReportBuffer, int reportBufferLength);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr deviceInfoSet, IntPtr deviceInfoData, ref Guid interfaceClassGuid, uint memberIndex, ref SpDeviceInterfaceData deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr deviceInfoSet, ref SpDeviceInterfaceData deviceInterfaceData, IntPtr deviceInterfaceDetailData, int deviceInterfaceDetailDataSize, out int requiredSize, IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);
}
