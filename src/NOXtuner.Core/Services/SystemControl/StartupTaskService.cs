using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NOXtuner.Core.Services.SystemControl;

/// <summary>
/// Manages silent elevated auto-start via Windows Task Scheduler (zero UAC popup on login).
/// Uses schtasks.exe with XML task definition so laptop battery &amp; unlimited runtime settings are respected.
/// </summary>
public static class StartupTaskService
{
    public const string TaskName = "NOXToolkit_AutoStart";

    public static bool IsEnabled(string? expectedExePath = null)
    {
        try
        {
            var (code, xmlText) = RunSchtasks(["/Query", "/TN", TaskName, "/XML"]);
            if (code != 0 || string.IsNullOrWhiteSpace(xmlText)) return false;

            var doc = XDocument.Parse(xmlText);
            XNamespace ns = doc.Root?.GetDefaultNamespace() ?? XNamespace.None;

            string? enabledText = doc.Descendants(ns + "Settings")
                .Elements(ns + "Enabled")
                .FirstOrDefault()?.Value;
            if (string.Equals(enabledText, "false", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            string? cmd = doc.Descendants(ns + "Exec")
                .Elements(ns + "Command")
                .FirstOrDefault()?.Value?.Trim().Trim('"');

            string? checkPath = expectedExePath;
            if (string.IsNullOrWhiteSpace(checkPath))
            {
                string? self = Environment.ProcessPath;
                if (!string.IsNullOrWhiteSpace(self))
                {
                    string fileName = Path.GetFileName(self);
                    if (!fileName.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) &&
                        !fileName.Equals("testhost.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        checkPath = self;
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(checkPath) && !string.IsNullOrWhiteSpace(cmd))
            {
                return string.Equals(Path.GetFullPath(cmd), Path.GetFullPath(checkPath), StringComparison.OrdinalIgnoreCase);
            }

            return !string.IsNullOrWhiteSpace(cmd);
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

        string tempXml = Path.Combine(Path.GetTempPath(), $"NOXtuner_Task_{Guid.NewGuid():N}.xml");
        try
        {
            string fullExe = Path.GetFullPath(exePath);
            string workDir = Path.GetDirectoryName(fullExe) ?? string.Empty;
            string? userSid = null;
            try { userSid = WindowsIdentity.GetCurrent().User?.Value; } catch { }

            XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
            var logonTrigger = new XElement(ns + "LogonTrigger",
                new XElement(ns + "Enabled", "true"));
            var principal = new XElement(ns + "Principal",
                new XAttribute("id", "Author"),
                new XElement(ns + "LogonType", "InteractiveToken"),
                new XElement(ns + "RunLevel", "HighestAvailable"));
            if (!string.IsNullOrWhiteSpace(userSid))
            {
                logonTrigger.Add(new XElement(ns + "UserId", userSid));
                principal.AddFirst(new XElement(ns + "UserId", userSid));
            }

            var execElement = new XElement(ns + "Exec",
                new XElement(ns + "Command", fullExe),
                new XElement(ns + "Arguments", "--minimized"));
            if (!string.IsNullOrWhiteSpace(workDir))
            {
                execElement.Add(new XElement(ns + "WorkingDirectory", workDir));
            }

            var doc = new XDocument(
                new XDeclaration("1.0", "utf-16", null),
                new XElement(ns + "Task",
                    new XAttribute("version", "1.2"),
                    new XElement(ns + "Triggers", logonTrigger),
                    new XElement(ns + "Principals", principal),
                    new XElement(ns + "Settings",
                        new XElement(ns + "MultipleInstancesPolicy", "IgnoreNew"),
                        new XElement(ns + "DisallowStartIfOnBatteries", "false"),
                        new XElement(ns + "StopIfGoingOnBatteries", "false"),
                        new XElement(ns + "AllowHardTerminate", "true"),
                        new XElement(ns + "StartWhenAvailable", "true"),
                        new XElement(ns + "RunOnlyIfNetworkAvailable", "false"),
                        new XElement(ns + "AllowStartOnDemand", "true"),
                        new XElement(ns + "Enabled", "true"),
                        new XElement(ns + "ExecutionTimeLimit", "PT0S")),
                    new XElement(ns + "Actions",
                        new XAttribute("Context", "Author"),
                        execElement)));

            var xmlSettings = new XmlWriterSettings
            {
                Encoding = Encoding.Unicode,
                Indent = true,
                OmitXmlDeclaration = false
            };
            using (var writer = XmlWriter.Create(tempXml, xmlSettings))
            {
                doc.Save(writer);
            }

            var (code, output) = RunSchtasks(["/Create", "/F", "/TN", TaskName, "/XML", tempXml]);
            return code == 0
                ? (true, "Silent auto-start enabled (launches elevated & minimized to tray at login, works on battery & AC).")
                : (false, $"Failed to create startup task (code {code}): {output.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"Startup task error: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(tempXml)) File.Delete(tempXml); } catch { }
        }
    }

    public static (bool Ok, string Message) Disable()
    {
        try
        {
            var (qCode, _) = RunSchtasks(["/Query", "/TN", TaskName]);
            if (qCode != 0)
            {
                return (true, "Silent auto-start disabled.");
            }

            var (code, output) = RunSchtasks(["/Delete", "/F", "/TN", TaskName]);
            return code == 0
                ? (true, "Silent auto-start disabled.")
                : (false, $"Could not remove startup task (code {code}): {output.Trim()}");
        }
        catch (Exception ex)
        {
            return (false, $"Startup task error: {ex.Message}");
        }
    }

    private static (int ExitCode, string Output) RunSchtasks(IReadOnlyList<string> arguments)
    {
        string schtasksPath = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        var psi = new ProcessStartInfo(schtasksPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        using var proc = Process.Start(psi);
        if (proc == null) return (-1, "Could not launch schtasks.exe");

        // Read both streams concurrently to prevent pipe buffer deadlocks
        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            try { Task.WaitAll([stdoutTask, stderrTask], 1000); } catch { }
            return (-2, "schtasks.exe timed out.");
        }

        string stdout = stdoutTask.GetAwaiter().GetResult();
        string stderr = stderrTask.GetAwaiter().GetResult();
        return (proc.ExitCode, proc.ExitCode == 0 || string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
    }
}
