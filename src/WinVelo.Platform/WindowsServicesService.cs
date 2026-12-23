using WinVelo.Core.Interfaces;
using WinVelo.Core.Safety;

namespace WinVelo.Platform;

public sealed class WindowsServicesService : ISystemServicesService
{
    private readonly IShellService _shell;
    public WindowsServicesService() { EnsureNotTestMode(); _shell = new WindowsShellService(); }
    private static void EnsureNotTestMode()
    {
        if (TestModeManager.IsTestMode) throw new InvalidOperationException("Real platform class operation blocked in TEST MODE.");
    }
    private string Checked(string exe, int timeout, params string[] args)
    {
        EnsureNotTestMode();
        return WindowsCommand.RequireSuccess(WindowsCommand.Run(_shell, exe, timeout, args), exe + " " + string.Join(' ', args));
    }
    public bool ServiceExists(string serviceName)
    {
        EnsureNotTestMode();
        var result = WindowsCommand.Run(_shell, "sc.exe", 15, "query", serviceName);
        if (result.ExitCode == 1060) return false;
        WindowsCommand.RequireSuccess(result, "sc query " + serviceName);
        return true;
    }
    public string GetStartupType(string serviceName)
    {
        string output = Checked("sc.exe", 15, "qc", serviceName);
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
        string output = Checked("sc.exe", 15, "query", serviceName);
        if (output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase)) return "Running";
        if (output.Contains("STOPPED", StringComparison.OrdinalIgnoreCase)) return "Stopped";
        return "Unknown";
    }

    public void SetStartupType(string serviceName, string startupType)
    {
        string start = MapStartupTypeToScArg(startupType);
        Checked("sc.exe", 30, "config", serviceName, "start=", start);
        string expected = start switch
        {
            "boot" => "Boot",
            "system" => "System",
            "auto" => "Automatic",
            "demand" => "Manual",
            "disabled" => "Disabled",
            _ => startupType
        };
        if (!string.Equals(GetStartupType(serviceName), expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Windows did not retain the requested startup type: " + serviceName);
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
        if (GetState(serviceName) == "Running") return;
        Checked("net.exe", 90, "start", serviceName);
        if (GetState(serviceName) != "Running") throw new InvalidOperationException("Service did not start: " + serviceName);
    }

    public void StopService(string serviceName)
    {
        if (GetState(serviceName) == "Stopped") return;
        // Stop-Service refuses running dependents unless -Force is explicitly requested.
        // Do not stop unjournaled dependent services through net stop /y.
        string name = serviceName.Replace("'", "''");
        var result = _shell.ExecutePowerShellAsync($"$service=Get-Service -Name '{name}' -ErrorAction Stop | Where-Object {{ $_.ServiceName -eq '{name}' }}; if(-not $service){{throw 'Service not found.'}}; Stop-Service -InputObject $service -ErrorAction Stop", 90).GetAwaiter().GetResult();
        WindowsCommand.RequireSuccess(result, "Stop service " + serviceName);
        if (GetState(serviceName) != "Stopped") throw new InvalidOperationException("Service did not stop: " + serviceName);
    }
}
