using System;
using System.Threading.Tasks;
using WinVelo.Core.Models;
using WinVelo.Core.Safety;

namespace WinVelo.Core.Engine.Handlers;

public sealed class PowerShellActionHandler : IActionHandler, IUndoAwareActionHandler
{
    public bool CanHandle(string actionType) =>
        actionType.Equals("PowerShell", StringComparison.OrdinalIgnoreCase) ||
        actionType.Equals("Script", StringComparison.OrdinalIgnoreCase);

    public Task<ActionResult> ExecuteAsync(ActionItem action, string tweakId, int actionIndex, ExecutionContext context) =>
        ExecuteWithUndoAsync(action, tweakId, actionIndex, context, Array.Empty<ActionItem>());

    public async Task<ActionResult> ExecuteWithUndoAsync(ActionItem action, string tweakId, int actionIndex,
        ExecutionContext context, IReadOnlyList<ActionItem> undoActions)
    {
        if (string.IsNullOrWhiteSpace(action.Script))
        {
            return new ActionResult { Success = false, Message = "Missing script content." };
        }

        string? blockedByServicingGuard = ServicingGuard.CheckAction(action);
        if (blockedByServicingGuard != null)
        {
            return new ActionResult { Success = false, Message = "Blocked: " + blockedByServicingGuard };
        }


        string targetId = $"powershell://{tweakId}/{actionIndex}";

        var journalRecord = new JournalActionRecord
        {
            TweakId = tweakId,
            ActionIndex = actionIndex,
            ActionType = "PowerShell",
            TargetIdentifier = targetId,
            ExistedBefore = false,
            PreviousData = null,
            UndoActions = undoActions.Where(a => CanHandle(a.Type)).ToList(),
            IsBaseline = true,
            AppliedAtUtc = DateTime.UtcNow
        };

        if (!context.IsDryRun && !context.IsUndoOperation)
        {
            context.Journal.RecordActionWriteAhead(journalRecord);
        }

        if (!context.IsDryRun)
        {
            try
            {
                int timeout = action.TimeoutSeconds.HasValue && action.TimeoutSeconds.Value > 0 ? action.TimeoutSeconds.Value : 60;
                PowerShellResult result = await context.Shell.ExecutePowerShellAsync(action.Script, timeout);
                if (!result.Success)
                {
                    string errorDetail = result.TimedOut
                        ? $"Script timed out after {timeout} seconds."
                        : !string.IsNullOrWhiteSpace(result.StdErr)
                            ? result.StdErr.Trim()
                            : $"Exited with code {result.ExitCode}";
                    return new ActionResult
                    {
                        Success = false,
                        Message = $"PowerShell execution failed: {errorDetail}",
                        JournalRecord = context.IsUndoOperation ? null : journalRecord
                    };
                }

                return new ActionResult
                {
                    Success = true,
                    Message = !string.IsNullOrWhiteSpace(result.StdOut) ? result.StdOut.Trim() : "PowerShell script completed successfully.",
                    JournalRecord = context.IsUndoOperation ? null : journalRecord
                };
            }
            catch (Exception ex)
            {
                return new ActionResult
                {
                    Success = false,
                    Message = $"PowerShell execution failed: {ex.Message}",
                    JournalRecord = context.IsUndoOperation ? null : journalRecord
                };
            }
        }

        return new ActionResult
        {
            Success = true,
            Message = "Dry run: PowerShell script simulated.",
            JournalRecord = journalRecord
        };
    }

    public async Task<ActionResult> UndoAsync(JournalActionRecord record, ExecutionContext context)
    {
        if (context.IsDryRun)
        {
            return new ActionResult { Success = true, Message = "Dry run: PowerShell undo simulated." };
        }

        if (record.UndoActions is { Count: > 0 })
        {
            var undoContext = new ExecutionContext
            {
                Registry = context.Registry, Services = context.Services, Tasks = context.Tasks, Shell = context.Shell,
                Journal = context.Journal, BackupDirectory = context.BackupDirectory, IsDryRun = context.IsDryRun,
                IsUndoOperation = true
            };
            foreach (var action in record.UndoActions)
            {
                if (!CanHandle(action.Type)) return ActionResult.Fail("Invalid script rollback action.");
                var result = await ExecuteAsync(action, record.TweakId, record.ActionIndex, undoContext);
                if (!result.Success) return result;
            }
            return ActionResult.Ok("Executed the saved PowerShell rollback plan.");
        }

        if (!string.IsNullOrWhiteSpace(record.PreviousData))
        {
            try
            {
                PowerShellResult result = await context.Shell.ExecutePowerShellAsync(record.PreviousData, 60);
                if (!result.Success)
                {
                    string errorDetail = result.TimedOut
                        ? "Undo script timed out."
                        : !string.IsNullOrWhiteSpace(result.StdErr)
                            ? result.StdErr.Trim()
                            : $"Exited with code {result.ExitCode}";
                    return new ActionResult { Success = false, Message = $"PowerShell undo failed: {errorDetail}" };
                }

                return new ActionResult
                {
                    Success = true,
                    Message = !string.IsNullOrWhiteSpace(result.StdOut) ? result.StdOut.Trim() : "PowerShell undo completed successfully."
                };
            }
            catch (Exception ex)
            {
                return new ActionResult { Success = false, Message = $"PowerShell undo failed: {ex.Message}" };
            }
        }

        return new ActionResult { Success = false, Message = "No rollback script is saved for this PowerShell action. It has not been reverted." };
    }

    public ActionPreview Preview(ActionItem action, ExecutionContext context)
    {
        string scriptSnippet = action.Script != null && action.Script.Length > 80
            ? action.Script[..77] + "..."
            : action.Script ?? string.Empty;

        return new ActionPreview
        {
            ActionType = "PowerShell",
            Target = "System PowerShell Runtime",
            Operation = action.Operation,
            CurrentState = "Unmodified",
            ProposedState = scriptSnippet
        };
    }
}
