using System.Diagnostics;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Safety;

namespace WinVelo.Platform;

public sealed class WindowsRestoreService : ISystemRestoreService
{
    public WindowsRestoreService()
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

    public bool IsSystemRestoreEnabled()
    {
        EnsureNotTestMode();
        try
        {
            // Existing restore points do not prove protection is enabled. The WMI configuration reports
            // RPSessionInterval=0 when protection is disabled (Microsoft SystemRestoreConfig contract).
            string output = RunPowerShell("$policy = Get-ItemProperty 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows NT\\SystemRestore' -ErrorAction SilentlyContinue; " +
                "if ($policy.DisableSR -eq 1) { 'False' } else { " +
                "$config = Get-CimInstance -Namespace root/default -ClassName SystemRestoreConfig; " +
                "[bool]($config -and $config.RPSessionInterval -gt 0) }", 10);
            return bool.TryParse(output.Trim(), out bool enabled) && enabled;
        }
        catch
        {
            return false;
        }
    }

    public bool EnableSystemRestore(string drive = "C:\\")
    {
        EnsureNotTestMode();
        if (string.IsNullOrWhiteSpace(drive) || drive.Length != 3 || !char.IsAsciiLetter(drive[0]) || drive[1] != ':' || drive[2] != '\\') return false;
        try
        {
            RunPowerShell($"Enable-ComputerRestore -Drive '{drive}'", 30);
            return IsSystemRestoreEnabled();
        }
        catch
        {
            return false;
        }
    }

    public int GetRestorePointCount()
    {
        EnsureNotTestMode();
        return GetRestorePoints().Count;
    }

    public DateTime? GetLatestRestorePointDate()
    {
        EnsureNotTestMode();
        return GetRestorePoints().FirstOrDefault()?.CreationTime;
    }

    public RestorePointResult CreateRestorePoint(string description)
    {
        EnsureNotTestMode();
        try
        {
            var before = GetRestorePoints();
            int beforeCount = before.Count;

            // The description is a PowerShell single-quoted literal: '' is the only escape it needs.
            string safeDescription = (description ?? "WinVelo").Replace("'", "''").Replace("\r", " ").Replace("\n", " ");
            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add($"$ErrorActionPreference = 'Stop'; Checkpoint-Computer -Description '{safeDescription}' -RestorePointType 'MODIFY_SETTINGS'");

            using var process = Process.Start(startInfo);
            if (process == null)
            {
                return new RestorePointResult { Success = false, ErrorMessage = "PowerShell could not be started.", SequenceNumber = beforeCount };
            }

            // Read both streams while waiting, so a full output pipe can never block the process.
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            // Creating a restore point can take a few minutes on a busy disk.
            if (!process.WaitForExit(TimeSpan.FromMinutes(5)))
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                return new RestorePointResult
                {
                    Success = false,
                    ErrorMessage = "Windows did not finish creating the restore point within 5 minutes.",
                    SequenceNumber = beforeCount
                };
            }

            string error = stderr.GetAwaiter().GetResult().Trim();
            _ = stdout.GetAwaiter().GetResult();
            var after = GetRestorePoints();
            var created = after.FirstOrDefault(p => before.All(old => old.SequenceNumber != p.SequenceNumber));
            bool reallyCreated = created != null;

            // Exit code 0 without a new point: Windows skipped it because one was created in the last 24 hours
            // (SystemRestorePointCreationFrequency). That is not an error; the newest point still protects the PC.
            bool throttled = !reallyCreated && process.ExitCode == 0;
            return new RestorePointResult
            {
                Success = reallyCreated,
                WasThrottledOrSkipped = throttled,
                ErrorMessage = reallyCreated ? null
                    : throttled ? "Windows creates at most one restore point every 24 hours; the most recent one is kept."
                    : (string.IsNullOrWhiteSpace(error) ? $"Restore point not created (exit code {process.ExitCode})." : error),
                SequenceNumber = created?.SequenceNumber ?? 0
            };
        }
        catch (Exception ex)
        {
            return new RestorePointResult
            {
                Success = false,
                WasThrottledOrSkipped = false,
                ErrorMessage = ex.Message,
                SequenceNumber = 0
            };
        }
    }

    public IReadOnlyList<RestorePointItem> GetRestorePoints()
    {
        EnsureNotTestMode();
        try
        {
            string output = RunPowerShell("@(Get-ComputerRestorePoint | Select-Object SequenceNumber, Description, " +
                "@{Name='CreationTimeString';Expression={$_.ConvertToDateTime($_.CreationTime).ToString('o')}}, RestorePointType) | ConvertTo-Json -Compress", 10).Trim();

            if (string.IsNullOrWhiteSpace(output) || output == "null")
            {
                return Array.Empty<RestorePointItem>();
            }

            using var doc = System.Text.Json.JsonDocument.Parse(output);
            var list = new List<RestorePointItem>();

            if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    list.Add(ParseRestorePointElement(el));
                }
            }
            else if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                list.Add(ParseRestorePointElement(doc.RootElement));
            }

            return list.OrderByDescending(r => r.CreationTime ?? DateTime.MinValue).ToList();
        }
        catch
        {
            return Array.Empty<RestorePointItem>();
        }
    }

    private static string RunPowerShell(string script, int timeoutSeconds) =>
        WindowsShellService.RunChecked("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-Command", "$ErrorActionPreference = 'Stop'; " + script }, timeoutSeconds);

    internal static RestorePointItem ParseRestorePointElement(System.Text.Json.JsonElement el)
    {
        long seq = 0;
        if (el.TryGetProperty("SequenceNumber", out var seqProp) && seqProp.TryGetInt64(out var s))
        {
            seq = s;
        }

        string desc = el.TryGetProperty("Description", out var descProp) ? (descProp.GetString() ?? string.Empty) : string.Empty;
        string type = el.TryGetProperty("RestorePointType", out var typeProp) ? typeProp.ToString() : "MODIFY_SETTINGS";

        DateTime? dt = null;
        if (el.TryGetProperty("CreationTimeString", out var dtProp) && DateTime.TryParse(dtProp.GetString(),
            System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsedDt))
        {
            dt = parsedDt;
        }

        return new RestorePointItem
        {
            SequenceNumber = seq,
            Description = desc,
            CreationTime = dt,
            RestorePointType = type
        };
    }
}
