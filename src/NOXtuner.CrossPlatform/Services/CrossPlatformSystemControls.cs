using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;

namespace NOXtuner.CrossPlatform.Services;

public sealed record CrossPlatformConnection(
    string Protocol,
    string LocalEndpoint,
    string RemoteEndpoint,
    string State,
    string ProcessInfo);

/// <summary>
/// Stage 7 (v4.0.0) & v5.0.0 Parity — Cross-Platform Feature Controls for Windows, macOS, and Linux:
/// - Per-app active connection parsing & execution (ss / lsof / netstat)
/// - Strict IP-validated Firewall block command generation & execution (ufw / pfctl / netsh)
/// - Monitor brightness command generation & execution (ddcutil / m1ddc / WMI)
/// </summary>
public static class CrossPlatformSystemControls
{
    public static string? ExtractIpAddress(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return null;
        string trimmed = endpoint.Trim();
        if (trimmed == "*:*" || trimmed == "0.0.0.0:0" || trimmed == "[::]:0") return null;

        string candidate;
        if (trimmed.StartsWith('['))
        {
            int endBracket = trimmed.IndexOf(']');
            if (endBracket <= 1) return null;
            candidate = trimmed[1..endBracket];
        }
        else
        {
            int lastColon = trimmed.LastIndexOf(':');
            if (lastColon > 0 && !trimmed[..lastColon].Contains(':'))
            {
                candidate = trimmed[..lastColon];
            }
            else
            {
                candidate = trimmed;
            }
        }

        return IPAddress.TryParse(candidate, out var parsed) ? parsed.ToString() : null;
    }

    public static (string Executable, string Arguments)? BuildBlockIpCommand(string ipAddress, OSPlatform? platformOverride = null)
    {
        if (!IPAddress.TryParse(ipAddress?.Trim(), out var parsed))
            return null;

        string safeIp = parsed.ToString();
        OSPlatform os = platformOverride ?? CurrentPlatform();

        if (os == OSPlatform.Windows)
        {
            return ("netsh.exe", $"advfirewall firewall add rule name=\"NOX_Block_{safeIp}\" dir=out action=block remoteip={safeIp}");
        }
        if (os == OSPlatform.Linux)
        {
            return ("ufw", $"deny out to {safeIp}");
        }
        if (os == OSPlatform.OSX)
        {
            return ("pfctl", $"-t nox_blocked -T add {safeIp}");
        }
        return null;
    }

    public static (string Executable, string Arguments)? BuildBrightnessCommand(int percent, OSPlatform? platformOverride = null)
    {
        int clamped = Math.Clamp(percent, 5, 100);
        OSPlatform os = platformOverride ?? CurrentPlatform();

        if (os == OSPlatform.Linux)
        {
            return ("ddcutil", $"setvcp 10 {clamped}");
        }
        if (os == OSPlatform.OSX)
        {
            return ("m1ddc", $"set luminance {clamped}");
        }
        return null;
    }

    public static IReadOnlyList<CrossPlatformConnection> ParseLinuxSsOutput(string output)
    {
        var list = new List<CrossPlatformConnection>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        foreach (string raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.StartsWith("Netid", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 6) continue;
            string proto = parts[0];
            string state = parts[1];
            string local = parts[4];
            string remote = parts[5];
            string proc = parts.Length > 6 ? string.Join(' ', parts[6..]) : string.Empty;
            list.Add(new CrossPlatformConnection(proto, local, remote, state, proc));
        }
        return list;
    }

    public static IReadOnlyList<CrossPlatformConnection> ParseMacLsofOutput(string output)
    {
        var list = new List<CrossPlatformConnection>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        foreach (string raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (line.StartsWith("COMMAND", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 9) continue;
            string proc = $"{parts[0]} (PID {parts[1]})";
            string proto = parts[7];
            string endpoint = parts[8];
            string state = parts.Length > 9 ? parts[9].Trim('(', ')') : "OPEN";
            string[] arrow = endpoint.Split("->", 2);
            string local = arrow[0];
            string remote = arrow.Length > 1 ? arrow[1] : "*:*";
            list.Add(new CrossPlatformConnection(proto, local, remote, state, proc));
        }
        return list;
    }

    public static IReadOnlyList<CrossPlatformConnection> ParseWindowsNetstatOutput(string output)
    {
        var list = new List<CrossPlatformConnection>();
        if (string.IsNullOrWhiteSpace(output)) return list;

        foreach (string raw in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            string line = raw.Trim();
            if (!line.StartsWith("TCP", StringComparison.OrdinalIgnoreCase)) continue;
            string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 5) continue;
            string proto = parts[0];
            string local = parts[1];
            string remote = parts[2];
            string state = parts[3];
            string pid = parts[4];
            list.Add(new CrossPlatformConnection(proto, local, remote, state, $"PID {pid}"));
        }
        return list;
    }

