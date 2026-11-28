using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using WinVelo.Cli;
using WinVelo.Core.Engine;
using WinVelo.Core.Engine.Handlers;
using WinVelo.Core.Engine.Runners;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Models;
using WinVelo.Core.Operations;
using WinVelo.Core.Safety;
using WinVelo.Modules.Config;
using WinVelo.Platform;
using WinVelo.Simulation;
using Xunit;

namespace WinVelo.Tests;

[Collection("CliConsoleTests")]
public sealed class FinalBoundaryRepairTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public FinalBoundaryRepairTests()
    {
        TestModeManager.EnableTestMode();
    }

    public void Dispose()
    {
        foreach (string dir in _tempDirs)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    private string CreateTempDir(string prefix)
    {
        string path = Path.Combine(Path.GetTempPath(), $"WinVelo_{prefix}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _tempDirs.Add(path);
        return path;
    }

    [Theory]
    [InlineData("--tweak", "ui.explorer.show-file-extensions")]
    [InlineData("--tweaks", "ui.explorer.show-file-extensions")]
    [InlineData("--TWEAK", "ui.explorer.show-file-extensions")]
    [InlineData("--recover", "rollback")]
    [InlineData("--recover", "keep")]
    [InlineData("--RECOVER", "rollback")]
    [InlineData("--self-test", "--level")]
    [InlineData("--health-check", "--restore")]
    [InlineData("--preset", "--run")]
    public void IsModifyingCommand_RecognizesDefaultModifyingTweakAndRecoverFlags(string arg1, string arg2)
    {
        Assert.True(Program.IsModifyingCommand(new[] { arg1, arg2 }));
    }

    [Theory]
    [InlineData("--list")]
    [InlineData("--info", "ui.explorer.show-file-extensions")]
    [InlineData("--detect-all")]
    [InlineData("--health-check")]
    [InlineData("--preset", "privacy")]
    [InlineData("--feature", "TelnetClient")]
    [InlineData("--config", "profile.json")]
    [InlineData("--dry-run")]
    public void IsModifyingCommand_ReturnsFalseForReadOnlyAndPreviewCommands(params string[] args)
    {
        Assert.False(Program.IsModifyingCommand(args));
    }

    [Fact]
    public async Task HandleUnfinishedSessions_DefaultModifyingTweak_TriggersRecoveryDetection()
    {
        string journalDir = CreateTempDir("cli_default_tweak_recovery");
        var journal = new RollbackJournalManager(journalDir);
        var registry = new FakeRegistryService();
        var services = new FakeServicesService();
        var tasks = new FakeTaskSchedulerService();
        var shell = new FakeShellService();
        var restore = new FakeRestoreService();

        var session = journal.StartSession("test");
        journal.RecordActionWriteAhead(new JournalActionRecord
        {
            TweakId = "privacy.interrupted.tweak",
            ActionIndex = 0,
            ActionType = "Registry",
            TargetIdentifier = @"HKCU\Software\WinVeloTest\Flag",
            ExistedBefore = false,
            AppliedAtUtc = DateTime.UtcNow
        });

        var context = new Core.Engine.ExecutionContext
        {
            Registry = registry,
            Services = services,
            Tasks = tasks,
            Shell = shell,
            Journal = journal,
            IsDryRun = false
        };
        var handlers = new List<IActionHandler>
        {
            new RegistryActionHandler(),
            new ServiceActionHandler(),
            new TaskActionHandler(),
            new FileActionHandler(),
            new PowerShellActionHandler()
        };
        var runner = new TweakRunner(handlers, context, restore, new StateDetector(registry, services, tasks));

        string[] args = new[] { "--tweak", "ui.explorer.show-file-extensions", "--test-mode", "--yes" };
        Assert.True(Program.IsModifyingCommand(args));

        var originalOut = Console.Out;
        using var sw = new StringWriter();
        try
        {
            Console.SetOut(sw);
            int? exitCode = await Program.HandleUnfinishedSessionsAsync(
                args,
                journal,
                runner,
                isDryRun: false,
                isRun: Program.IsModifyingCommand(args),
                isInputRedirected: true);
            Assert.Equal(1, exitCode);
            string output = sw.ToString();
            Assert.Contains("[WARNING] Unfinished session(s) detected", output);
            Assert.Contains("privacy.interrupted.tweak", output);
            Assert.Contains("--recover rollback", output);
            Assert.Single(journal.GetUnfinishedSessions());
            Assert.NotEmpty(session.SessionId);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public async Task HandleUnfinishedSessions_RollbackFailure_ReturnsNonZeroExitCode()
    {
        string journalDir = CreateTempDir("cli_recover_fail");
        var journal = new RollbackJournalManager(journalDir);
        var innerRegistry = new FakeRegistryService();
        innerRegistry.SetValue("HKLM", @"Software\WinVeloProtected", "Locked", 1, "DWord");
        var throwingRegistry = new FaultyRegistryService(
            innerRegistry,
            throwOnWriteKey: @"Software\WinVeloProtected",
            writeError: new UnauthorizedAccessException("Access denied by TrustedInstaller"));

        var services = new FakeServicesService();
        var tasks = new FakeTaskSchedulerService();
        var shell = new FakeShellService();
        var restore = new FakeRestoreService();

        journal.StartSession("test");
        journal.RecordActionWriteAhead(new JournalActionRecord
        {
            TweakId = "security.locked.tweak",
            ActionIndex = 0,
            ActionType = "Registry",
            TargetIdentifier = @"HKLM\Software\WinVeloProtected\Locked",
            ExistedBefore = true,
            PreviousValueKind = "DWord",
            PreviousData = "0",
            AppliedAtUtc = DateTime.UtcNow
        });

        var context = new Core.Engine.ExecutionContext
        {
            Registry = throwingRegistry,
            Services = services,
            Tasks = tasks,
            Shell = shell,
            Journal = journal,
            IsDryRun = false
        };
        var handlers = new List<IActionHandler> { new RegistryActionHandler() };
        var runner = new TweakRunner(handlers, context, restore, new StateDetector(throwingRegistry, services, tasks));

        var originalOut = Console.Out;
        using var sw = new StringWriter();
        try
        {
            Console.SetOut(sw);
            int? exitCode = await Program.HandleUnfinishedSessionsAsync(
                new[] { "--recover", "rollback", "--yes" },
                journal,
                runner,
                isDryRun: false,
                isRun: true);

            Assert.Equal(1, exitCode);
            string output = sw.ToString();
            Assert.Contains("[RECOVERY ERROR]", output);
            Assert.Single(journal.GetUnfinishedSessions());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public async Task HandleUnfinishedSessions_RollbackSuccessWithExtraFlags_ReturnsZeroAndCompletesSession()
    {
        string journalDir = CreateTempDir("cli_recover_ok");
        var journal = new RollbackJournalManager(journalDir);
        var registry = new FakeRegistryService();
        registry.SetValue("HKCU", @"Software\WinVeloRecoverOk", "Setting", 1, "DWord");

        var services = new FakeServicesService();
        var tasks = new FakeTaskSchedulerService();
        var shell = new FakeShellService();
        var restore = new FakeRestoreService();

        journal.StartSession("test");
        journal.RecordActionWriteAhead(new JournalActionRecord
        {
            TweakId = "ui.recover.ok",
            ActionIndex = 0,
            ActionType = "Registry",
            TargetIdentifier = @"HKCU\Software\WinVeloRecoverOk\Setting",
            ExistedBefore = true,
            PreviousValueKind = "DWord",
            PreviousData = "0",
            AppliedAtUtc = DateTime.UtcNow
        });

        var context = new Core.Engine.ExecutionContext
        {
            Registry = registry,
            Services = services,
            Tasks = tasks,
            Shell = shell,
            Journal = journal,
            IsDryRun = false
        };
        var runner = new TweakRunner(new List<IActionHandler> { new RegistryActionHandler() }, context, restore, new StateDetector(registry, services, tasks));

        var originalOut = Console.Out;
        using var sw = new StringWriter();
        try
        {
            Console.SetOut(sw);
            int? exitCode = await Program.HandleUnfinishedSessionsAsync(
                new[] { "--recover", "rollback", "--test-mode", "--yes" },
                journal,
                runner,
                isDryRun: false,
                isRun: true);

            Assert.Equal(0, exitCode);
            Assert.Equal(0, registry.GetValue("HKCU", @"Software\WinVeloRecoverOk", "Setting"));
            Assert.Empty(journal.GetUnfinishedSessions());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Theory]
    [InlineData("rollback", "Would roll back 1 pending action(s)")]
    [InlineData("keep", "Would keep current system state")]
    public async Task HandleUnfinishedSessions_DryRun_PreviewsUnfinishedSessionsWithoutMutating(string mode, string expectedPlan)
    {
        string journalDir = CreateTempDir($"cli_recover_dryrun_{mode}");
        var journal = new RollbackJournalManager(journalDir);
        var registry = new FakeRegistryService();
        registry.SetValue("HKCU", @"Software\WinVeloDryRunRecover", "Val", 1, "DWord");

        var services = new FakeServicesService();
        var tasks = new FakeTaskSchedulerService();
        var shell = new FakeShellService();
        var restore = new FakeRestoreService();

        var session = journal.StartSession("test");
        journal.RecordActionWriteAhead(new JournalActionRecord
        {
            TweakId = "ui.unfinished.preview",
            ActionIndex = 0,
            ActionType = "Registry",
            TargetIdentifier = @"HKCU\Software\WinVeloDryRunRecover\Val",
            ExistedBefore = true,
            PreviousValueKind = "DWord",
            PreviousData = "0",
            AppliedAtUtc = DateTime.UtcNow
        });

        var context = new Core.Engine.ExecutionContext
        {
            Registry = registry,
            Services = services,
            Tasks = tasks,
            Shell = shell,
            Journal = journal,
            IsDryRun = true
        };
        var runner = new TweakRunner(new List<IActionHandler> { new RegistryActionHandler() }, context, restore, new StateDetector(registry, services, tasks));

        var originalOut = Console.Out;
        using var sw = new StringWriter();
        try
        {
            Console.SetOut(sw);
            int? exitCode = await Program.HandleUnfinishedSessionsAsync(
                new[] { "--recover", mode, "--dry-run", "--test-mode" },
                journal,
                runner,
                isDryRun: true,
                isRun: true);

            Assert.Equal(0, exitCode);
            string output = sw.ToString();
            Assert.Contains("[DRY RUN PREVIEW]", output);
            Assert.DoesNotContain("No unfinished sessions found to recover", output);
            Assert.Contains(session.SessionId, output);
            Assert.Contains("ui.unfinished.preview", output);
            Assert.Contains(expectedPlan, output);
            if (mode == "rollback")
            {
                Assert.Contains(@"HKCU\Software\WinVeloDryRunRecover\Val", output);
            }

            // Must not mutate registry or mark session complete
            Assert.Equal(1, registry.GetValue("HKCU", @"Software\WinVeloDryRunRecover", "Val"));
            Assert.Single(journal.GetUnfinishedSessions());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    public async Task SelfTest_DryRunPreserved_WriteMarkdownReportUsesModeIsolatedReportsNotCwd_AndCompareRegistryValueRemoved()
    {
        // 1. CompareRegistryValue was unused and removed
        MethodInfo? removedMethod = typeof(Program).GetMethod(
            "CompareRegistryValue",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.Null(removedMethod);

        // 2. Self-test dry-run preserved
        var originalOut = Console.Out;
        using (var sw = new StringWriter())
        {
            try
            {
                Console.SetOut(sw);
                int dryCode = await Program.Main(new[] { "--self-test", "--dry-run", "--test-mode" });
                Assert.Equal(0, dryCode);
                Assert.Contains("[DRY RUN PREVIEW]", sw.ToString());
            }
            finally
            {
                Console.SetOut(originalOut);
            }
        }

        // 3. WriteMarkdownReport writes to mode-isolated Reports dir, never current working directory
        string originalCwd = Directory.GetCurrentDirectory();
        string tempCwd = CreateTempDir("selftest_cwd");
        try
        {
            Directory.SetCurrentDirectory(tempCwd);
            TestModeManager.EnableTestMode();

            var items = new List<SelfTestReportItem>
            {
                new()
                {
                    Index = 1,
                    Id = "ui.explorer.show-file-extensions",
                    Name = "Show File Extensions",
                    Category = "UI",
                    ApplyVerified = true,
                    UndoVerified = true,
                    Passed = true
                }
            };

            string reportPath = Program.WriteMarkdownReport(items, 1);
            string expectedPath = Path.Combine(WinVeloStoragePaths.GetStorageRoot(true), "Reports", "self-test-results.md");

            Assert.Equal(Path.GetFullPath(expectedPath), Path.GetFullPath(reportPath));
            Assert.True(File.Exists(reportPath));
            Assert.Contains("ui.explorer.show-file-extensions", File.ReadAllText(reportPath));
            Assert.False(File.Exists(Path.Combine(tempCwd, "self-test-results.md")));
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
        }
    }

    [Fact]
    public void DryRunEngine_PerActionReadError_DisplaysUnavailableAndPreservesOtherPreviews()
    {
        var innerRegistry = new FakeRegistryService();
        innerRegistry.SetValue("HKCU", @"Software\WinVeloPreviewGood", "GoodVal", 7, "DWord");
        var faultyRegistry = new FaultyRegistryService(
            innerRegistry,
            throwOnReadKey: @"Software\WinVeloPreviewBroken",
            readError: new UnauthorizedAccessException("Key read denied"));

        var innerServices = new FakeServicesService();
        innerServices.RegisterService("GoodSvc", "Automatic", "Running");
        var faultyServices = new FaultyServicesService(
            innerServices,
            throwOnService: "BrokenSvc",
            error: new InvalidOperationException("sc.exe query failed"));

        var context = new Core.Engine.ExecutionContext
        {
            Registry = faultyRegistry,
            Services = faultyServices,
            Tasks = new FakeTaskSchedulerService(),
            Shell = new FakeShellService(),
            Journal = new RollbackJournalManager(CreateTempDir("dryrun_err_journal")),
            IsDryRun = true
        };

        var engine = new DryRunEngine(
            new List<IActionHandler>
            {
                new RegistryActionHandler(),
                new ServiceActionHandler(),
                new TaskActionHandler(),
                new FileActionHandler(),
                new PowerShellActionHandler()
            },
            context);

        var tweak1 = new TweakDefinition
        {
            Id = "test.mixed.errors",
            Name = "Mixed Preview",
            Risk = "Safe",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKCU",
                    Key = @"Software\WinVeloPreviewBroken",
                    ValueName = "BrokenVal",
                    Operation = "Set",
                    Data = JsonDocument.Parse("1").RootElement
                },
                new()
                {
                    Type = "Registry",
                    Hive = "HKCU",
                    Key = @"Software\WinVeloPreviewGood",
                    ValueName = "GoodVal",
                    Operation = "Set",
                    Data = JsonDocument.Parse("0").RootElement
                },
                new()
                {
                    Type = "Service",
                    ServiceName = "BrokenSvc",
                    Operation = "SetStartup",
                    StartupType = "Manual"
                }
            }
        };

        var tweak2 = new TweakDefinition
        {
            Id = "test.second.healthy",
            Name = "Second Healthy Tweak",
            Risk = "Safe",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "Service",
                    ServiceName = "GoodSvc",
                    Operation = "SetStartup",
                    StartupType = "Disabled"
                }
            }
        };

        List<TweakPreview> previews = engine.GeneratePreview(new[] { tweak1, tweak2 });

        Assert.Equal(2, previews.Count);
        Assert.Equal(3, previews[0].Actions.Count);

        var brokenReg = previews[0].Actions[0];
        Assert.Contains("Unavailable", brokenReg.CurrentState ?? string.Empty);
        Assert.Contains("Key read denied", brokenReg.CurrentState ?? string.Empty);
        Assert.Contains("WinVeloPreviewBroken", brokenReg.Target);
        Assert.Equal("1", brokenReg.ProposedState);

        var goodReg = previews[0].Actions[1];
        Assert.Equal("7", goodReg.CurrentState);
        Assert.Equal("0", goodReg.ProposedState);

        var brokenSvc = previews[0].Actions[2];
        Assert.Contains("Unavailable", brokenSvc.CurrentState ?? string.Empty);
        Assert.Contains("sc.exe query failed", brokenSvc.CurrentState ?? string.Empty);
        Assert.Equal("BrokenSvc", brokenSvc.Target);
        Assert.Equal("Manual", brokenSvc.ProposedState);

        var goodSvc = Assert.Single(previews[1].Actions);
        Assert.Equal("Automatic", goodSvc.CurrentState);
        Assert.Equal("Disabled", goodSvc.ProposedState);
    }

    [Fact]
    public async Task BackupManager_PerActionReadFailure_ContinuesOtherBackupsAndExposesWarningsAndIncompleteStatus()
    {
        string backupRoot = CreateTempDir("backup_partial");
        var innerRegistry = new FakeRegistryService();
        innerRegistry.SetValue("HKCU", @"Software\WinVeloBackupGood", "KeepMe", 42, "DWord");
        var faultyRegistry = new FaultyRegistryService(
            innerRegistry,
            throwOnReadKey: @"Software\WinVeloBackupDenied",
            readError: new UnauthorizedAccessException("Registry ACL denied"));

        var innerServices = new FakeServicesService();
        innerServices.RegisterService("GoodBackupSvc", "Automatic", "Running");
        var faultyServices = new FaultyServicesService(
            innerServices,
            throwOnService: "DeniedBackupSvc",
            error: new InvalidOperationException("Service query access denied"));

        var manager = new BackupManager(faultyRegistry, faultyServices, new FakeRestoreService(), backupRoot);

        var tweakWithFailures = new TweakDefinition
        {
            Id = "backup.partial.tweak",
            Apply = new List<ActionItem>
            {
                new() { Type = "Registry", Hive = "HKCU", Key = @"Software\WinVeloBackupDenied", ValueName = "Secret", Operation = "Set" },
                new() { Type = "Registry", Hive = "HKCU", Key = @"Software\WinVeloBackupGood", ValueName = "KeepMe", Operation = "Set" },
                new() { Type = "Service", ServiceName = "DeniedBackupSvc", Operation = "SetStartup", StartupType = "Manual" },
                new() { Type = "Service", ServiceName = "GoodBackupSvc", Operation = "SetStartup", StartupType = "Disabled" }
            }
        };

        string snapshotDir = await manager.CreateSnapshotAsync(new[] { tweakWithFailures }, "Partial snapshot test");
        Assert.True(Directory.Exists(snapshotDir));
        string jsonPath = Path.Combine(snapshotDir, "snapshot.json");
        Assert.True(File.Exists(jsonPath));

        // Explicit manager-level incomplete & warning exposure
        Assert.True(manager.LastSnapshotIncomplete);
        Assert.NotNull(manager.LastSnapshotInfo);
        Assert.True(manager.LastSnapshotInfo!.IsIncomplete);
        Assert.Contains("Incomplete: 2 warnings", manager.LastSnapshotInfo.Description);
        Assert.Equal(2, manager.LastSnapshotInfo.ItemCount);
        Assert.Equal(2, manager.LastSnapshotWarnings.Count);
        Assert.Contains(manager.LastSnapshotWarnings, w => w.Contains("WinVeloBackupDenied") && w.Contains("Registry ACL denied"));
        Assert.Contains(manager.LastSnapshotWarnings, w => w.Contains("DeniedBackupSvc") && w.Contains("Service query access denied"));

        // Persisted metadata & GetAvailableBackups exposure
        var persisted = JsonSerializer.Deserialize<BackupSnapshotMetadata>(File.ReadAllText(jsonPath));
        Assert.NotNull(persisted);
        Assert.True(persisted!.IsIncomplete);
        Assert.Equal(2, persisted.Warnings.Count);
        Assert.Equal(2, persisted.Items.Count);

        var listed = Assert.Single(manager.GetAvailableBackups());
        Assert.True(listed.IsIncomplete);
        Assert.Contains("Incomplete: 2 warnings", listed.Description);
        Assert.Equal(2, listed.Warnings.Count);
        Assert.Equal(2, listed.ItemCount);

        // Other backed-up items still restore cleanly
        innerRegistry.SetValue("HKCU", @"Software\WinVeloBackupGood", "KeepMe", 99, "DWord");
        innerServices.SetStartupType("GoodBackupSvc", "Disabled");

        var progressMessages = new List<string>();
        bool restored = await manager.RestoreBackupAsync(listed.Id, progressMessages.Add);
        Assert.True(restored);
        Assert.Contains(progressMessages, m => m.Contains("[WARN]") && m.Contains("incomplete"));
        Assert.Equal(42, innerRegistry.GetValue("HKCU", @"Software\WinVeloBackupGood", "KeepMe"));
        Assert.Equal("Automatic", innerServices.GetStartupType("GoodBackupSvc"));
    }

    [Fact]
    public async Task BackupManager_CleanSnapshot_IsNotMarkedIncomplete()
    {
        string backupRoot = CreateTempDir("backup_clean");
        var registry = new FakeRegistryService();
        registry.SetValue("HKCU", @"Software\WinVeloBackupClean", "Val", 1, "DWord");
        var manager = new BackupManager(registry, new FakeServicesService(), new FakeRestoreService(), backupRoot);

        var tweak = new TweakDefinition
        {
            Id = "backup.clean.tweak",
            Apply = new List<ActionItem>
            {
                new() { Type = "Registry", Hive = "HKCU", Key = @"Software\WinVeloBackupClean", ValueName = "Val", Operation = "Set" }
            }
        };

        await manager.CreateSnapshotAsync(new[] { tweak });
        Assert.False(manager.LastSnapshotIncomplete);
        Assert.Empty(manager.LastSnapshotWarnings);
        var listed = Assert.Single(manager.GetAvailableBackups());
        Assert.False(listed.IsIncomplete);
        Assert.Empty(listed.Warnings);
    }

    [Theory]
    [InlineData("        START_TYPE         : 0   BOOT_START", "Boot", "boot")]
    [InlineData("        START_TYPE         : 1   SYSTEM_START", "System", "system")]
    [InlineData("        START_TYPE         : 2   AUTO_START", "Automatic", "auto")]
    [InlineData("        START_TYPE         : 2   AUTO_START  (DELAYED)", "Automatic", "auto")]
    [InlineData("        START_TYPE         : 3   DEMAND_START", "Manual", "demand")]
    [InlineData("        START_TYPE         : 4   DISABLED", "Disabled", "disabled")]
    public void WindowsServicesService_ParsesAndMapsAllStartupTypesIncludingBootAndSystem(
        string startTypeLine,
        string expectedParsed,
        string expectedScArg)
    {
        string scQcOutput = $"""
            [SC] QueryServiceConfig SUCCESS

            SERVICE_NAME: TestDriver
                    TYPE               : 1  KERNEL_DRIVER
            {startTypeLine}
                    ERROR_CONTROL      : 1  NORMAL
                    DISPLAY_NAME       : Sample Driver (Not Disabled)
            """;

        string parsed = WindowsServicesService.ParseStartupType(scQcOutput, "TestDriver");
        Assert.Equal(expectedParsed, parsed);

        string scArg = WindowsServicesService.MapStartupTypeToScArg(parsed);
        Assert.Equal(expectedScArg, scArg);
    }

    [Fact]
    public void WindowsServicesService_InvalidStartupType_Throws()
    {
        Assert.Throws<InvalidOperationException>(() =>
            WindowsServicesService.ParseStartupType("START_TYPE : 99 UNKNOWN_TYPE", "BadSvc"));
        Assert.Throws<ArgumentException>(() =>
            WindowsServicesService.MapStartupTypeToScArg("InvalidMode"));
    }

    [Fact]
    public async Task FixService_DismSfc_RunsDismFirstAndChecksExitCodeBeforeSfc()
    {
        var shell = new FakeShellService();
        var fixService = new FixService(shell);

        var dismFix = Assert.Single(fixService.GetAvailableFixes(), f => f.Id == "dism_sfc");
        int dismIndex = dismFix.Script.IndexOf("DISM /Online /Cleanup-Image /RestoreHealth", StringComparison.OrdinalIgnoreCase);
        int sfcIndex = dismFix.Script.IndexOf("sfc /scannow", StringComparison.OrdinalIgnoreCase);
        int exitCheckIndex = dismFix.Script.IndexOf("$LASTEXITCODE -ne 0", StringComparison.OrdinalIgnoreCase);

        Assert.True(dismIndex >= 0, "DISM command missing from dism_sfc script.");
        Assert.True(sfcIndex > dismIndex, "DISM must run before sfc /scannow.");
        Assert.True(exitCheckIndex > dismIndex && exitCheckIndex < sfcIndex,
            "dism_sfc script must check DISM $LASTEXITCODE before running sfc /scannow.");

        // Verify failure propagation when DISM exits non-zero
        shell.ScriptResultFactory = (script, _) => new PowerShellResult
        {
            ExitCode = 87,
            StdOut = string.Empty,
            StdErr = "DISM failed with code 87",
            TimedOut = false,
            Duration = TimeSpan.FromMilliseconds(5)
        };

        var report = await fixService.RunFixAsync("dism_sfc", new OperationRunner());
        Assert.Equal(1, report.FailedCount);
        var item = Assert.Single(report.Results);
        Assert.Equal(OperationItemStatus.Failed, item.Status);
        Assert.Contains("DISM failed with code 87", item.Reason);
    }

    private sealed class FaultyRegistryService : IRegistryService
    {
        private readonly IRegistryService _inner;
        private readonly string? _throwOnReadKey;
        private readonly Exception? _readError;
        private readonly string? _throwOnWriteKey;
        private readonly Exception? _writeError;

        public FaultyRegistryService(
            IRegistryService inner,
            string? throwOnReadKey = null,
            Exception? readError = null,
            string? throwOnWriteKey = null,
            Exception? writeError = null)
        {
            _inner = inner;
            _throwOnReadKey = throwOnReadKey;
            _readError = readError;
            _throwOnWriteKey = throwOnWriteKey;
            _writeError = writeError;
        }

        private void CheckRead(string key)
        {
            if (_throwOnReadKey != null && key.Contains(_throwOnReadKey, StringComparison.OrdinalIgnoreCase))
            {
                throw _readError ?? new UnauthorizedAccessException("Read error");
            }
        }

        private void CheckWrite(string key)
        {
            if (_throwOnWriteKey != null && key.Contains(_throwOnWriteKey, StringComparison.OrdinalIgnoreCase))
            {
                throw _writeError ?? new UnauthorizedAccessException("Write error");
            }
        }

        public bool KeyExists(string hive, string key) { CheckRead(key); return _inner.KeyExists(hive, key); }
        public bool ValueExists(string hive, string key, string valueName) { CheckRead(key); return _inner.ValueExists(hive, key, valueName); }
        public object? GetValue(string hive, string key, string valueName) { CheckRead(key); return _inner.GetValue(hive, key, valueName); }
        public string? GetValueKind(string hive, string key, string valueName) { CheckRead(key); return _inner.GetValueKind(hive, key, valueName); }
        public void SetValue(string hive, string key, string valueName, object data, string valueKind) { CheckWrite(key); _inner.SetValue(hive, key, valueName, data, valueKind); }
        public void DeleteValue(string hive, string key, string valueName) { CheckWrite(key); _inner.DeleteValue(hive, key, valueName); }
        public void DeleteKey(string hive, string key) { CheckWrite(key); _inner.DeleteKey(hive, key); }
        public void CreateKey(string hive, string key) { CheckWrite(key); _inner.CreateKey(hive, key); }
        public string ExportRegBackup(string hive, string key, string backupFolder) { CheckRead(key); return _inner.ExportRegBackup(hive, key, backupFolder); }
        public IEnumerable<string> GetValueNames(string hive, string key) { CheckRead(key); return _inner.GetValueNames(hive, key); }
        public IEnumerable<string> GetSubKeyNames(string hive, string key) { CheckRead(key); return _inner.GetSubKeyNames(hive, key); }
    }

    private sealed class FaultyServicesService : ISystemServicesService
    {
        private readonly ISystemServicesService _inner;
        private readonly string _throwOnService;
        private readonly Exception _error;

        public FaultyServicesService(ISystemServicesService inner, string throwOnService, Exception error)
        {
            _inner = inner;
            _throwOnService = throwOnService;
            _error = error;
        }

        private void Check(string serviceName)
        {
            if (string.Equals(serviceName, _throwOnService, StringComparison.OrdinalIgnoreCase))
            {
                throw _error;
            }
        }

        public bool ServiceExists(string serviceName) { Check(serviceName); return _inner.ServiceExists(serviceName); }
        public string GetStartupType(string serviceName) { Check(serviceName); return _inner.GetStartupType(serviceName); }
        public string GetState(string serviceName) { Check(serviceName); return _inner.GetState(serviceName); }
        public void SetStartupType(string serviceName, string startupType) { Check(serviceName); _inner.SetStartupType(serviceName, startupType); }
        public void StartService(string serviceName) { Check(serviceName); _inner.StartService(serviceName); }
        public void StopService(string serviceName) { Check(serviceName); _inner.StopService(serviceName); }
    }
}
