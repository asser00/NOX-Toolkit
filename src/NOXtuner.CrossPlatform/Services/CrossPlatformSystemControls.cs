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
/// Stage 7 (v4.0.0) — Cross-Platform Feature Parity for Windows, macOS, and Linux:
/// - Per-app active connection parsing (ss / lsof / netstat)
/// - Strict IP-validated Firewall block command generation (ufw / pfctl / netsh)
/// - Monitor brightness command generation (ddcutil / m1ddc)
/// </summary>
public static class CrossPlatformSystemControls
{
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

    private static OSPlatform CurrentPlatform()
    {
        if (OperatingSystem.IsWindows()) return OSPlatform.Windows;
        if (OperatingSystem.IsMacOS()) return OSPlatform.OSX;
        return OSPlatform.Linux;
    }
}
