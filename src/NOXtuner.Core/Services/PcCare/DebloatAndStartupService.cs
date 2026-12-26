using System.Diagnostics;
using System.Management;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace NOXtuner.Core.Services.PcCare;

public sealed record StartupEntry(string Name, string Command, bool IsEnabled, string Scope);

public sealed record SafeTweakInfo(string Id, string Name, string Description, bool IsApplied);

public sealed record BloatwarePackageInfo(string Name, string PackageFullName, string Description);

/// <summary>
/// Safe, reversible Windows debloater & startup manager.
/// Never touches Windows Store, Windows Defender, or Windows Update.
/// </summary>
public static class DebloatAndStartupService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedRunPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ApprovedRun32Path = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private static readonly Regex SafePackageNameRegex = new(@"^[A-Za-z0-9._-]+$", RegexOptions.Compiled);

    private sealed record PowerShellResult(int ExitCode, string StdOut, string StdErr, bool TimedOut);

    private static readonly (string Pattern, string FriendlyDesc)[] SafeBloatwareList =
    [
        ("Microsoft.BingNews", "Microsoft News app"),
        ("Microsoft.BingWeather", "MSN Weather app"),
        ("Microsoft.MicrosoftSolitaireCollection", "Solitaire Collection"),
        ("Clipchamp.Clipchamp", "Clipchamp video editor"),
        ("Microsoft.Getstarted", "Windows Tips / Get Started"),
        ("Microsoft.GetHelp", "Get Help app"),
        ("Microsoft.WindowsFeedbackHub", "Feedback Hub"),
        ("Microsoft.Todos", "Microsoft To Do"),
        ("Microsoft.ZuneVideo", "Movies & TV"),
        ("Microsoft.People", "People app"),
        ("Microsoft.Microsoft3DViewer", "3D Viewer"),
        ("Microsoft.549981C3F5F10", "Legacy Cortana app")
    ];

    public static (bool Success, string Message) CreateRestorePoint(string description = "NOX Toolkit Backup")
    {
        try
        {
            using var scope = new ManagementClass(@"\\localhost\root\default:SystemRestore");
            using var args = scope.GetMethodParameters("CreateRestorePoint");
            args["Description"] = description;
            args["RestorePointType"] = 12u; // MODIFY_SETTINGS
            args["EventType"] = 100u;        // BEGIN_SYSTEM_CHANGE
            using var result = scope.InvokeMethod("CreateRestorePoint", args, null);
            uint code = Convert.ToUInt32(result?["ReturnValue"] ?? 1u);
            return code == 0
                ? (true, $"System Restore Point created: '{description}'.")
                : (false, $"CreateRestorePoint returned code {code} (System Protection may be disabled).");
        }
        catch (Exception ex)
        {
            return (false, $"Restore point error: {ex.Message}");
        }
    }

    public static IReadOnlyList<StartupEntry> GetStartupItems()
    {
        var items = new List<StartupEntry>();
        ReadRunScope(Registry.CurrentUser, "HKCU", ApprovedRunPath, items);
        using (var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        {
            ReadRunScope(hklm64, "HKLM", ApprovedRunPath, items);
        }
        using (var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
        using (var hklm64ForApproval = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        {
            ReadRunScope(hklm32, "HKLM32", ApprovedRun32Path, items, approvedRootOverride: hklm64ForApproval);
        }

        return items
            .GroupBy(i => (i.Scope.ToUpperInvariant(), i.Name.ToUpperInvariant()))
            .Select(g => g.First())
            .OrderBy(i => i.Scope, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static void ReadRunScope(
        RegistryKey root,
        string scope,
        string approvedPath,
        List<StartupEntry> target,
        RegistryKey? approvedRootOverride = null)
    {
        try
        {
            using var runKey = root.OpenSubKey(RunKeyPath);
            using var approvedKey = (approvedRootOverride ?? root).OpenSubKey(approvedPath);
            if (runKey == null) return;

            foreach (var name in runKey.GetValueNames())
            {
                if (string.IsNullOrEmpty(name)) continue;
                string cmd = runKey.GetValue(name)?.ToString() ?? string.Empty;
                bool enabled = true;
                if (approvedKey?.GetValue(name) is byte[] bytes && bytes.Length >= 1)
                {
                    // Windows StartupApproved uses even bytes (0x02/0x06) for enabled, odd bytes (0x01/0x03/0x05/0x07) for disabled
                    enabled = (bytes[0] & 0x01) == 0;
                }
                target.Add(new StartupEntry(name, cmd, enabled, scope));
            }
        }
        catch { }
    }

    public static bool SetStartupEnabled(string name, bool enabled) =>
        SetStartupEnabled(name, "HKCU", enabled);

    public static bool SetStartupEnabled(string name, string scope, bool enabled)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(scope)) return false;
        try
        {
            string approvedPath = ApprovedRunPath;
            using RegistryKey? ownedRoot = scope.Equals("HKLM", StringComparison.OrdinalIgnoreCase)
                || scope.Equals("HKLM32", StringComparison.OrdinalIgnoreCase)
                ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
                : null;
            RegistryKey root;

            if (scope.Equals("HKLM32", StringComparison.OrdinalIgnoreCase))
            {
                root = ownedRoot!;
                approvedPath = ApprovedRun32Path;
            }
            else if (scope.Equals("HKLM", StringComparison.OrdinalIgnoreCase))
            {
                root = ownedRoot!;

                // If the startup value only exists in the 32-bit WOW6432Node Run key, update StartupApproved\Run32
                using var run64 = ownedRoot!.OpenSubKey(RunKeyPath);
                bool in64 = run64?.GetValueNames().Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) == true;
                if (!in64)
                {
                    using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                    using var run32 = hklm32.OpenSubKey(RunKeyPath);
                    if (run32?.GetValueNames().Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) == true)
                    {
                        approvedPath = ApprovedRun32Path;
                    }
                }
            }
            else if (scope.Equals("HKCU", StringComparison.OrdinalIgnoreCase))
            {
                root = Registry.CurrentUser;
            }
            else
            {
                return false;
            }

            using var approvedKey = root.CreateSubKey(approvedPath);
            if (approvedKey == null) return false;
            var data = new byte[12];
            data[0] = enabled ? (byte)0x02 : (byte)0x03;
            approvedKey.SetValue(name, data, RegistryValueKind.Binary);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static IReadOnlyList<SafeTweakInfo> GetSafeTweaks() =>
    [
        new("telemetry", "Reduce Diagnostics Telemetry", "Sets AllowTelemetry to minimal security/basic level (reversible).", ReadDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry") == 0),
        new("gamedvr", "Disable Xbox Game DVR Capture", "Stops background gameplay recording overhead (reversible).", ReadDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled") == 0),
        new("tips", "Disable Windows Tips & Suggestions", "Stops Start/Lockscreen tips and promotional suggestions.", ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled") == 0),
        new("bing_search", "Disable Start Menu Web/Bing Search", "Makes Start Menu search local and faster.", ReadDword(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions") == 1),
        new("bg_apps", "Limit Background UWP Apps", "Prevents idle Store apps from running in the background.", ReadDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled") == 1)
    ];

    public static (bool Success, string Message) SetSafeTweak(string id, bool apply)
    {
        try
        {
            switch (id)
            {
                case "telemetry":
                    if (apply)
                        WriteDword(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
                    else
                        DeleteRegistryValue(Registry.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry");
                    return (true, apply ? "Telemetry reduced." : "Telemetry restored to default.");
                case "gamedvr":
                    WriteDword(Registry.CurrentUser, @"System\GameConfigStore", "GameDVR_Enabled", apply ? 0 : 1);
                    WriteDword(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", apply ? 0 : 1);
                    return (true, apply ? "Xbox Game DVR disabled." : "Xbox Game DVR restored.");
                case "tips":
                    WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SoftLandingEnabled", apply ? 0 : 1);
                    WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338389Enabled", apply ? 0 : 1);
                    return (true, apply ? "Windows tips disabled." : "Windows tips restored.");
                case "bing_search":
                    if (apply)
                        WriteDword(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1);
                    else
                        DeleteRegistryValue(Registry.CurrentUser, @"SOFTWARE\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions");
                    return (true, apply ? "Start Menu Bing search disabled." : "Start Menu Bing search restored.");
                case "bg_apps":
                    WriteDword(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", apply ? 1 : 0);
                    return (true, apply ? "Background UWP apps limited." : "Background UWP apps restored.");
                default:
                    return (false, "Unknown tweak ID.");
            }
        }
        catch (Exception ex)
        {
            return (false, $"Tweak failed: {ex.Message}");
        }
    }

    public static async Task<IReadOnlyList<BloatwarePackageInfo>> GetInstalledOptionalBloatwareAsync()
    {
        var results = new List<BloatwarePackageInfo>();
        try
        {
            string patternList = string.Join(",", SafeBloatwareList.Select(b => $"'{b.Pattern}'"));
            string script = $"$p = @({patternList}); Get-AppxPackage | Where-Object {{ $p -contains $_.Name }} | Select-Object Name, PackageFullName | ConvertTo-Json -Compress";
            var psResult = await RunPowerShellAsync(script);
            if (psResult.TimedOut || psResult.ExitCode != 0 || string.IsNullOrWhiteSpace(psResult.StdOut)) return results;

            using var doc = JsonDocument.Parse(psResult.StdOut);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    AddPackageFromJson(el, results);
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                AddPackageFromJson(doc.RootElement, results);
            }
        }
        catch { }
        return results;
    }

    public static async Task<(bool Success, string Message)> RemoveAppxPackageAsync(string packageFullName)
    {
        if (string.IsNullOrWhiteSpace(packageFullName) || !SafePackageNameRegex.IsMatch(packageFullName))
        {
            return (false, "Invalid package name.");
        }

        bool allowed = SafeBloatwareList.Any(b => packageFullName.StartsWith(b.Pattern + "_", StringComparison.OrdinalIgnoreCase));
        if (!allowed)
        {
            return (false, "Blocked: package is not in the safe removable list.");
        }

        try
        {
            var res = await RunPowerShellAsync($"Remove-AppxPackage -Package '{packageFullName}' -ErrorAction Stop");
            if (res.TimedOut)
            {
                return (false, $"Timed out removing {packageFullName}.");
            }
            if (res.ExitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(res.StdErr) ? $"exit code {res.ExitCode}" : res.StdErr;
                return (false, $"Remove failed: {detail}");
            }
            return (true, $"Removed {packageFullName}.");
        }
        catch (Exception ex)
        {
            return (false, $"Remove failed: {ex.Message}");
        }
    }

    private static void AddPackageFromJson(JsonElement el, List<BloatwarePackageInfo> results)
    {
        string name = el.TryGetProperty("Name", out var n) ? n.GetString() ?? "" : "";
        string full = el.TryGetProperty("PackageFullName", out var f) ? f.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(full)) return;
        string desc = SafeBloatwareList.FirstOrDefault(b => b.Pattern.Equals(name, StringComparison.OrdinalIgnoreCase)).FriendlyDesc ?? "Optional App";
        results.Add(new BloatwarePackageInfo(name, full, desc));
    }

    private static int? ReadDword(RegistryKey root, string subKey, string name)
    {
        try
        {
            using var k = root.OpenSubKey(subKey);
            return k?.GetValue(name) is int v ? v : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteDword(RegistryKey root, string subKey, string name, int value)
    {
        using var k = root.CreateSubKey(subKey) ?? throw new InvalidOperationException($"Cannot open {subKey}");
        k.SetValue(name, value, RegistryValueKind.DWord);
    }

    private static void DeleteRegistryValue(RegistryKey root, string subKey, string name)
    {
        using var k = root.OpenSubKey(subKey, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }

    private static async Task<PowerShellResult> RunPowerShellAsync(string command)
    {
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        string psExe = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var psi = new ProcessStartInfo
        {
            FileName = File.Exists(psExe) ? psExe : "powershell.exe",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(encoded);

        using var proc = Process.Start(psi);
        if (proc == null) return new PowerShellResult(-1, string.Empty, "Failed to start powershell.exe", false);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        // Read stdout & stderr concurrently to prevent buffer deadlocks
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(cts.Token);
        try
        {
            await proc.WaitForExitAsync(cts.Token);
            string output = (await stdoutTask).Trim();
            string err = (await stderrTask).Trim();
            return new PowerShellResult(proc.ExitCode, output, err, false);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { await Task.WhenAll(stdoutTask, stderrTask); } catch { }
            return new PowerShellResult(-1, string.Empty, "PowerShell execution timed out.", true);
        }
    }
}
