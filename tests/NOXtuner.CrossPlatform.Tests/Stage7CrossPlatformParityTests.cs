using System.Runtime.InteropServices;
using NOXtuner.CrossPlatform.Services;
using Xunit;

namespace NOXtuner.CrossPlatform.Tests;

public sealed class Stage7CrossPlatformParityTests
{
    [Fact]
    public void BuildBlockIpCommand_ValidatesIpAndBuildsPerOsCommands()
    {
        Assert.Null(CrossPlatformSystemControls.BuildBlockIpCommand("not-an-ip; rm -rf /", OSPlatform.Linux));

        var lin = CrossPlatformSystemControls.BuildBlockIpCommand("2.19.124.150", OSPlatform.Linux);
        Assert.Equal(("ufw", "deny out to 2.19.124.150"), lin);

        var mac = CrossPlatformSystemControls.BuildBlockIpCommand("2.19.124.150", OSPlatform.OSX);
        Assert.Equal(("pfctl", "-t nox_blocked -T add 2.19.124.150"), mac);

        var win = CrossPlatformSystemControls.BuildBlockIpCommand("2.19.124.150", OSPlatform.Windows);
        Assert.NotNull(win);
        Assert.Contains("2.19.124.150", win!.Value.Arguments);
    }

    [Fact]
    public void BuildBrightnessCommand_ClampsRangeForLinuxAndMac()
    {
        Assert.Equal(("ddcutil", "setvcp 10 5"), CrossPlatformSystemControls.BuildBrightnessCommand(0, OSPlatform.Linux));
        Assert.Equal(("m1ddc", "set luminance 100"), CrossPlatformSystemControls.BuildBrightnessCommand(150, OSPlatform.OSX));
    }

    [Fact]
    public void ParsesLinuxSsAndMacLsofConnectionsCleanly()
    {
        string ss = "Netid State Recv-Q Send-Q Local Address:Port Peer Address:Port Process\n" +
                    "tcp ESTAB 0 0 192.168.1.10:51234 2.19.124.150:443 users:((\"curl\",pid=420,fd=3))";
        var linConns = CrossPlatformSystemControls.ParseLinuxSsOutput(ss);
        Assert.Single(linConns);
        Assert.Equal("2.19.124.150:443", linConns[0].RemoteEndpoint);

        string lsof = "COMMAND PID USER FD TYPE DEVICE SIZE/OFF NODE NAME\n" +
                      "Safari 812 user 14u IPv4 0x123 0t0 TCP 192.168.1.5:50001->1.1.1.1:443 (ESTABLISHED)";
        var macConns = CrossPlatformSystemControls.ParseMacLsofOutput(lsof);
        Assert.Single(macConns);
        Assert.Equal("1.1.1.1:443", macConns[0].RemoteEndpoint);
        Assert.Equal("ESTABLISHED", macConns[0].State);
    }

    [Fact]
    public void ParseWindowsNetstatOutput_ParsesTcpRowsCleanly()
    {
        string netstat = """
            Active Connections

              Proto  Local Address          Foreign Address        State           PID
              TCP    0.0.0.0:135            0.0.0.0:0              LISTENING       1120
              TCP    192.168.1.10:55210     140.82.112.4:443       ESTABLISHED     4242
            """;

        var rows = CrossPlatformSystemControls.ParseWindowsNetstatOutput(netstat);
        Assert.Equal(2, rows.Count);
        Assert.Equal("140.82.112.4:443", rows[1].RemoteEndpoint);
        Assert.Equal("ESTABLISHED", rows[1].State);
        Assert.Equal("PID 4242", rows[1].ProcessInfo);
        Assert.Equal("140.82.112.4", CrossPlatformSystemControls.ExtractIpAddress(rows[1].RemoteEndpoint));
    }

    [Fact]
    public void ExecuteBlockIp_RejectsInvalidAndLoopbackIps()
    {
        var invalid = CrossPlatformSystemControls.ExecuteBlockIp("not-an-ip; calc");
        Assert.False(invalid.Success);

        var loopback = CrossPlatformSystemControls.ExecuteBlockIp("127.0.0.1");
        Assert.False(loopback.Success);

        var anyAddr = CrossPlatformSystemControls.ExecuteBlockIp("0.0.0.0");
        Assert.False(anyAddr.Success);
    }
}
