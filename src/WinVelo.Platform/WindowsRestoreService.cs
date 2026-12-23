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

    private static WinVelo.Core.Models.PowerShellResult Query(string script, int timeoutSeconds = 10)
    {
        EnsureNotTestMode();
        return new WindowsShellService().ExecutePowerShellAsync(script, timeoutSeconds).GetAwaiter().GetResult();
    }

    public bool IsSystemRestoreEnabled()
    {
        EnsureNotTestMode();
        try
        {
            // Existing restore points do not prove protection is enabled. The WMI configuration reports
            // RPSessionInterval=0 when protection is disabled (Microsoft SystemRestoreConfig contract).
            var res = Query("$policy = Get-ItemProperty 'HKLM:\\SOFTWARE\\Policies\\Microsoft\\Windows NT\\SystemRestore' -ErrorAction SilentlyContinue; " +
                "if ($policy.DisableSR -eq 1) { 'False' } else { " +
                "$config = Get-CimInstance -Namespace root/default -ClassName SystemRestoreConfig; " +
                "[bool]($config -and $config.RPSessionInterval -gt 0) }", 10);
            return res.Success && bool.TryParse(res.StdOut.Trim(), out bool enabled) && enabled;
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
            if (!Query($"Enable-ComputerRestore -Drive '{drive}'", 30).Success) return false;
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
            var result = Query("@(Get-ComputerRestorePoint -ErrorAction Stop | Select-Object SequenceNumber, Description, @{Name='CreationTimeString';Expression={if ($_.CreationTime -is [datetime]) { $_.CreationTime.ToString('o') } else { [System.Management.ManagementDateTimeConverter]::ToDateTime($_.CreationTime).ToString('o') }}}, @{Name='RestorePointType';Expression={[string]$_.RestorePointType}}) | ConvertTo-Json -Compress");
            if (!result.Success) return Array.Empty<RestorePointItem>();
            string output = result.StdOut.Trim();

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
