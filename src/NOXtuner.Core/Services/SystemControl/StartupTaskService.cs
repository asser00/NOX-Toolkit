using System.Diagnostics;

namespace NOXtuner.Core.Services.SystemControl;

/// <summary>
/// Manages silent elevated auto-start via Windows Task Scheduler (zero UAC popup on login).
/// Uses schtasks.exe directly — never modifies Registry Run keys or creates files on disk.
/// </summary>
public static class StartupTaskService
{
    public const string TaskName = "NOXToolkit_AutoStart";

    public static bool IsEnabled()
    {
        try
        {
            var (code, _) = RunSchtasks($"/Query /TN \"{TaskName}\"");
            return code == 0;
        }
        catch
        {
            return false;
        }
    }

    public static (bool Ok, string Message) Enable(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return (false, "Executable path not found.");
        }

        try
        {
            string args = $"/Create /F /TN \"{TaskName}\" /SC ONLOGON /RL HIGHEST /TR \"\\\"{exePath}\\\" --minimized\"";
            var (code, output) = RunSchtasks(args);
            return code == 0
                ? (true, "Silent auto-start enabled (launches elevated & minimized to tray at login, no UAC prompt).")
                : (false, $"Failed to create startup task (code {code}): {output.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"Startup task error: {ex.Message}");
        }
    }

    public static (bool Ok, string Message) Disable()
    {
        try
        {
            var (code, output) = RunSchtasks($"/Delete /F /TN \"{TaskName}\"");
            return code == 0
                ? (true, "Silent auto-start disabled.")
                : (false, $"Could not remove startup task (code {code}): {output.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"Startup task error: {ex.Message}");
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(string arguments)
    {
        var psi = new ProcessStartInfo("schtasks.exe", arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "Could not launch schtasks.exe");

        // Read both streams concurrently to prevent pipe buffer deadlocks
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            return (-2, "schtasks.exe timed out.");
        }

        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        return (proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
    }
}
