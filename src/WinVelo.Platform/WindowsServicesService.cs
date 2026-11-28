using WinVelo.Core.Interfaces;
using WinVelo.Core.Safety;

namespace WinVelo.Platform;

public sealed class WindowsServicesService : ISystemServicesService
{
    public WindowsServicesService()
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

    public bool ServiceExists(string serviceName)
    {
        EnsureNotTestMode();
        var result = WindowsShellService.RunCoreAsync("sc.exe", new[] { "query", serviceName }, 3,
            CancellationToken.None, null).GetAwaiter().GetResult();
        if (result.ExitCode == 1060) return false; // ERROR_SERVICE_DOES_NOT_EXIST
        if (!result.Success) throw new InvalidOperationException($"Could not query service '{serviceName}': {result.StdErr} {result.StdOut}");
        return true;
    }

    public string GetStartupType(string serviceName)
    {
        EnsureNotTestMode();
        string output = WindowsShellService.RunChecked("sc.exe", new[] { "qc", serviceName }, 3);
        return ParseStartupType(output, serviceName);
    }

    internal static string ParseStartupType(string scQcOutput, string serviceName)
    {
        string? startTypeLine = scQcOutput
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(line => line.Contains("START_TYPE", StringComparison.OrdinalIgnoreCase));
        string text = startTypeLine ?? scQcOutput;

        if (text.Contains("BOOT_START", StringComparison.OrdinalIgnoreCase)) return "Boot";
        if (text.Contains("SYSTEM_START", StringComparison.OrdinalIgnoreCase)) return "System";
        if (text.Contains("AUTO_START", StringComparison.OrdinalIgnoreCase)) return "Automatic";
        if (text.Contains("DEMAND_START", StringComparison.OrdinalIgnoreCase)) return "Manual";
        if (text.Contains("DISABLED", StringComparison.OrdinalIgnoreCase)) return "Disabled";
        throw new InvalidOperationException($"Could not read the startup type of '{serviceName}'.");
    }

    public string GetState(string serviceName)
    {
        EnsureNotTestMode();
        string output = WindowsShellService.RunChecked("sc.exe", new[] { "query", serviceName }, 3);

        if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return "Running";
        if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return "Stopped";
        return "Unknown";
    }

    public void SetStartupType(string serviceName, string startupType)
    {
        EnsureNotTestMode();
        string scStart = MapStartupTypeToScArg(startupType);

        WindowsShellService.RunChecked("sc.exe", new[] { "config", serviceName, "start=", scStart }, 5);
    }

    internal static string MapStartupTypeToScArg(string startupType)
    {
        return (startupType ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "boot" or "boot_start" => "boot",
            "system" or "system_start" => "system",
            "automatic" or "auto" or "auto_start" => "auto",
            "manual" or "demand" or "demand_start" => "demand",
            "disabled" => "disabled",
            _ => throw new ArgumentException("Unsupported service startup type.", nameof(startupType))
        };
    }

    public void StartService(string serviceName)
    {
        EnsureNotTestMode();
        if (GetState(serviceName) == "Running") return;
        WindowsShellService.RunChecked("net.exe", new[] { "start", serviceName }, 10);
    }

    public void StopService(string serviceName)
    {
        EnsureNotTestMode();
        if (GetState(serviceName) == "Stopped") return;
        WindowsShellService.RunChecked("net.exe", new[] { "stop", serviceName, "/y" }, 10);
    }
}
