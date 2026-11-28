using System.Text.Json;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Models;

namespace WinVelo.Core.Engine;

public enum TweakExecutionStatus
{
    Applied,
    Restored,
    Skipped,
    Failed,
    FailedRolledBack,
    FailedRollbackIncomplete,
    Undone
}

public sealed class TweakExecutionResult
{
    public required string TweakId { get; init; }
    public required TweakExecutionStatus Status { get; init; }
    public string? Message { get; init; }

    public string DisplayStatus => Status switch
    {
        TweakExecutionStatus.Applied => "Applied",
        TweakExecutionStatus.Restored => "Restored",
        TweakExecutionStatus.Undone => "Restored",
        TweakExecutionStatus.Skipped => "Skipped",
        TweakExecutionStatus.Failed => "Failed",
        TweakExecutionStatus.FailedRolledBack => "Failed (rolled back)",
        TweakExecutionStatus.FailedRollbackIncomplete => "Failed (rollback incomplete)",
        _ => Status.ToString()
    };

    public bool IsFailure => Status is TweakExecutionStatus.Failed
                                   or TweakExecutionStatus.FailedRolledBack
                                   or TweakExecutionStatus.FailedRollbackIncomplete;
}

public sealed class BatchExecutionReport
{
    public int TotalRequested => Results.Count;
    public int AppliedCount => Results.Count(r => r.Status == TweakExecutionStatus.Applied);
    public int RestoredCount => Results.Count(r => r.Status is TweakExecutionStatus.Restored or TweakExecutionStatus.Undone);
    public int SkippedCount => Results.Count(r => r.Status == TweakExecutionStatus.Skipped);
    public int FailedCount => Results.Count(r => r.IsFailure);
    public int UndoneCount => RestoredCount;
    public bool AllSucceeded => Results.Count > 0 && FailedCount == 0 && SkippedCount == 0;
    public List<TweakExecutionResult> Results { get; } = new();
}

public sealed class TweakRunner
{
    private readonly IEnumerable<IActionHandler> _handlers;
    private readonly ExecutionContext _context;
    private readonly ISystemRestoreService _restoreService;
    private readonly StateDetector _detector;
    private readonly SemaphoreSlim _operationGate = new(1, 1);

    public TweakRunner(
        IEnumerable<IActionHandler> handlers,
        ExecutionContext context,
        ISystemRestoreService restoreService,
        StateDetector detector)
    {
        _handlers = handlers;
        _context = context;
        _restoreService = restoreService;
        _detector = detector;
    }

