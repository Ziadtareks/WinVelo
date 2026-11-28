using System;
using WinVelo.Cli;
using Xunit;

namespace WinVelo.Tests;

[Collection("CliConsoleTests")]
public sealed class CliConfirmationTests
{
    [Theory]
    [InlineData("--tweak", "ui.explorer.show-file-extensions", "--apply")]
    [InlineData("--tweak", "ui.explorer.show-file-extensions", "--undo")]
    [InlineData("--preset", "privacy", "--run")]
    [InlineData("--dns", "dns.cloudflare.standard", "--yes")]
    [InlineData("--update-mode", "Default", "--yes")]
    [InlineData("--fix", "dns_flush", "--yes")]
    [InlineData("--clean", "all", "--yes")]
    public async System.Threading.Tasks.Task DryRunCommands_OnlyPreview(string command, string value, string action)
    {
        var originalOut = Console.Out;
        using var output = new System.IO.StringWriter();
        try
        {
            Console.SetOut(output);
            int code = await Program.Main(new[] { command, value, action, "--dry-run", "--test-mode", "--yes" });
            Assert.Equal(0, code);
            Assert.Contains("[DRY RUN PREVIEW]", output.ToString());
            Assert.DoesNotContain("[EXECUTE]", output.ToString());
        }
        finally { Console.SetOut(originalOut); }
    }

    [Fact]
    public async System.Threading.Tasks.Task SimulationCleaner_DoesNotDeleteFiles()
    {
        string root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WinVeloCleanerIsolation_" + Guid.NewGuid().ToString("N"));
        string local = System.IO.Path.Combine(root, "Local");
        string windows = System.IO.Path.Combine(root, "Windows");
        string temp = System.IO.Path.Combine(root, "Temp");
        string[] folders = { System.IO.Path.Combine(local, "Temp"), System.IO.Path.Combine(local, "CrashDumps"),
            System.IO.Path.Combine(windows, "Temp"), System.IO.Path.Combine(windows, "SoftwareDistribution", "Download"), temp };
        try
        {
            foreach (string folder in folders)
            {
                System.IO.Directory.CreateDirectory(folder);
                System.IO.File.WriteAllText(System.IO.Path.Combine(folder, "keep.txt"), "original");
            }
            var start = new System.Diagnostics.ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true
            };
            start.ArgumentList.Add(typeof(Program).Assembly.Location);
            foreach (string arg in new[] { "--clean", "all", "--test-mode", "--yes" }) start.ArgumentList.Add(arg);
            start.Environment["LOCALAPPDATA"] = local;
            start.Environment["WINDIR"] = windows;
            start.Environment["TEMP"] = temp;
            start.Environment["TMP"] = temp;
            start.Environment["WINVELO_TEST_MODE"] = "1";
            using var process = System.Diagnostics.Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, (await stdout) + (await stderr));
            Assert.All(folders, folder => Assert.True(System.IO.File.Exists(System.IO.Path.Combine(folder, "keep.txt")), folder));
        }
        finally
        {
            if (System.IO.Directory.Exists(root)) System.IO.Directory.Delete(root, true);
        }
    }

    [Fact]
    public void CheckConfirmationGate_WithYesFlag_ReturnsTrue()
    {
        string[] args = new[] { "--preset", "gaming", "--run", "--yes" };
        bool confirmed = Program.CheckConfirmationGate(args, "Test operation");
        Assert.True(confirmed);
    }

    [Fact]
    public void CheckConfirmationGate_WithShortYFlag_ReturnsTrue()
    {
        string[] args = new[] { "--apply", "--tweaks", "essential.activity", "-y" };
        bool confirmed = Program.CheckConfirmationGate(args, "Test operation");
        Assert.True(confirmed);
    }

    [Fact]
    public void CheckConfirmationGate_WithTestMode_ReturnsTrue()
    {
        string[] args = new[] { "--test-mode", "--preset", "gaming", "--run" };
        bool confirmed = Program.CheckConfirmationGate(args, "Test operation");
        Assert.True(confirmed);
    }

    [Fact]
    public void CheckConfirmationGate_WithoutYesOrTestMode_InNonInteractiveEnv_ReturnsFalse()
    {
        // When running in test runner, Console.IsInputRedirected is true
        if (Console.IsInputRedirected)
        {
            string[] args = new[] { "--preset", "gaming", "--run" };
            bool confirmed = Program.CheckConfirmationGate(args, "Real system modification");
            Assert.False(confirmed);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task CliInfoCommand_ValidTweak_OutputsDetailsAndReturnsZero()
    {
        var originalOut = Console.Out;
        using var sw = new System.IO.StringWriter();
        try
        {
            Console.SetOut(sw);
            int exitCode = await Program.Main(new[] { "--info", "ui.explorer.show-file-extensions" });
            Assert.Equal(0, exitCode);

            string output = sw.ToString();
            Assert.Contains("TWEAK INFORMATION: ui.explorer.show-file-extensions", output);
            Assert.Contains("EXACT CHANGES:", output);
            Assert.Contains("HideFileExt = 0 (DWord)", output);
            Assert.Contains("WHAT IT DOES:", output);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }
}