    public static IReadOnlyList<CrossPlatformConnection> GetActiveConnections(int limit = 50)
    {
        OSPlatform os = CurrentPlatform();
        (string exe, string args) = os == OSPlatform.Windows
            ? ("netstat", "-ano -p TCP")
            : os == OSPlatform.OSX
                ? ("lsof", "-i -n -P")
                : ("ss", "-tunap");

        var (ok, stdout, _) = RunCommandWithTimeout(exe, args, 3000);
        if (!ok || string.IsNullOrWhiteSpace(stdout))
            return [];

        IReadOnlyList<CrossPlatformConnection> parsed = os == OSPlatform.Windows
            ? ParseWindowsNetstatOutput(stdout)
            : os == OSPlatform.OSX
                ? ParseMacLsofOutput(stdout)
                : ParseLinuxSsOutput(stdout);

        return parsed
            .OrderByDescending(c => c.State.StartsWith("ESTAB", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(c => ExtractIpAddress(c.RemoteEndpoint) is { } ip && IPAddress.TryParse(ip, out var addr) && !IPAddress.IsLoopback(addr))
            .Take(Math.Max(1, limit))
            .ToList();
    }

    public static (bool Success, string Message) ExecuteBlockIp(string ipAddress)
    {
        if (!IPAddress.TryParse(ipAddress?.Trim(), out var parsed)
            || IPAddress.IsLoopback(parsed)
            || parsed.Equals(IPAddress.Any)
            || parsed.Equals(IPAddress.IPv6Any))
        {
            return (false, $"Rejected invalid or loopback IP: {ipAddress}");
        }

        var cmd = BuildBlockIpCommand(parsed.ToString());
        if (cmd is null)
            return (false, "Unsupported OS for firewall control.");

        var (ok, stdout, stderr) = RunCommandWithTimeout(cmd.Value.Executable, cmd.Value.Arguments, 4000);
        if (ok)
            return (true, $"Blocked outbound IP {parsed} via {cmd.Value.Executable}.");

        string detail = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        return (false, $"Firewall command failed ({cmd.Value.Executable}): {detail.Trim()}");
    }

    public static (bool Success, string Message) ExecuteBrightness(int percent)
    {
        int clamped = Math.Clamp(percent, 5, 100);
        OSPlatform os = CurrentPlatform();

        if (os == OSPlatform.Windows)
        {
            string psArgs = $"-NoProfile -Command \"(Get-WmiObject -Namespace root/WMI -Class WmiMonitorBrightnessMethods).WmiSetBrightness(1,{clamped})\"";
            var (ok, _, stderr) = RunCommandWithTimeout("powershell", psArgs, 4000);
            return ok
                ? (true, $"Set internal display brightness to {clamped}% (WMI).")
                : (false, $"WMI brightness failed (external desktop monitors need DDC/CI): {stderr.Trim()}");
        }

        var cmd = BuildBrightnessCommand(clamped, os);
        if (cmd is null)
            return (false, "Brightness command not supported on this OS.");

        var (resOk, stdout, err) = RunCommandWithTimeout(cmd.Value.Executable, cmd.Value.Arguments, 4000);
        return resOk
            ? (true, $"Set display brightness to {clamped}% via {cmd.Value.Executable}.")
            : (false, $"Brightness failed ({cmd.Value.Executable}): {(string.IsNullOrWhiteSpace(err) ? stdout : err).Trim()}");
    }

    public static string GetBackendCapabilitiesSummary()
    {
        OSPlatform os = CurrentPlatform();
        if (os == OSPlatform.Windows)
            return "Windows Backend — Connections: netstat -ano -p TCP | Firewall: netsh advfirewall | Brightness: WMI (WmiMonitorBrightnessMethods) | GPU: nvidia-smi";
        if (os == OSPlatform.OSX)
            return "macOS Backend — Connections: lsof -i -n -P | Firewall: pfctl (nox_blocked table) | Brightness: m1ddc | Metrics: sysctl, vm_stat, netstat -ib";
        return "Linux Backend — Connections: ss -tunap | Firewall: ufw deny out | Brightness: ddcutil (VCP 10) | Metrics: /proc/stat, /proc/meminfo, /proc/net/dev, nvidia-smi";
    }

    private static (bool Ok, string Stdout, string Stderr) RunCommandWithTimeout(string executable, string arguments, int timeoutMs)
    {
        try
        {
            using var proc = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = executable,
                    Arguments = arguments,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                }
            };
            if (!proc.Start())
                return (false, string.Empty, "Process failed to start.");

            var stdoutTask = proc.StandardOutput.ReadToEndAsync();
            var stderrTask = proc.StandardError.ReadToEndAsync();

            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return (false, string.Empty, "Command timed out.");
            }

            Task.WaitAll([stdoutTask, stderrTask], 1000);
            string stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            string stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            return (proc.ExitCode == 0, stdout, stderr);
        }
        catch (Exception ex)
        {
            return (false, string.Empty, ex.Message);
        }
    }

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        return OSPlatform.Linux;
    }
}
