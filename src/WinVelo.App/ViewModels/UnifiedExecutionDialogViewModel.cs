using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinVelo.Core.Engine.Runners;
using WinVelo.Core.Models;
using WinVelo.Core.Operations;
using WinVelo.Core.Safety;
using WinVelo.Modules.Tweaks;
using WinVelo.App.Localization;

namespace WinVelo.App.ViewModels;

public sealed partial class ExecutionResultItemModel : ObservableObject
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string StatusText { get; init; }
    public required string StatusBg { get; init; }
    public required string StatusFg { get; init; }
    public string? Reason { get; init; }
    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);
}

public sealed partial class PreviewSubcategoryGroup : ObservableObject
{
    public required string Subcategory { get; init; }
    public ObservableCollection<ProfilePreviewItemModel> Items { get; } = new();

    public string TotalCountText => LocalizationManager.T("{0} tweak{1}", Items.Count, (Items.Count == 1 ? "" : "s"));

    public Action? OnSelectionChanged { get; set; }

    [RelayCommand]
    public void SelectAll()
    {
        bool changed = false;
        foreach (var item in Items)
        {
            if (item.IsSelectable && !item.IsSelected)
            {
                item.IsSelected = true;
                changed = true;
            }
        }
        if (changed)
        {
            OnSelectionChanged?.Invoke();
        }
    }

    [RelayCommand]
    public void SelectNone()
    {
        bool changed = false;
        foreach (var item in Items)
        {
            if (item.IsSelectable && item.IsSelected)
            {
                item.IsSelected = false;
                changed = true;
            }
        }
        if (changed)
        {
            OnSelectionChanged?.Invoke();
        }
    }
}

public sealed class ExcludedPreviewItemModel
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Reason { get; init; }
}

public sealed partial class UnifiedExecutionDialogViewModel : ObservableObject
{
    // PREVIEW DIALOG PROPERTIES
    [ObservableProperty]
    private bool _isPreviewOpen;

    [ObservableProperty]
    private string _previewTitle = LocalizationManager.T("Preview Changes");

    [ObservableProperty]
    private string _previewDescription = string.Empty;

    [ObservableProperty]
    private string _previewNotice = string.Empty;

    [ObservableProperty]
    private string _previewConfirmText = LocalizationManager.T("Confirm & Apply");

    [ObservableProperty]
    private bool _isPreviewLoading;

    [ObservableProperty]
    private bool _isUndo;

    [ObservableProperty]
    private string _previewSummaryText = string.Empty;

    [ObservableProperty]
    private bool _hasExcludedItems;

    [ObservableProperty]
    private bool _isExcludedSectionOpen;

    [ObservableProperty]
    private string _excludedSectionHeader = LocalizationManager.T("Not included");

    public string ExcludedChevronText => IsExcludedSectionOpen ? LocalizationManager.T("▲ Hide") : LocalizationManager.T("▼ Show");

