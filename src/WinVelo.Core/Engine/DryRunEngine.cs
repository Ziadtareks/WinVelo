using WinVelo.Core.Models;
using WinVelo.Core.Utilities;

namespace WinVelo.Core.Engine;

public sealed class TweakPreview
{
    public required string TweakId { get; init; }
    public required string Name { get; init; }
    public required string Risk { get; init; }
    public List<ActionPreview> Actions { get; init; } = new();
}

public sealed class DryRunEngine
{
    private readonly IEnumerable<IActionHandler> _handlers;
    private readonly ExecutionContext _context;

    public DryRunEngine(IEnumerable<IActionHandler> handlers, ExecutionContext context)
    {
        _handlers = handlers;
        _context = context;
    }

    public List<TweakPreview> GeneratePreview(IEnumerable<TweakDefinition> tweaks, bool isUndo = false)
    {
        List<TweakPreview> previews = new();

        foreach (TweakDefinition tweak in tweaks)
        {
            TweakPreview preview = new()
            {
                TweakId = tweak.Id,
                Name = tweak.Name,
                Risk = tweak.Risk
            };

            foreach (ActionItem action in isUndo ? tweak.Undo : tweak.Apply)
            {
                IActionHandler? handler = _handlers.FirstOrDefault(h => h.CanHandle(action.Type));
                if (handler != null)
                {
                    try
                    {
                        preview.Actions.Add(handler.Preview(action, _context));
                    }
                    catch (Exception ex)
                    {
                        preview.Actions.Add(CreateUnavailablePreview(action, ex));
                    }
                }
            }

            previews.Add(preview);
        }

        return previews;
    }

    private static ActionPreview CreateUnavailablePreview(ActionItem action, Exception ex)
    {
        string detail = string.IsNullOrWhiteSpace(ex.Message)
            ? ex.GetType().Name
            : ex.Message.Replace('\r', ' ').Replace('\n', ' ').Trim();

        return new ActionPreview
        {
            ActionType = string.IsNullOrWhiteSpace(action.Type) ? "Unknown" : action.Type,
            Target = FormatActionTarget(action),
            Operation = action.Operation,
            CurrentState = $"Unavailable (error: {detail})",
            ProposedState = FormatProposedState(action)
        };
    }

    private static string FormatActionTarget(ActionItem action)
    {
        if (action.Type.Equals("Registry", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("Policy", StringComparison.OrdinalIgnoreCase))
        {
            var (hive, key) = RegistryPathHelper.Normalize(action.Hive ?? string.Empty, action.Key ?? string.Empty);
            string valName = action.ValueName ?? string.Empty;
            return $"{hive}\\{key}\\{(string.IsNullOrEmpty(valName) ? "@" : valName)}";
        }

        if (action.Type.Equals("Service", StringComparison.OrdinalIgnoreCase))
        {
            return action.ServiceName ?? string.Empty;
        }

        if (action.Type.Equals("ScheduledTask", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("Task", StringComparison.OrdinalIgnoreCase))
        {
            string path = action.TaskPath ?? "\\";
            return $"{path}\\{action.TaskName}";
        }

        if (action.Type.Equals("File", StringComparison.OrdinalIgnoreCase))
        {
            return action.AllowedRoot ?? string.Empty;
        }

        if (action.Type.Equals("PowerShell", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("Script", StringComparison.OrdinalIgnoreCase))
        {
            return "System PowerShell Runtime";
        }

        return action.Key
            ?? action.ServiceName
            ?? action.TaskName
            ?? action.AllowedRoot
            ?? action.FeatureName
            ?? action.PackagePattern
            ?? action.PathPattern
            ?? "(Unknown target)";
    }

    private static string? FormatProposedState(ActionItem action)
    {
        if (action.Type.Equals("Registry", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("Policy", StringComparison.OrdinalIgnoreCase))
        {
            return action.Operation == "Set" ? action.Data?.ToString() : "(Deleted)";
        }

        if (action.Type.Equals("Service", StringComparison.OrdinalIgnoreCase))
        {
            return action.StartupType ?? action.Operation;
        }

        if (action.Type.Equals("File", StringComparison.OrdinalIgnoreCase))
        {
            return "Cleaned";
        }

        if (action.Type.Equals("PowerShell", StringComparison.OrdinalIgnoreCase) ||
            action.Type.Equals("Script", StringComparison.OrdinalIgnoreCase))
        {
            return action.Script != null && action.Script.Length > 80
                ? action.Script[..77] + "..."
                : action.Script ?? string.Empty;
        }

        return action.Operation;
    }
}
