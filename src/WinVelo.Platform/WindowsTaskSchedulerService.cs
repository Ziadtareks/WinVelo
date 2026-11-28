using System.Xml;
using System.Xml.Linq;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Safety;

namespace WinVelo.Platform;

public sealed class WindowsTaskSchedulerService : ITaskSchedulerService
{
    public WindowsTaskSchedulerService()
    {
        EnsureNotTestMode();
    }

    private static void EnsureNotTestMode()
    {
        if (TestModeManager.IsTestMode)
        {
            throw new InvalidOperationException("Real platform class operation blocked in TEST MODE.");
        }
    }

    private static string CombineTaskPath(string path, string taskName)
    {
        string p = path.Trim('\\').Replace('/', '\\');
        return string.IsNullOrEmpty(p) ? $"\\{taskName}" : $"\\{p}\\{taskName}";
    }

    public bool TaskExists(string path, string taskName)
    {
        EnsureNotTestMode();
        string full = CombineTaskPath(path, taskName);
        var result = WindowsShellService.RunCoreAsync("schtasks.exe", new[] { "/query", "/tn", full }, 3,
            CancellationToken.None, null).GetAwaiter().GetResult();
        if (result.TimedOut || result.FailedToStart) throw new InvalidOperationException($"Could not query task '{full}': {result.StdErr}");
        return result.Success;
    }

    public bool IsTaskEnabled(string path, string taskName)
    {
        EnsureNotTestMode();
        string full = CombineTaskPath(path, taskName);
        string output = WindowsShellService.RunChecked("schtasks.exe", new[] { "/query", "/tn", full, "/xml" }, 3);
        return ReadEnabledFromXml(output);
    }

    internal static bool ReadEnabledFromXml(string xml)
    {
        var document = XDocument.Parse(xml.TrimStart('\uFEFF'));
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        if (document.Root?.Name != ns + "Task") throw new XmlException("Unexpected scheduled task XML.");
        string? enabled = document.Root.Element(ns + "Settings")?.Element(ns + "Enabled")?.Value;
        return enabled == null || XmlConvert.ToBoolean(enabled.Trim());
    }

    public void EnableTask(string path, string taskName)
    {
        EnsureNotTestMode();
        string full = CombineTaskPath(path, taskName);
        WindowsShellService.RunChecked("schtasks.exe", new[] { "/change", "/tn", full, "/enable" }, 5);
    }

    public void DisableTask(string path, string taskName)
    {
        EnsureNotTestMode();
        string full = CombineTaskPath(path, taskName);
        WindowsShellService.RunChecked("schtasks.exe", new[] { "/change", "/tn", full, "/disable" }, 5);
    }

    public void DeleteTask(string path, string taskName)
    {
        EnsureNotTestMode();
        string full = CombineTaskPath(path, taskName);
        WindowsShellService.RunChecked("schtasks.exe", new[] { "/delete", "/tn", full, "/f" }, 5);
    }
}
