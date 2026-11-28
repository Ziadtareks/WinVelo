using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using WinVelo.Core.Engine;
using WinVelo.Core.Engine.Handlers;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Models;
using WinVelo.Simulation;
using Xunit;

namespace WinVelo.Tests.EngineTests;

public sealed class UndoEngineTests : IDisposable
{
    private readonly string _tempJournalDir;
    private readonly FakeRegistryService _fakeRegistry;
    private readonly FakeServicesService _fakeServices;
    private readonly FakeTaskSchedulerService _fakeTasks;
    private readonly FakeRestoreService _fakeRestore;
    private readonly FakeShellService _fakeShell;
    private readonly RollbackJournalManager _journal;
    private readonly StateDetector _detector;
    private readonly List<IActionHandler> _handlers;
    private readonly Core.Engine.ExecutionContext _context;
    private readonly TweakRunner _runner;

    public UndoEngineTests()
    {
        _tempJournalDir = Path.Combine(Path.GetTempPath(), "WinVeloUndoTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempJournalDir);

        _fakeRegistry = new FakeRegistryService();
        _fakeServices = new FakeServicesService();
        _fakeTasks = new FakeTaskSchedulerService();
        _fakeRestore = new FakeRestoreService();
        _fakeShell = new FakeShellService();

        _journal = new RollbackJournalManager(_tempJournalDir);
        _detector = new StateDetector(_fakeRegistry, _fakeServices, _fakeTasks);

        _handlers = new List<IActionHandler>
        {
            new RegistryActionHandler(),
            new ServiceActionHandler(),
            new TaskActionHandler(),
            new FileActionHandler(),
            new PowerShellActionHandler()
        };

        _context = new Core.Engine.ExecutionContext
        {
            Registry = _fakeRegistry,
            Services = _fakeServices,
            Tasks = _fakeTasks,
            Shell = _fakeShell,
            Journal = _journal,
            IsDryRun = false,
            BackupDirectory = _tempJournalDir
        };

        _runner = new TweakRunner(_handlers, _context, _fakeRestore, _detector);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempJournalDir))
            {
                Directory.Delete(_tempJournalDir, true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task Apply_Undo_Apply_Undo_CapturesFreshBaselineAndAvoidsStaleReplay()
    {
        // 1. Initial system state: Registry value is 100
        _fakeRegistry.SetValue("HKCU", @"Software\WinVeloTest", "TestParam", 100, "DWord");

        var tweak = new TweakDefinition
        {
            Id = "test.lifecycle",
            Name = "Lifecycle Test",
            Category = "Test",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKCU",
                    Key = @"Software\WinVeloTest",
                    ValueName = "TestParam",
                    ValueKind = "DWord",
                    Data = JsonDocument.Parse("200").RootElement,
                    Operation = "Set"
                }
            },
            Undo = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKCU",
                    Key = @"Software\WinVeloTest",
                    ValueName = "TestParam",
                    ValueKind = "DWord",
                    Data = JsonDocument.Parse("999").RootElement, // Stale/catalog default, should NOT overwrite journal baseline!
                    Operation = "Set"
                }
            }
        };

        // --- FIRST APPLY ---
        var applyReport1 = await _runner.ApplyBatchAsync(new[] { tweak });
        Assert.Equal(1, applyReport1.AppliedCount);
        Assert.Equal(200, _fakeRegistry.GetValue("HKCU", @"Software\WinVeloTest", "TestParam"));

        // --- FIRST UNDO ---
        var undoResult1 = await _runner.UndoTweakAsync(tweak);
        Assert.True(undoResult1.Success);
        // Restored exact initial baseline 100, NOT the catalog undo value 999
        Assert.Equal(100, _fakeRegistry.GetValue("HKCU", @"Software\WinVeloTest", "TestParam"));
        Assert.NotEmpty(undoResult1.ExecutedSteps);

        // Verify journal records are now marked reverted
        var allSessions = _journal.GetAllSessions();
        var records = allSessions.SelectMany(s => s.Records).Where(r => r.TweakId == tweak.Id).ToList();
        Assert.All(records, r => Assert.True(r.IsReverted));

        // --- EXTERNAL STATE CHANGE ---
        // Suppose user or another app changed the setting to 300
        _fakeRegistry.SetValue("HKCU", @"Software\WinVeloTest", "TestParam", 300, "DWord");

        // --- SECOND APPLY ---
        // Must capture 300 as the new fresh baseline, not the stale 100
        var applyReport2 = await _runner.ApplyBatchAsync(new[] { tweak });
        Assert.Equal(1, applyReport2.AppliedCount);
        Assert.Equal(200, _fakeRegistry.GetValue("HKCU", @"Software\WinVeloTest", "TestParam"));

        // --- SECOND UNDO ---
        var undoResult2 = await _runner.UndoTweakAsync(tweak);
        Assert.True(undoResult2.Success);
        // Must restore the second baseline 300!
        Assert.Equal(300, _fakeRegistry.GetValue("HKCU", @"Software\WinVeloTest", "TestParam"));
    }

    [Fact]
    public async Task Undo_StatefulAndStatelessHybrid_RestoresRegistryFromJournalAndRunsPowerShellScript()
    {
        _fakeRegistry.SetValue("HKLM", @"Software\WinVeloTest", "Flag", 10, "DWord");

        var tweak = new TweakDefinition
        {
            Id = "test.hybrid",
            Name = "Hybrid Test",
            Category = "Test",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKLM",
                    Key = @"Software\WinVeloTest",
                    ValueName = "Flag",
                    ValueKind = "DWord",
                    Data = JsonDocument.Parse("20").RootElement,
                    Operation = "Set"
                },
                new()
                {
                    Type = "PowerShell",
                    Script = "Write-Output 'Applying hybrid tweak'",
                    Operation = "Run"
                }
            },
            Undo = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKLM",
                    Key = @"Software\WinVeloTest",
                    ValueName = "Flag",
                    ValueKind = "DWord",
                    Data = JsonDocument.Parse("555").RootElement, // Catalog fallback (must not overwrite journal baseline 10)
                    Operation = "Set"
                },
                new()
                {
                    Type = "PowerShell",
                    Script = "Write-Output 'Reinstalling component via PowerShell undo'",
                    Operation = "Run"
                }
            }
        };

        // Apply
        var applyReport = await _runner.ApplyBatchAsync(new[] { tweak });
        Assert.Equal(1, applyReport.AppliedCount);
        Assert.Equal(20, _fakeRegistry.GetValue("HKLM", @"Software\WinVeloTest", "Flag"));

        // Undo
        var undoResult = await _runner.UndoTweakAsync(tweak);
        Assert.True(undoResult.Success);

        // Registry must be restored to 10 (journal baseline), not 555
        Assert.Equal(10, _fakeRegistry.GetValue("HKLM", @"Software\WinVeloTest", "Flag"));

        // ExecutedSteps must contain both the journal restore and the catalog script execution
        Assert.Contains(undoResult.ExecutedSteps, s => s.Contains("Restored Registry") && s.Contains("from journal"));
        Assert.Contains(undoResult.ExecutedSteps, s => s.Contains("Executed catalog undo script: PowerShell"));
    }

    [Fact]
    public async Task Undo_WithoutPriorJournal_FallsBackToCatalogUndoActions()
    {
        _fakeRegistry.SetValue("HKCU", @"Software\WinVeloTest", "FallbackFlag", 0, "DWord");

        var tweak = new TweakDefinition
        {
            Id = "test.nojournal",
            Name = "No Journal Test",
            Category = "Test",
            Apply = new List<ActionItem>(),
            Undo = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKCU",
                    Key = @"Software\WinVeloTest",
                    ValueName = "FallbackFlag",
                    ValueKind = "DWord",
                    Data = JsonDocument.Parse("42").RootElement,
                    Operation = "Set"
                }
            }
        };

        // Undo directly without applying first (no journal exists)
        var undoResult = await _runner.UndoTweakAsync(tweak);
        Assert.True(undoResult.Success);
        Assert.Equal(42, _fakeRegistry.GetValue("HKCU", @"Software\WinVeloTest", "FallbackFlag"));
        Assert.Contains(undoResult.ExecutedSteps, s => s.Contains("Executed catalog fallback undo"));
    }

    [Fact]
    public async Task Apply_PartialFailure_RollsBackSuccessfullyAndReportsFailedRolledBack()
    {
        _fakeRegistry.SetValue("HKLM", @"Software\WinVeloTest", "PreExisting", 7, "DWord");

        var handlers = new List<IActionHandler>(_handlers)
        {
            new FaultyHandler(failOnExecute: true, failOnUndo: false)
        };
        var runner = new TweakRunner(handlers, _context, _fakeRestore, _detector);

        var tweak = new TweakDefinition
        {
            Id = "test.partial.rollback",
            Name = "Partial Rollback Test",
            Category = "Test",
            Apply = new List<ActionItem>
            {
                // Action 1: Sets registry (will succeed)
                new()
                {
                    Type = "Registry",
                    Hive = "HKLM",
                    Key = @"Software\WinVeloTest",
                    ValueName = "PreExisting",
                    ValueKind = "DWord",
                    Data = JsonDocument.Parse("99").RootElement,
                    Operation = "Set"
                },
                // Action 2: Faulty handler (will fail)
                new()
                {
                    Type = "FaultyAction",
                    Operation = "Execute"
                }
            }
        };

        var report = await runner.ApplyBatchAsync(new[] { tweak });

        Assert.Equal(1, report.FailedCount);
        Assert.Equal(0, report.AppliedCount);

        var res = report.Results.First();
        Assert.Equal(TweakExecutionStatus.FailedRolledBack, res.Status);
        Assert.Equal("Failed (rolled back)", res.DisplayStatus);
        Assert.Contains("rolled back successfully", res.Message);

        // Registry value should have been rolled back to original 7
        Assert.Equal(7, _fakeRegistry.GetValue("HKLM", @"Software\WinVeloTest", "PreExisting"));
    }

    [Fact]
    public async Task Apply_PartialFailure_RollbackFails_ReportsFailedRollbackIncomplete()
    {
        _fakeRegistry.SetValue("HKLM", @"Software\WinVeloTest", "PreExisting", 7, "DWord");

        var handlers = new List<IActionHandler>
        {
            new FaultyHandler(failOnExecute: false, failOnUndo: true), // Step 1 succeeds on execute, fails on undo
            new FaultyHandler2(failOnExecute: true) // Step 2 fails on execute
        };
        var runner = new TweakRunner(handlers, _context, _fakeRestore, _detector);

        var tweak = new TweakDefinition
        {
            Id = "test.incomplete.rollback",
            Name = "Incomplete Rollback Test",
            Category = "Test",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "FaultyAction",
                    Operation = "Execute"
                },
                new()
                {
                    Type = "FaultyAction2",
                    Operation = "Execute"
                }
            }
        };

        var report = await runner.ApplyBatchAsync(new[] { tweak });

        Assert.Equal(1, report.FailedCount);
        var res = report.Results.First();
        Assert.Equal(TweakExecutionStatus.FailedRollbackIncomplete, res.Status);
        Assert.Empty(_journal.GetUnfinishedSessions());
        Assert.True(Assert.Single(_journal.GetAllSessions()).IsCompleted);
        Assert.Equal("Failed (rollback incomplete)", res.DisplayStatus);
        Assert.Contains("Rollback incomplete", res.Message);
        Assert.Contains(_journal.GetAllSessions().SelectMany(s => s.Records),
            r => r.ActionType == "FaultyAction" && !r.IsReverted);
    }

    [Fact]
    public async Task FallbackUndo_PreAppliedWithoutJournal_ApplyAndUndoRestoresOriginalDefault()
    {
        // (a) tweak pre-applied with no journal -> fallback undo -> apply -> undo: final state must equal original default
        const string hive = "HKCU";
        const string key = @"Software\Test\FallbackTweak";
        const string valName = "Setting";

        var tweak = new TweakDefinition
        {
            Id = "test.fallback.lifecycle",
            Name = "Fallback Lifecycle Tweak",
            Category = "system",
            Risk = "Safe",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = hive,
                    Key = key,
                    ValueName = valName,
                    Operation = "Set",
                    ValueKind = "DWord",
                    Data = JsonSerializer.SerializeToElement(1)
                }
            },
            Undo = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = hive,
                    Key = key,
                    ValueName = valName,
                    Operation = "Set",
                    ValueKind = "DWord",
                    Data = JsonSerializer.SerializeToElement(0)
                }
            }
        };

        // 1. Tweak is pre-applied with no journal
        _fakeRegistry.SetValue(hive, key, valName, 1, "DWord");
        Assert.Empty(_journal.GetAllSessions());

        // 2. Fallback undo runs without creating baseline records or open sessions
        var undo1 = await _runner.UndoTweakAsync(tweak);
        Assert.True(undo1.Success);
        Assert.Equal(0, _fakeRegistry.GetValue(hive, key, valName));
        Assert.Empty(_journal.GetUnfinishedSessions());
        // Verify no baseline records were created
        Assert.Null(_journal.FindExistingBaselineRecord(tweak.Id, $"{hive}\\{key}\\{valName}"));

        // 3. User applies tweak -> should capture fresh baseline (0)
        var applyReport = await _runner.ApplyBatchAsync(new[] { tweak });
        Assert.Equal(1, applyReport.AppliedCount);
        Assert.Equal(1, _fakeRegistry.GetValue(hive, key, valName));

        // 4. User undos tweak -> must restore true baseline (0), NOT 1
        var undo2 = await _runner.UndoTweakAsync(tweak);
        Assert.True(undo2.Success);
        Assert.Equal(0, _fakeRegistry.GetValue(hive, key, valName));
    }

    [Fact]
    public async Task Undo_WithFailingPowerShellStep_RetryDoesNotReplayStaleRecords()
    {
        // (b) apply -> undo with a failing PowerShell step -> retry the undo: no stale records are replayed
        const string hive = "HKCU";
        const string key = @"Software\Test\StaleRetry";
        const string valName = "Config";

        var tweak = new TweakDefinition
        {
            Id = "test.stale.retry",
            Name = "Stale Retry Tweak",
            Category = "system",
            Risk = "Safe",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = hive,
                    Key = key,
                    ValueName = valName,
                    Operation = "Set",
                    ValueKind = "DWord",
                    Data = JsonSerializer.SerializeToElement(1)
                }
            },
            Undo = new List<ActionItem>
            {
                new()
                {
                    Type = "PowerShell",
                    Script = "Exit 1"
                }
            }
        };

        // Initial default is 0
        _fakeRegistry.SetValue(hive, key, valName, 0, "DWord");

        // 1. Apply tweak
        var applyReport = await _runner.ApplyBatchAsync(new[] { tweak });
        Assert.Equal(1, applyReport.AppliedCount);
        Assert.Equal(1, _fakeRegistry.GetValue(hive, key, valName));

        // 2. Undo with failing PowerShell step
        _fakeShell.ScriptResultFactory = (_, _) => new PowerShellResult
        {
            ExitCode = 1,
            StdOut = string.Empty,
            StdErr = "Simulated PS failure",
            TimedOut = false,
            Duration = TimeSpan.FromMilliseconds(5)
        };

        var undo1 = await _runner.UndoTweakAsync(tweak);
        Assert.False(undo1.Success);

        // Registry action was restored to baseline (0) and marked reverted
        Assert.Equal(0, _fakeRegistry.GetValue(hive, key, valName));

        // 3. User modifies registry externally to 999
        _fakeRegistry.SetValue(hive, key, valName, 999, "DWord");

        // 4. Configure PowerShell to succeed and retry the undo
        _fakeShell.ScriptResultFactory = null;
        var undo2 = await _runner.UndoTweakAsync(tweak);
        Assert.True(undo2.Success);

        // Registry value must still be 999 because the already-reverted stateful record was NOT replayed
        Assert.Equal(999, _fakeRegistry.GetValue(hive, key, valName));
    }

    [Fact]
    public async Task Undo_LeavesNoUnfinishedSessions()
    {
        // (c) the journal has no unfinished sessions after any undo
        var tweak = new TweakDefinition
        {
            Id = "test.undo.clean.session",
            Name = "Clean Session Tweak",
            Category = "system",
            Risk = "Safe",
            Apply = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKCU",
                    Key = @"Software\Test\Session",
                    ValueName = "Val",
                    Operation = "Set",
                    ValueKind = "DWord",
                    Data = JsonSerializer.SerializeToElement(1)
                }
            },
            Undo = new List<ActionItem>
            {
                new()
                {
                    Type = "Registry",
                    Hive = "HKCU",
                    Key = @"Software\Test\Session",
                    ValueName = "Val",
                    Operation = "Set",
                    ValueKind = "DWord",
                    Data = JsonSerializer.SerializeToElement(0)
                }
            }
        };

        // Fallback undo
        await _runner.UndoTweakAsync(tweak);
        Assert.Empty(_journal.GetUnfinishedSessions());

        // Apply then undo
        await _runner.ApplyBatchAsync(new[] { tweak });
        Assert.Empty(_journal.GetUnfinishedSessions());

        await _runner.UndoTweakAsync(tweak);
        Assert.Empty(_journal.GetUnfinishedSessions());
    }

    [Fact]
    public async Task SelectiveSessionRollback_PreservesInheritedBaselineAndIgnoresStaleCard()
    {
        const string key = @"Software\WinVeloSharedBaseline";
        _fakeRegistry.SetValue("HKCU", key, "Value", 0, "DWord");
        TweakDefinition Make(string id, int value) => new()
        {
            Id = id, Apply = new() { new() { Type = "Registry", Hive = "HKCU", Key = key,
                ValueName = "Value", Operation = "Set", ValueKind = "DWord", Data = JsonSerializer.SerializeToElement(value) } }
        };
        await _runner.ApplyBatchAsync(new[] { Make("test.shared.a", 1), Make("test.shared.b", 2) });
        var staleCard = Assert.Single(_journal.GetAllSessions());

        Assert.True((await _runner.RollbackSessionAsync(staleCard, new[] { "test.shared.a" })).Success);
        Assert.Equal(2, _fakeRegistry.GetValue("HKCU", key, "Value"));
        Assert.True((await _runner.RollbackSessionAsync(staleCard, new[] { "test.shared.b" })).Success);
        Assert.Equal(0, _fakeRegistry.GetValue("HKCU", key, "Value"));
        Assert.All(Assert.Single(_journal.GetAllSessions()).Records, record => Assert.True(record.IsReverted));
        Assert.True((await _runner.RollbackSessionAsync(staleCard)).Success);
        Assert.Equal(0, _fakeRegistry.GetValue("HKCU", key, "Value"));
    }

    [Fact]
    public async Task SessionRollback_RunsPersistedScriptUndoOnceAfterReopeningJournal()
    {
        var tweak = new TweakDefinition
        {
            Id = "test.script.session", Name = "Script session",
            Apply = new() { new() { Type = "PowerShell", Script = "apply one" }, new() { Type = "PowerShell", Script = "apply two" } },
            Undo = new() { new() { Type = "PowerShell", Script = "undo one" }, new() { Type = "PowerShell", Script = "undo two" } }
        };
        await _runner.ApplyBatchAsync(new[] { tweak });
        _fakeShell.ExecutedScripts.Clear();
        var reopened = new RollbackJournalManager(_tempJournalDir);
        var session = Assert.Single(reopened.GetAllSessions());

        var result = await _runner.RollbackSessionAsync(session);

        Assert.True(result.Success, result.Message);
        Assert.Equal(new[] { "undo one", "undo two" }, _fakeShell.ExecutedScripts);
        Assert.All(reopened.GetAllSessions().Single().Records, record => Assert.True(record.IsReverted));
    }

    [Fact]
    public async Task SessionRollback_WithoutScriptUndoKeepsTheRecordAndReportsFailure()
    {
        await _runner.ApplyBatchAsync(new[] { new TweakDefinition
        {
            Id = "test.script.irreversible", Apply = new() { new() { Type = "PowerShell", Script = "apply" } }
        } });
        var result = await _runner.RollbackSessionAsync(_journal.GetAllSessions().Single());
        Assert.False(result.Success);
        Assert.False(_journal.GetAllSessions().Single().Records.Single().IsReverted);
    }

    [Fact]
    public async Task DryRunUndo_LeavesSystemAndJournalUnchanged()
    {
        var tweak = new TweakDefinition
        {
            Id = "test.dry.undo", Apply = new() { new() { Type = "Registry", Hive = "HKCU", Key = @"Software\WinVeloDryUndo", ValueName = "Value", Operation = "Set", ValueKind = "DWord", Data = JsonSerializer.SerializeToElement(1) } }
        };
        await _runner.ApplyBatchAsync(new[] { tweak });
        var session = _journal.GetAllSessions().Single();
        string path = Path.Combine(_tempJournalDir, $"session-{session.SessionId}.json");
        string before = File.ReadAllText(path);
        var dryContext = new Core.Engine.ExecutionContext
        {
            Registry = _fakeRegistry, Services = _fakeServices, Tasks = _fakeTasks, Shell = _fakeShell,
            Journal = _journal, IsDryRun = true
        };
        var dryRunner = new TweakRunner(_handlers, dryContext, _fakeRestore, _detector);
        Assert.True((await dryRunner.UndoTweakAsync(tweak)).Success);
        Assert.True((await dryRunner.RollbackSessionAsync(session)).Success);
        Assert.Equal(1, _fakeRegistry.GetValue("HKCU", @"Software\WinVeloDryUndo", "Value"));
        Assert.Equal(before, File.ReadAllText(path));
    }

    [Fact]
    public async Task CancelledQueuedBatch_DoesNotReplaceTheRunningSession()
    {
        var pausing = new PausingHandler();
        var runner = new TweakRunner(new[] { pausing }, _context, _fakeRestore, _detector);
        var tweak = new TweakDefinition { Id = "test.concurrent", Apply = new() { new() { Type = "Pause" } } };
        var running = runner.ApplyBatchAsync(new[] { tweak });
        await pausing.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ApplyBatchAsync(new[] { tweak },
                cancellationToken: new System.Threading.CancellationToken(true)));
            Assert.Single(_journal.GetAllSessions());
        }
        finally { pausing.Continue.TrySetResult(true); }
        await running;
        Assert.True(_journal.GetAllSessions().Single().IsCompleted);
    }

    private sealed class PausingHandler : IActionHandler
    {
        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool CanHandle(string actionType) => actionType == "Pause";
        public async Task<ActionResult> ExecuteAsync(ActionItem action, string tweakId, int actionIndex, Core.Engine.ExecutionContext context)
        {
            var record = new JournalActionRecord { TweakId = tweakId, ActionType = "Pause", TargetIdentifier = "pause" };
            context.Journal.RecordActionWriteAhead(record);
            Entered.TrySetResult(true);
            await Continue.Task;
            return new ActionResult { Success = true, JournalRecord = record };
        }
        public Task<ActionResult> UndoAsync(JournalActionRecord record, Core.Engine.ExecutionContext context) => Task.FromResult(ActionResult.Ok());
        public ActionPreview Preview(ActionItem action, Core.Engine.ExecutionContext context) => new();
    }

    private sealed class FaultyHandler : IActionHandler
    {
        private readonly bool _failOnExecute;
        private readonly bool _failOnUndo;

        public FaultyHandler(bool failOnExecute, bool failOnUndo)
        {
            _failOnExecute = failOnExecute;
            _failOnUndo = failOnUndo;
        }

        public bool CanHandle(string actionType) => actionType == "FaultyAction";

        public Task<ActionResult> ExecuteAsync(ActionItem action, string tweakId, int actionIndex, Core.Engine.ExecutionContext context)
        {
            var record = new JournalActionRecord
            {
                TweakId = tweakId,
                ActionIndex = actionIndex,
                ActionType = "FaultyAction",
                TargetIdentifier = "faulty://target",
                IsBaseline = true
            };
            context.Journal.RecordActionWriteAhead(record);

            if (_failOnExecute)
            {
                return Task.FromResult(ActionResult.Fail("Simulated execute failure"));
            }
            return Task.FromResult(new ActionResult { Success = true, JournalRecord = record });
        }

        public Task<ActionResult> UndoAsync(JournalActionRecord record, Core.Engine.ExecutionContext context)
        {
            if (_failOnUndo)
            {
                return Task.FromResult(ActionResult.Fail("Simulated rollback undo failure"));
            }
            return Task.FromResult(ActionResult.Ok());
        }

        public ActionPreview Preview(ActionItem action, Core.Engine.ExecutionContext context)
        {
            return new ActionPreview { ActionType = "FaultyAction", Target = "Faulty" };
        }
    }

    private sealed class FaultyHandler2 : IActionHandler
    {
        private readonly bool _failOnExecute;

        public FaultyHandler2(bool failOnExecute)
        {
            _failOnExecute = failOnExecute;
        }

        public bool CanHandle(string actionType) => actionType == "FaultyAction2";

        public Task<ActionResult> ExecuteAsync(ActionItem action, string tweakId, int actionIndex, Core.Engine.ExecutionContext context)
        {
            if (_failOnExecute)
            {
                return Task.FromResult(ActionResult.Fail("Simulated second action failure"));
            }
            return Task.FromResult(ActionResult.Ok());
        }

        public Task<ActionResult> UndoAsync(JournalActionRecord record, Core.Engine.ExecutionContext context)
        {
            return Task.FromResult(ActionResult.Ok());
        }

        public ActionPreview Preview(ActionItem action, Core.Engine.ExecutionContext context)
        {
            return new ActionPreview { ActionType = "FaultyAction2", Target = "Faulty2" };
        }
    }
}