    partial void OnIsExcludedSectionOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(ExcludedChevronText));
    }

    [RelayCommand]
    public void ToggleExcludedSection()
    {
        IsExcludedSectionOpen = !IsExcludedSectionOpen;
    }

    public ObservableCollection<ProfilePreviewItemModel> PreviewItems { get; } = new();
    public ObservableCollection<PreviewSubcategoryGroup> ItemGroups { get; } = new();
    public ObservableCollection<ExcludedPreviewItemModel> ExcludedItems { get; } = new();
    public ObservableCollection<IrreversibleItemModel> SelectedIrreversibleItems { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmPreview))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmPreviewCommand))]
    private bool _requiresIrreversibleAcknowledgement;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanConfirmPreview))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmPreviewCommand))]
    private bool _isIrreversibleAcknowledged;

    [ObservableProperty]
    private string _irreversibleWarningHeader = LocalizationManager.T("Irreversible Action Warning");

    public bool CanConfirmPreview => !RequiresIrreversibleAcknowledgement || IsIrreversibleAcknowledged;

    private int _previewGeneration;
    private string _selectionFingerprint = string.Empty;
    private Func<List<TweakDefinition>, Task>? _onConfirmedCallback;
    private Action? _onCancelledCallback;

    // RESULT DIALOG PROPERTIES
    [ObservableProperty]
    private bool _isResultOpen;

    [ObservableProperty]
    private string _resultTitle = LocalizationManager.T("Execution Summary");

    [ObservableProperty]
    private string _resultSummary = string.Empty;

    [ObservableProperty]
    private bool _isServicingHealthy = true;

    [ObservableProperty]
    private string _servicingHealthSummary = string.Empty;

    public ObservableCollection<ExecutionResultItemModel> ResultItems { get; } = new();
    public ObservableCollection<string> ServicingWarnings { get; } = new();

    private readonly ITweakService? _tweakService;
    private readonly IOperationRunner _runner;
    private readonly IActivityTracker? _activityTracker;

    public UnifiedExecutionDialogViewModel(
        ITweakService? tweakService = null,
        IOperationRunner? runner = null,
        IActivityTracker? activityTracker = null)
    {
        _tweakService = tweakService;
        _runner = runner ?? new OperationRunner();
        _activityTracker = activityTracker;
    }

    private void OnPreviewSelectionChanged()
    {
        IsIrreversibleAcknowledged = false;
        UpdateSummary();
    }

    private string ComputeSelectionFingerprint() =>
        $"undo={IsUndo}\n" + string.Join("\n", PreviewItems
            .Where(i => i.IsSelected && (!i.IsAlreadyApplied || IsUndo))
            .Select(i => $"{i.Id}:{i.Tweak.Reversible}:{i.Tweak.IrreversibleReason}"));

    private static string GetIrreversibleReason(TweakDefinition tweak) =>
        !string.IsNullOrWhiteSpace(tweak.IrreversibleReason)
            ? tweak.IrreversibleReason
            : LocalizationManager.T("Permanent system modification.");

    private void RefreshIrreversibleState()
    {
        var irreversible = IsUndo
            ? new List<TweakDefinition>()
            : PreviewItems
                .Where(i => i.IsSelected && !i.IsAlreadyApplied && !i.Tweak.Reversible)
                .Select(i => i.Tweak)
                .ToList();

        bool sameList = SelectedIrreversibleItems.Count == irreversible.Count;
        if (sameList)
        {
            for (int index = 0; index < irreversible.Count; index++)
            {
                var existing = SelectedIrreversibleItems[index];
                var candidate = irreversible[index];
                if (!string.Equals(existing.Id, candidate.Id, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(existing.Name, candidate.Name, StringComparison.Ordinal) ||
                    !string.Equals(existing.Reason, GetIrreversibleReason(candidate), StringComparison.Ordinal))
                {
                    sameList = false;
                    break;
                }
            }
        }

        if (!sameList)
        {
            SelectedIrreversibleItems.Clear();
            foreach (var tweak in irreversible)
            {
                SelectedIrreversibleItems.Add(new IrreversibleItemModel
                {
                    Id = tweak.Id,
                    Name = tweak.Name,
                    Reason = GetIrreversibleReason(tweak)
                });
            }
        }

        RequiresIrreversibleAcknowledgement = SelectedIrreversibleItems.Count > 0;
        IrreversibleWarningHeader = SelectedIrreversibleItems.Count switch
        {
            0 => LocalizationManager.T("Irreversible Action Warning"),
            1 => LocalizationManager.T("Irreversible Action — {0}", SelectedIrreversibleItems[0].Name),
            _ => LocalizationManager.T("Irreversible Actions Warning ({0} tweaks)", SelectedIrreversibleItems.Count)
        };

        if (!RequiresIrreversibleAcknowledgement && IsIrreversibleAcknowledged)
        {
            IsIrreversibleAcknowledged = false;
        }

        ConfirmPreviewCommand.NotifyCanExecuteChanged();
    }

    public void UpdateSummary()
    {
        int toApply = PreviewItems.Count(i => i.IsSelected && (!i.IsAlreadyApplied || IsUndo));
        int alreadyApplied = PreviewItems.Count(i => i.IsAlreadyApplied && !IsUndo);
        int needRestart = PreviewItems.Count(i => i.IsSelected && (!i.IsAlreadyApplied || IsUndo) && (i.RequiresReboot || i.RequiresExplorerRestart));

        if (IsUndo)
        {
            PreviewSummaryText = LocalizationManager.T("{0} to revert · {1} need a restart", toApply, needRestart);
        }
        else
        {
            PreviewSummaryText = LocalizationManager.T("{0} to apply · {1} already applied (skipped) · {2} need a restart", toApply, alreadyApplied, needRestart);
        }

        string fingerprint = ComputeSelectionFingerprint();
        if (!string.Equals(fingerprint, _selectionFingerprint, StringComparison.Ordinal))
        {
            _selectionFingerprint = fingerprint;
            IsIrreversibleAcknowledged = false;
        }

        RefreshIrreversibleState();
    }

    public Task OpenPreviewAsync(
        string title,
        string description,
        string notice,
        string confirmText,
        IEnumerable<TweakDefinition> tweaks,
        bool isUndo,
        Func<List<TweakDefinition>, Task>? onConfirmed = null,
        Action? onCancelled = null,
        IReadOnlyList<ExcludedPresetTweak>? excludedTweaks = null)
    {
        int generation = System.Threading.Interlocked.Increment(ref _previewGeneration);
        PreviewTitle = title;
        PreviewDescription = description;
        PreviewNotice = notice;
        PreviewConfirmText = confirmText;
        IsUndo = isUndo;
        _onConfirmedCallback = onConfirmed;
        _onCancelledCallback = onCancelled;

        PreviewItems.Clear();
        ItemGroups.Clear();
        ExcludedItems.Clear();
        SelectedIrreversibleItems.Clear();
        RequiresIrreversibleAcknowledgement = false;
        IsIrreversibleAcknowledged = false;
        IrreversibleWarningHeader = LocalizationManager.T("Irreversible Action Warning");
        _selectionFingerprint = string.Empty;
        IsPreviewLoading = true;
        IsPreviewOpen = true;

        var tweakList = tweaks.ToList();
        var previewList = new List<ProfilePreviewItemModel>();

        foreach (var t in tweakList)
        {
            var item = new ProfilePreviewItemModel
            {
                Tweak = t,
                Id = t.Id,
                Name = t.Name,
                Risk = t.Risk,
                Reversible = t.Reversible,
                RequiresReboot = t.RequiresReboot,
                RequiresExplorerRestart = t.RequiresExplorerRestart,
                IsSelected = true
            };
            item.OnSelectionChanged = OnPreviewSelectionChanged;
            previewList.Add(item);
        }

        foreach (var item in previewList)
        {
            PreviewItems.Add(item);
        }

        // Group by Subcategory
        var subcatGroups = previewList
            .GroupBy(i => i.Subcategory)
            .OrderBy(g => g.Key);

        foreach (var group in subcatGroups)
        {
            var grp = new PreviewSubcategoryGroup
            {
                Subcategory = group.Key,
                OnSelectionChanged = OnPreviewSelectionChanged
            };
            foreach (var item in group)
            {
                grp.Items.Add(item);
            }
            ItemGroups.Add(grp);
        }

        // Populate Excluded Items
        if (excludedTweaks != null && excludedTweaks.Count > 0)
        {
            HasExcludedItems = true;
            ExcludedSectionHeader = LocalizationManager.T("Not included ({0})", excludedTweaks.Count);
            IsExcludedSectionOpen = false;

            var catalog = _tweakService?.LoadCatalog() ?? Array.Empty<TweakDefinition>();
            var catDict = catalog.ToDictionary(t => t.Id, StringComparer.OrdinalIgnoreCase);

            foreach (var exc in excludedTweaks)
            {
                catDict.TryGetValue(exc.Id, out var tweakDef);
                ExcludedItems.Add(new ExcludedPreviewItemModel
                {
                    Id = exc.Id,
                    Name = tweakDef?.Name ?? exc.Id,
                    Reason = exc.Reason
                });
            }
        }
        else
        {
            HasExcludedItems = false;
            ExcludedSectionHeader = LocalizationManager.T("Not included");
            IsExcludedSectionOpen = false;
        }

        UpdateSummary();

        PreviewLoadTask = Task.Run(async () =>
        {
            foreach (var item in previewList)
            {
                if (generation != System.Threading.Volatile.Read(ref _previewGeneration)) return;
                try
                {
                    var state = _tweakService != null
                        ? await _tweakService.DetectTweakStateAsync(item.Tweak)
                        : TweakState.NotApplied;
                    await OnUiAsync(() =>
                    {
                        if (generation != _previewGeneration || !IsPreviewOpen) return;
                        if (isUndo)
                        {
                            item.StateText = state switch
                            {
                                TweakState.Applied => LocalizationManager.T("Applied"),
                                TweakState.Partial => LocalizationManager.T("Partial"),
                                _ => LocalizationManager.T("Modified")
                            };
                            item.StateBg = "#1E3A8A";
                            item.StateFg = "#60A5FA";
                            item.IsAlreadyApplied = false;
                        }
                        else
                        {
                            switch (state)
                            {
                                case TweakState.Applied:
                                    item.StateText = LocalizationManager.T("Applied");
                                    item.StateBg = "#064E3B";
                                    item.StateFg = "#10B981";
                                    item.IsAlreadyApplied = true;
                                    item.IsSelected = false; // already applied tweaks are skipped and unticked
                                    break;
                                case TweakState.Partial:
                                    item.StateText = LocalizationManager.T("Partial");
                                    item.StateBg = "#451A03";
                                    item.StateFg = "#F59E0B";
                                    item.IsAlreadyApplied = false;
                                    break;
                                case TweakState.NotApplied:
                                    item.StateText = LocalizationManager.T("Not applied");
                                    item.StateBg = "#1E222D";
                                    item.StateFg = "#94A3B8";
                                    item.IsAlreadyApplied = false;
                                    break;
                                default:
                                    item.StateText = LocalizationManager.T("Can't verify");
                                    item.StateBg = "#1E222D";
                                    item.StateFg = "#94A3B8";
                                    item.IsAlreadyApplied = false;
                                    break;
                            }
                        }
                        UpdateSummary();
                    });
                }
                catch { }
            }

            await OnUiAsync(() =>
            {
                if (generation != _previewGeneration) return;
                IsPreviewLoading = false;
                UpdateSummary();
            });
        });

        return Task.CompletedTask;
    }

    public Task PreviewLoadTask { get; private set; } = Task.CompletedTask;

    private static Task OnUiAsync(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null || dispatcher.CheckAccess()) { action(); return Task.CompletedTask; }
        return dispatcher.InvokeAsync(action).Task;
    }

    private bool CanExecuteConfirmPreview() => CanConfirmPreview;

    [RelayCommand(CanExecute = nameof(CanExecuteConfirmPreview))]
    public async Task ConfirmPreviewAsync()
    {
        UpdateSummary();
        if (!CanConfirmPreview)
        {
            return;
        }

        var selected = PreviewItems
            .Where(i => i.IsSelected && (!i.IsAlreadyApplied || IsUndo))
            .Select(i => i.Tweak)
            .ToList();

        if (!IsUndo && selected.Any(t => !t.Reversible) && !IsIrreversibleAcknowledged)
        {
            return;
        }

        System.Threading.Interlocked.Increment(ref _previewGeneration);
        IsPreviewOpen = false;
        IsIrreversibleAcknowledged = false;

        if (selected.Count == 0)
        {
            return;
        }

        if (_onConfirmedCallback != null)
        {
            await _onConfirmedCallback(selected);
        }
        else
        {
            await ExecuteAndShowResultAsync(selected, IsUndo);
        }
    }

    [RelayCommand]
    public void CancelPreview()
    {
        System.Threading.Interlocked.Increment(ref _previewGeneration);
        IsPreviewOpen = false;
        IsIrreversibleAcknowledged = false;
        _onCancelledCallback?.Invoke();
    }

    public async Task ExecuteAndShowResultAsync(List<TweakDefinition> tweaks, bool isUndo)
    {
        using var activity = _activityTracker?.BeginActivity(isUndo ? "Reverting Changes..." : "Applying Changes...");
        await Task.Yield();

        OperationExecutionReport report;
        if (isUndo)
        {
            report = _tweakService != null
                ? await Task.Run(() => _tweakService.UndoTweaksAsync(tweaks, _runner))
                : new OperationExecutionReport
                {
                    Title = LocalizationManager.T("Undo Changes"),
                    StartTime = DateTime.UtcNow,
                    EndTime = DateTime.UtcNow,
                    Results = new List<OperationItemResult>()
                };
        }
        else
        {
            report = _tweakService != null
                ? await Task.Run(() => _tweakService.ApplyTweaksAsync(tweaks, _runner))
                : new OperationExecutionReport
                {
                    Title = LocalizationManager.T("Apply Changes"),
                    StartTime = DateTime.UtcNow,
                    EndTime = DateTime.UtcNow,
                    Results = new List<OperationItemResult>()
                };
        }

        ServicingHealthReport? healthReport = null;
        try
        {
            if (_tweakService != null)
            {
                healthReport = await _tweakService.CheckServicingHealthAsync();
            }
        }
        catch { }

        ShowResult(tweaks, report, healthReport, isUndo);
    }

    public void ShowResult(
        List<TweakDefinition> tweaks,
        OperationExecutionReport report,
        ServicingHealthReport? healthReport,
        bool isUndo)
    {
        ResultTitle = isUndo ? LocalizationManager.T("Undo Changes Completed") : LocalizationManager.T("Modifications Applied");
        ResultSummary = isUndo
            ? LocalizationManager.T("Reverted {0} of {1} changes.", report.SucceededCount, report.TotalRequested)
            : LocalizationManager.T("Applied {0} of {1} modifications.", report.SucceededCount, report.TotalRequested);

        ResultItems.Clear();
        foreach (var tweak in tweaks)
        {
            var res = report.Results.FirstOrDefault(r => r.Id == tweak.Id || r.Name == tweak.Name);
            bool succeeded = res != null && (res.Status is OperationItemStatus.Succeeded or OperationItemStatus.Applied or OperationItemStatus.Restored);
            bool skipped = res != null && res.Status == OperationItemStatus.Skipped;

            string statusText = succeeded ? (isUndo ? LocalizationManager.T("Reverted") : LocalizationManager.T("Applied")) : (skipped ? LocalizationManager.T("Skipped") : LocalizationManager.T("Failed"));
            string statusBg = succeeded ? "#064E3B" : (skipped ? "#1E3A8A" : "#450A0A");
            string statusFg = succeeded ? "#10B981" : (skipped ? "#60A5FA" : "#EF4444");

            ResultItems.Add(new ExecutionResultItemModel
            {
                Id = tweak.Id,
                Name = tweak.Name,
                StatusText = statusText,
                StatusBg = statusBg,
                StatusFg = statusFg,
                Reason = res?.Reason
            });
        }

        ServicingWarnings.Clear();
        if (healthReport != null)
        {
            IsServicingHealthy = healthReport.IsHealthy;
            ServicingHealthSummary = healthReport.SummaryText;
            foreach (var w in healthReport.Warnings)
            {
                ServicingWarnings.Add(w);
            }
        }
        else
        {
            IsServicingHealthy = true;
            ServicingHealthSummary = LocalizationManager.T("Servicing health check passed.");
        }

        IsResultOpen = true;
    }

    [RelayCommand]
    public void CloseResult()
    {
        IsResultOpen = false;
    }
}