    public async Task<BatchExecutionReport> ApplyBatchAsync(
        IEnumerable<TweakDefinition> tweaks,
        Func<string, Task<bool>>? onRestorePointPromptAsync = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            using var operation = _context.IsDryRun ? null : await _context.Journal.AcquireOperationAsync(cancellationToken);
            return await ApplyBatchCoreAsync(tweaks, onRestorePointPromptAsync, progress, cancellationToken);
        }
        finally { _operationGate.Release(); }
    }

    private async Task<BatchExecutionReport> ApplyBatchCoreAsync(
        IEnumerable<TweakDefinition> tweaks,
        Func<string, Task<bool>>? onRestorePointPromptAsync,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        BatchExecutionReport report = new();
        List<TweakDefinition> tweakList = tweaks.ToList();

        if (tweakList.Count == 0) return report;

        // Safety Step 1: System Restore Point Creation & Verification
        if (!_context.IsDryRun)
        {
            progress?.Report("Verifying System Protection & Restore Point...");
            bool canProceed = await EnsureSystemRestorePointAsync(onRestorePointPromptAsync);
            if (!canProceed)
            {
                foreach (var t in tweakList)
                {
                    report.Results.Add(new TweakExecutionResult
                    {
                        TweakId = t.Id,
                        Status = TweakExecutionStatus.Skipped,
                        Message = "Skipped by user because Restore Point could not be verified."
                    });
                }
                return report;
            }
        }

        // Safety Step 2: Start Rollback Journal Session
        RollbackJournalSession? session = null;
        if (!_context.IsDryRun)
        {
            session = _context.Journal.StartSession();
        }

        // Safety Step 3: Execute Tweaks Transactionally per Tweak
        foreach (TweakDefinition tweak in tweakList)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                report.Results.Add(new TweakExecutionResult
                {
                    TweakId = tweak.Id,
                    Status = TweakExecutionStatus.Skipped,
                    Message = "Batch cancelled by user."
                });
                continue;
            }

            // Not available on this Windows build or edition: skip instead of writing values Windows ignores.
            var compatibilityIssue = WindowsCompatibility.Check(tweak);
            if (compatibilityIssue != null)
            {
                progress?.Report($"Skipping {tweak.Id}: {compatibilityIssue.Describe()}");
                report.Results.Add(new TweakExecutionResult
                {
                    TweakId = tweak.Id,
                    Status = TweakExecutionStatus.Skipped,
                    Message = "Not available on this Windows version. " + compatibilityIssue.Describe()
                });
                continue;
            }

            // Check if already active
            bool isAlreadyActive = await _detector.IsTweakActiveAsync(tweak, useCache: false);
            if (isAlreadyActive)
            {
                // Nothing is changed, but the current state is journaled. Undo then puts back exactly this state
                // (often a value another tweak set) instead of running the catalog undo, which could switch off
                // that other tweak's setting.
                if (!_context.IsDryRun)
                {
                    RecordAdoptedState(tweak);
                }

                progress?.Report($"Skipping {tweak.Id}: already active.");
                report.Results.Add(new TweakExecutionResult
                {
                    TweakId = tweak.Id,
                    Status = TweakExecutionStatus.Skipped,
                    Message = "Tweak is already active."
                });
                continue;
            }

            progress?.Report($"Applying {tweak.Id}...");
            List<JournalActionRecord> appliedActionsInThisTweak = new();
            bool tweakSuccess = true;
            string? failureReason = null;

            for (int i = 0; i < tweak.Apply.Count; i++)
            {
                ActionItem action = tweak.Apply[i];
                IActionHandler? handler = _handlers.FirstOrDefault(h => h.CanHandle(action.Type));

                if (handler == null)
                {
                    tweakSuccess = false;
                    failureReason = $"No handler found for action type: {action.Type}";
                    break;
                }

                try
                {
                    ActionResult result = handler is IUndoAwareActionHandler undoAware
                        ? await undoAware.ExecuteWithUndoAsync(action, tweak.Id, i, _context, tweak.Undo)
                        : await handler.ExecuteAsync(action, tweak.Id, i, _context);
                    if (result.JournalRecord != null)
                    {
                        appliedActionsInThisTweak.Add(result.JournalRecord);
                    }
                    if (!result.Success)
                    {
                        tweakSuccess = false;
                        failureReason = result.Message ?? "Action execution failed.";
                        break;
                    }

                }
                catch (Exception ex)
                {
                    tweakSuccess = false;
                    failureReason = ex.Message;
                    break;
                }
            }

            if (!tweakSuccess)
            {
                // Transaction rollback for this single tweak
                progress?.Report($"Rolling back partial changes for failed tweak: {tweak.Id}...");
                bool rollbackSucceeded = true;
                var rollbackFailedSteps = new List<string>();

                foreach (var group in GroupRollbackRecords(appliedActionsInThisTweak))
                {
                    var record = group[0];
                    IActionHandler? handler = _handlers.FirstOrDefault(h => h.CanHandle(record.ActionType));
                    if (handler != null)
                    {
                        try
                        {
                            var undoRes = await handler.UndoAsync(record, _context);
                            if (!undoRes.Success)
                            {
                                rollbackSucceeded = false;
                                rollbackFailedSteps.Add(undoRes.Message ?? $"{record.ActionType}:{record.TargetIdentifier}");
                            }
                            else
                            {
                                _context.Journal.MarkRecordsReverted(group);
                            }
                        }
                        catch (Exception ex)
                        {
                            rollbackSucceeded = false;
                            rollbackFailedSteps.Add(ex.Message);
                        }
                    }
                    else
                    {
                        rollbackSucceeded = false;
                        rollbackFailedSteps.Add($"No undo handler for {record.ActionType}.");
                    }
                }

                TweakExecutionStatus status;
                if (appliedActionsInThisTweak.Count == 0)
                {
                    status = TweakExecutionStatus.Failed;
                }
                else
                {
                    status = rollbackSucceeded
                        ? TweakExecutionStatus.FailedRolledBack
                        : TweakExecutionStatus.FailedRollbackIncomplete;
                }

                string finalMessage = failureReason ?? "Tweak execution failed.";
                if (appliedActionsInThisTweak.Count > 0)
                {
                    finalMessage += rollbackSucceeded
                        ? " — Changes were rolled back successfully."
                        : $" — Rollback incomplete: {string.Join("; ", rollbackFailedSteps)}";
                }

                report.Results.Add(new TweakExecutionResult
                {
                    TweakId = tweak.Id,
                    Status = status,
                    Message = finalMessage
                });
            }
            else
            {
                _detector.InvalidateCache(tweak.Id);
                report.Results.Add(new TweakExecutionResult
                {
                    TweakId = tweak.Id,
                    Status = TweakExecutionStatus.Applied
                });
            }
        }

        if (!_context.IsDryRun && session != null)
        {
            _context.Journal.CompleteSession();
        }

        return report;
    }

    public async Task<ActionResult> UndoTweakAsync(TweakDefinition tweak)
    {
        await _operationGate.WaitAsync();
        try
        {
            using var operation = _context.IsDryRun ? null : await _context.Journal.AcquireOperationAsync();
            return await UndoTweakCoreAsync(tweak);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return new ActionResult { Success = false, Message = ex.Message, FailedSteps = new() { ex.Message } };
        }
        finally { _operationGate.Release(); }
    }

    private async Task<ActionResult> UndoTweakCoreAsync(TweakDefinition tweak)
    {
        if (_context.IsDryRun) return ActionResult.Ok("Dry run: no system or journal changes made.");
        var executedSteps = new List<string>();
        var failedSteps = new List<string>();

        bool prevIsUndo = _context.IsUndoOperation;
        _context.IsUndoOperation = true;

        try
        {
            // 1. Check for active (non-reverted) journal records for this tweak
            List<RollbackJournalSession> sessions = _context.Journal.GetAllSessions();
            List<JournalActionRecord> activeRecordsForTweak = sessions
                .SelectMany(s => s.Records)
                .Where(r => r.TweakId == tweak.Id && !r.IsReverted)
                .OrderByDescending(r => r.AppliedAtUtc)
                .ThenByDescending(r => r.ActionIndex)
                .ToList();

            if (activeRecordsForTweak.Count > 0)
            {
                // A. Stateful actions: restore from the journal baseline, in reverse order
                // Exclude PowerShell/Script which don't store baseline data
                var statefulRecords = activeRecordsForTweak
                    .Where(r => !IsStatelessType(r.ActionType))
                    .ToList();

                foreach (JournalActionRecord record in statefulRecords)
                {
                    if (HandOverToNewerTweak(record))
                    {
                        executedSteps.Add($"Kept {record.ActionType} ({record.TargetIdentifier}): another applied tweak still sets it");
                        _context.Journal.MarkRecordsReverted(new[] { record });
                        continue;
                    }

                    IActionHandler? handler = _handlers.FirstOrDefault(h => h.CanHandle(record.ActionType));
                    if (handler != null)
                    {
                        try
                        {
                            var res = await handler.UndoAsync(record, _context);
                            if (res.Success)
                            {
                                executedSteps.Add($"Restored {record.ActionType} ({record.TargetIdentifier}) from journal");
                                // Mark this stateful record reverted immediately so retry after subsequent failure doesn't replay it
                                _context.Journal.MarkRecordsReverted(new[] { record });
                            }
                            else
                            {
                                failedSteps.Add($"Failed to restore {record.ActionType} ({record.TargetIdentifier}): {res.Message}");
                            }
                        }
                        catch (Exception ex)
                        {
                            failedSteps.Add($"Exception restoring {record.ActionType} ({record.TargetIdentifier}): {ex.Message}");
                        }
                    }
                    else
                    {
                        failedSteps.Add($"No undo handler for {record.ActionType}.");
                    }
                }

                var scriptRecords = activeRecordsForTweak.Where(r => IsStatelessType(r.ActionType)).ToList();
                foreach (var group in GroupRollbackRecords(scriptRecords.Where(r => r.UndoActions is { Count: > 0 })))
                {
                    var record = group[0];
                    var handler = _handlers.FirstOrDefault(h => h.CanHandle(record.ActionType));
                    if (handler == null)
                    {
                        failedSteps.Add($"No undo handler for {record.ActionType}.");
                        continue;
                    }
                    try
                    {
                        var result = await handler.UndoAsync(record, _context);
                        if (result.Success)
                        {
                            _context.Journal.MarkRecordsReverted(group);
                            executedSteps.Add($"Executed catalog undo script: {record.ActionType} (saved rollback plan).");
                        }
                        else failedSteps.Add(result.Message ?? "Saved script rollback failed.");
                    }
                    catch (Exception ex) { failedSteps.Add(ex.Message); }
                }
                bool needsCatalogScripts = scriptRecords.Count == 0 || scriptRecords.Any(r => r.UndoActions is not { Count: > 0 });
                if (scriptRecords.Any(r => r.UndoActions is not { Count: > 0 }) && !tweak.Undo.Any(a => IsStatelessType(a.Type)))
                    failedSteps.Add("No rollback script is available for the recorded PowerShell changes.");

                // B. Stateless actions: run matching catalog undo actions of type PowerShell/Script
                // Do NOT run catalog registry/service undo items (the journal already restored their baseline!)
                for (int i = 0; needsCatalogScripts && i < tweak.Undo.Count; i++)
                {
                    ActionItem action = tweak.Undo[i];
                    if (IsStatelessType(action.Type))
                    {
                        IActionHandler? handler = _handlers.FirstOrDefault(h => h.CanHandle(action.Type));
                        if (handler != null)
                        {
                            try
                            {
                                var res = await handler.ExecuteAsync(action, tweak.Id, i, _context);
                                if (res.Success)
                                {
                                    executedSteps.Add($"Executed catalog undo script: {action.Type} (index {i})");
                                }
                                else
                                {
                                    failedSteps.Add($"Catalog undo script failed: {action.Type} (index {i}): {res.Message}");
                                }
                            }
                            catch (Exception ex)
                            {
                                failedSteps.Add($"Catalog undo script exception: {action.Type} (index {i}): {ex.Message}");
                            }
                        }
                        else failedSteps.Add($"No undo handler for {action.Type}.");
                    }
                }
            }
            else
            {
                // 2. Fallback to full catalog undo actions if journal has no active records
                for (int i = 0; i < tweak.Undo.Count; i++)
                {
                    ActionItem action = tweak.Undo[i];
                    IActionHandler? handler = _handlers.FirstOrDefault(h => h.CanHandle(action.Type));
                    if (handler == null)
                    {
                        failedSteps.Add($"No undo handler for {action.Type}.");
                        continue;
                    }
                    if (handler != null)
                    {
                        try
                        {
                            var res = await handler.ExecuteAsync(action, tweak.Id, i, _context);
                            if (res.Success)
                            {
                                executedSteps.Add($"Executed catalog fallback undo: {action.Type} ({action.Operation})");
                            }
                            else
                            {
                                failedSteps.Add($"Catalog fallback undo failed: {action.Type} ({action.Operation}): {res.Message}");
                            }
                        }
                        catch (Exception ex)
                        {
                            failedSteps.Add($"Catalog fallback undo exception: {action.Type} ({action.Operation}): {ex.Message}");
                        }
                    }
                }
            }

            _detector.InvalidateCache(tweak.Id);

            bool success = failedSteps.Count == 0;
            if (success && activeRecordsForTweak.Count > 0)
            {
                _context.Journal.MarkTweakRecordsReverted(tweak.Id);
            }

            // Fallback undo or failed undo must never leave active records or open sessions
            if (_context.Journal.HasActiveSession)
            {
                _context.Journal.CompleteSession();
            }

            string message = success
                ? (activeRecordsForTweak.Count > 0
                    ? $"Restored state from journal ({executedSteps.Count} action(s))."
                    : $"Applied catalog undo fallback ({executedSteps.Count} action(s)).")
                : $"Undo failed with {failedSteps.Count} error(s): {string.Join("; ", failedSteps)}";

            return new ActionResult
            {
                Success = success,
                Message = message,
                ExecutedSteps = executedSteps,
                FailedSteps = failedSteps
            };
        }
        finally
        {
            _context.IsUndoOperation = prevIsUndo;
        }
    }

    public async Task<ActionResult> RollbackSessionAsync(RollbackJournalSession session, IReadOnlyCollection<string>? tweakIds = null)
    {
        await _operationGate.WaitAsync();
        try
        {
            using var operation = _context.IsDryRun ? null : await _context.Journal.AcquireOperationAsync();
            return await RollbackSessionCoreAsync(session, tweakIds);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return new ActionResult { Success = false, Message = ex.Message, FailedSteps = new() { ex.Message } };
        }
        finally { _operationGate.Release(); }
    }

    private async Task<ActionResult> RollbackSessionCoreAsync(RollbackJournalSession session, IReadOnlyCollection<string>? tweakIds)
    {
        if (_context.IsDryRun) return ActionResult.Ok("Dry run: no system or journal changes made.");
        var persistedSession = _context.Journal.GetAllSessions().FirstOrDefault(s => s.SessionId == session.SessionId);
        if (persistedSession == null) return new ActionResult { Success = false, Message = "The journal session no longer exists." };
        session = persistedSession;
        var executedSteps = new List<string>();
        var failedSteps = new List<string>();

        bool prevIsUndo = _context.IsUndoOperation;
        _context.IsUndoOperation = true;

        try
        {
            // Replay records in reverse order (same as undo)
            var recordsToRevert = session.Records
                .Where(r => !r.IsReverted && (tweakIds == null || tweakIds.Contains(r.TweakId, StringComparer.OrdinalIgnoreCase)))
                .OrderByDescending(r => r.AppliedAtUtc)
                .ThenByDescending(r => r.ActionIndex)
                .ToList();

            foreach (var group in GroupRollbackRecords(recordsToRevert))
            {
                var record = group[0];
                if (!IsStatelessType(record.ActionType) && HandOverToNewerTweak(record))
                {
                    executedSteps.Add($"Kept {record.ActionType} ({record.TargetIdentifier}): another applied tweak still sets it");
                    record.IsReverted = true;
                    record.RevertedAtUtc = DateTime.UtcNow;
                    _context.Journal.MarkRecordsReverted(new[] { record });
                    _detector.InvalidateCache(record.TweakId);
                    continue;
                }

                IActionHandler? handler = _handlers.FirstOrDefault(h => h.CanHandle(record.ActionType));
                if (handler != null)
                {
                    try
                    {
                        var res = await handler.UndoAsync(record, _context);
                        if (res.Success)
                        {
                            executedSteps.Add($"Restored {record.ActionType} ({record.TargetIdentifier}) from session {session.SessionId}");
                            foreach (var restored in group)
                            {
                                restored.IsReverted = true;
                                restored.RevertedAtUtc = DateTime.UtcNow;
                            }
                            _context.Journal.MarkRecordsReverted(group);
                        }
                        else
                        {
                            failedSteps.Add($"Failed to restore {record.ActionType} ({record.TargetIdentifier}): {res.Message}");
                        }
                    }
                    catch (Exception ex)
                    {
                        failedSteps.Add($"Exception restoring {record.ActionType} ({record.TargetIdentifier}): {ex.Message}");
                    }
                }
                else
                {
                    failedSteps.Add($"No undo handler for {record.ActionType}.");
                }
                _detector.InvalidateCache(record.TweakId);
            }

            if (failedSteps.Count == 0 && !session.IsCompleted && session.Records.All(r => r.IsReverted))
            {
                _context.Journal.CompleteSession(session.SessionId);
            }

            bool success = failedSteps.Count == 0;
            string message = success
                ? $"Successfully rolled back session {session.SessionId} ({executedSteps.Count} action(s))."
                : $"Session rollback completed with {failedSteps.Count} error(s): {string.Join("; ", failedSteps)}";

            return new ActionResult
            {
                Success = success,
                Message = message,
                ExecutedSteps = executedSteps,
                FailedSteps = failedSteps
            };
        }
        finally
        {
            _context.IsUndoOperation = prevIsUndo;
        }
    }

    public async Task<ActionResult> RollbackAllUnfinishedSessionsAsync()
    {
        var unfinished = _context.Journal.GetUnfinishedSessions();
        if (unfinished.Count == 0)
        {
            return new ActionResult
            {
                Success = true,
                Message = "No unfinished sessions found."
            };
        }

        var allExecuted = new List<string>();
        var allFailed = new List<string>();

        // Revert newest sessions first
        foreach (var session in unfinished.OrderByDescending(s => s.StartedAtUtc))
        {
            var res = await RollbackSessionAsync(session);
            allExecuted.AddRange(res.ExecutedSteps);
            allFailed.AddRange(res.FailedSteps);
            if (!res.Success && res.FailedSteps.Count == 0) allFailed.Add(res.Message ?? "Session rollback failed.");
        }

        bool success = allFailed.Count == 0;
        return new ActionResult
        {
            Success = success,
            Message = success
                ? $"Rolled back {unfinished.Count} unfinished session(s) ({allExecuted.Count} action(s))."
                : $"Rollback had errors in {allFailed.Count} action(s): {string.Join("; ", allFailed)}",
            ExecutedSteps = allExecuted,
            FailedSteps = allFailed
        };
    }

    public void KeepAndCompleteAllUnfinishedSessions()
    {
        var unfinished = _context.Journal.GetUnfinishedSessions();
        foreach (var session in unfinished)
        {
            _context.Journal.CompleteSession(session.SessionId);
        }
    }

    private static bool IsStatelessType(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return false;
        return string.Equals(type, "PowerShell", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(type, "Script", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<List<JournalActionRecord>> GroupRollbackRecords(IEnumerable<JournalActionRecord> records)
    {
        // Restore stateful baselines before scripts that refresh Windows settings. A tweak's saved script plan
        // appears on every write-ahead script record, but must run only once for that plan.
        var ordered = records.OrderBy(r => IsStatelessType(r.ActionType))
            .ThenByDescending(r => r.AppliedAtUtc).ThenByDescending(r => r.ActionIndex);
        return ordered.GroupBy(r => IsStatelessType(r.ActionType) && r.UndoActions is { Count: > 0 }
            ? $"plan:{r.TweakId}:{JsonSerializer.Serialize(r.UndoActions)}"
            : $"record:{r.TweakId}:{r.ActionType}:{r.TargetIdentifier}:{r.AppliedAtUtc:O}:{r.ActionIndex}")
            .Select(g => g.ToList());
    }

    private void RecordAdoptedState(TweakDefinition tweak)
    {
        for (int i = 0; i < tweak.Apply.Count; i++)
        {
            ActionItem action = tweak.Apply[i];
            if (_handlers.FirstOrDefault(h => h.CanHandle(action.Type)) is not IStateCaptureHandler capture) continue;

            JournalActionRecord? record = capture.CaptureCurrentState(action, tweak.Id, i, _context);
            if (record == null) continue;

            // A tweak that already has an active record for this target keeps its original baseline.
            bool alreadyJournaled = _context.Journal.GetAllSessions()
                .SelectMany(s => s.Records)
                .Any(r => !r.IsReverted && r.TweakId == tweak.Id &&
                          string.Equals(r.TargetIdentifier, record.TargetIdentifier, StringComparison.OrdinalIgnoreCase));
            if (!alreadyJournaled)
            {
                _context.Journal.RecordActionWriteAhead(record);
            }
        }
    }

    /// <summary>
    /// Several tweaks can change the same registry value or service (for example "Telemetry - Disable" and
    /// "Disable Advertising ID"). When the record being undone is OLDER than a still-applied record of another
    /// tweak on the same target, restoring it now would switch that other tweak off, and undoing the other tweak
    /// later would "restore" the value this tweak wrote. Instead the value is left alone and its original state is
    /// handed to the next newer record, so whichever tweak is undone last puts back the true original.
    /// Returns true when the restore must be skipped. Undoing the newest record restores normally: its saved value
    /// is what the older tweaks had set.
    /// </summary>
    private bool HandOverToNewerTweak(JournalActionRecord record)
    {
        JournalActionRecord? nextNewer = _context.Journal.GetAllSessions()
            .SelectMany(s => s.Records)
            .Where(r => !r.IsReverted &&
                        !string.Equals(r.TweakId, record.TweakId, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.ActionType, record.ActionType, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(r.TargetIdentifier, record.TargetIdentifier, StringComparison.OrdinalIgnoreCase) &&
                        r.AppliedAtUtc > record.AppliedAtUtc)
            .OrderBy(r => r.AppliedAtUtc)
            .FirstOrDefault();

        if (nextNewer == null) return false;
        return _context.Journal.InheritBaseline(nextNewer, record);
    }

    private async Task<bool> EnsureSystemRestorePointAsync(Func<string, Task<bool>>? onRestorePointPromptAsync)
    {
        if (!_restoreService.IsSystemRestoreEnabled())
        {
            if (onRestorePointPromptAsync != null)
            {
                return await onRestorePointPromptAsync("System Restore is turned off on the system drive. Continue with Registry backup only, or Cancel?");
            }
            return true;
        }

        RestorePointResult createResult = _restoreService.CreateRestorePoint($"WinVelo Session {DateTime.Now:yyyy-MM-dd HH:mm}");
        // The restore service verifies a new sequence number; retention can remove an older point
        // during creation, so the total count does not necessarily increase.
        if (!createResult.Success)
        {
            string reason = createResult.WasThrottledOrSkipped
                ? "Windows restricted creation (24-hour frequency limit)."
                : createResult.ErrorMessage ?? "Windows did not register the new restore point.";

            if (onRestorePointPromptAsync != null)
            {
                return await onRestorePointPromptAsync($"A new System Restore point could not be created ({reason}). You still have Registry (.reg) backup and Rollback Journal. Do you want to continue, or cancel?");
            }
            return true;
        }

        return true;
    }
}
