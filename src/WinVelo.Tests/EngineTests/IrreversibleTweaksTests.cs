using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using WinVelo.App.Services;
using WinVelo.App.ViewModels;
using WinVelo.Cli;
using WinVelo.Core.Engine;
using WinVelo.Core.Engine.Handlers;
using WinVelo.Core.Engine.Runners;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Models;
using WinVelo.Core.Operations;
using WinVelo.Core.Safety;
using WinVelo.Modules.Tweaks;
using WinVelo.Simulation;
using Xunit;

namespace WinVelo.Tests.EngineTests;

[Collection("CliConsoleTests")]
public sealed class IrreversibleTweaksTests : IDisposable
{
    private readonly string _tempJournalDir;

    public IrreversibleTweaksTests()
    {
        _tempJournalDir = Path.Combine(Path.GetTempPath(), "WinVeloIrreversibleTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempJournalDir);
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
    public void Catalog_IrreversibleTweaks_HaveReversibleFalseAndNonEmptyReason()
    {
        string? solutionRoot = FindSolutionRoot();
        Assert.NotNull(solutionRoot);
        string tweaksDir = Path.Combine(solutionRoot, "Catalog", "Tweaks");
        Assert.True(Directory.Exists(tweaksDir), $"Catalog directory not found at {tweaksDir}");

        List<TweakDefinition> allTweaks = new();
        foreach (var file in Directory.GetFiles(tweaksDir, "*.json", SearchOption.AllDirectories))
        {
            string json = File.ReadAllText(file);
            var tweaks = JsonSerializer.Deserialize<List<TweakDefinition>>(json);
            if (tweaks != null) allTweaks.AddRange(tweaks);
        }

        string[] expectedIrreversible =
        {
            "advanced.disablebitlocker",
            "essential.restorepoint",
            "advanced.removeedge",
            "advanced.removeonedrive",
            "advanced.windowsai",
            "essential.widget",
            "essential.diskcleanup",
            "essential.deletetempfiles"
        };

        foreach (var id in expectedIrreversible)
        {
            var tweak = allTweaks.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(tweak);
            Assert.False(tweak.Reversible, $"Tweak {id} should have Reversible = false");
            Assert.False(string.IsNullOrWhiteSpace(tweak.IrreversibleReason), $"Tweak {id} must have non-empty IrreversibleReason");
        }

        // Validate that NO tweak in the entire catalog has Reversible == false with missing reason
        foreach (var tweak in allTweaks.Where(t => !t.Reversible))
        {
            Assert.False(string.IsNullOrWhiteSpace(tweak.IrreversibleReason),
                $"Tweak {tweak.Id} is marked irreversible but lacks IrreversibleReason.");
        }
    }

    [Fact]
    public async Task Cli_RefusesIrreversibleTweak_WithoutFlag()
    {
        bool prev = TestModeManager.IsTestMode;
        try
        {
            TestModeManager.IsTestMode = true;

            var originalOut = Console.Out;
            using var sw = new StringWriter();
            Console.SetOut(sw);

            try
            {
                int exitCode = await Program.Main(new[] { "--test-mode", "--tweaks", "advanced.removeedge" });
                string output = sw.ToString();

                Assert.Equal(1, exitCode);
                Assert.Contains("[ERROR] The following tweak(s) are irreversible", output);
                Assert.Contains("advanced.removeedge", output);
                Assert.Contains("--yes-irreversible", output);
            }
            finally
            {
                Console.SetOut(originalOut);
            }
        }
        finally
        {
            TestModeManager.IsTestMode = prev;
        }
    }

    [Fact]
    public async Task Cli_AppliesIrreversibleTweak_WithFlag()
    {
        bool prev = TestModeManager.IsTestMode;
        try
        {
            TestModeManager.IsTestMode = true;

            var originalOut = Console.Out;
            using var sw = new StringWriter();
            Console.SetOut(sw);

            try
            {
                int exitCode = await Program.Main(new[] { "--test-mode", "--tweaks", "advanced.removeedge", "--yes-irreversible" });
                string output = sw.ToString();

                Assert.Equal(0, exitCode);
                Assert.Contains("Applied 1 of 1 — 0 failed", output);
            }
            finally
            {
                Console.SetOut(originalOut);
            }
        }
        finally
        {
            TestModeManager.IsTestMode = prev;
        }
    }

    [Fact]
    public async Task TweaksViewModel_ConfirmationModal_Flow()
    {
        var tweak = new TweakDefinition
        {
            Id = "test.irreversible",
            Name = "Permanent Test Removal",
            Category = "Advanced",
            Reversible = false,
            IrreversibleReason = "Permanent test deletion that cannot be restored."
        };

        var fakeTweakService = new FakeIrreversibleTweakService(new List<TweakDefinition> { tweak });
        var vm = new TweaksViewModel(fakeTweakService, new OperationRunner());

        // Initial state
        Assert.False(vm.IsIrreversibleDialogOpen);
        Assert.Empty(vm.IrreversibleWarningItems);

        // 1. Request confirmation and cancel
        var cancelTask = vm.RequestIrreversibleConfirmationAsync(new[] { tweak });
        Assert.True(vm.IsIrreversibleDialogOpen);
        Assert.Single(vm.IrreversibleWarningItems);
        Assert.Equal("test.irreversible", vm.IrreversibleWarningItems[0].Id);
        Assert.Equal("Permanent Test Removal", vm.IrreversibleWarningItems[0].Name);
        Assert.Equal("Permanent test deletion that cannot be restored.", vm.IrreversibleWarningItems[0].Reason);

        vm.CancelIrreversible();
        bool cancelResult = await cancelTask;
        Assert.False(cancelResult);
        Assert.False(vm.IsIrreversibleDialogOpen);

        // 2. Request confirmation and confirm
        var confirmTask = vm.RequestIrreversibleConfirmationAsync(new[] { tweak });
        Assert.True(vm.IsIrreversibleDialogOpen);

        vm.ConfirmIrreversible();
        bool confirmResult = await confirmTask;
        Assert.True(confirmResult);
        Assert.False(vm.IsIrreversibleDialogOpen);
    }

    [Fact]
    public async Task DashboardViewModel_ConfirmationModal_Flow()
    {
        var tweak = new TweakDefinition
        {
            Id = "test.dashboard.irreversible",
            Name = "Permanent Clean",
            Category = "Essential",
            Reversible = false,
            IrreversibleReason = "Deletes temp data forever."
        };

        var fakeReg = new FakeRegistryService();
        var fakeShell = new FakeShellService();
        var fakeTweakService = new FakeIrreversibleTweakService(new List<TweakDefinition> { tweak });
        var fakeRestore = new FakeRestoreService();
        var advisor = new Modules.Advisor.SmartAdvisorService(fakeReg, fakeShell);
        var memOpt = new Modules.Memory.MemoryOptimizerService();

        var vm = new DashboardViewModel(fakeTweakService, new OperationRunner(), fakeRestore, memOpt, advisor);

        // Initial state
        Assert.False(vm.IsIrreversibleDialogOpen);
        Assert.Empty(vm.IrreversibleWarningItems);

        // Request and cancel
        var cancelTask = vm.RequestIrreversibleConfirmationAsync(new[] { tweak });
        Assert.True(vm.IsIrreversibleDialogOpen);
        Assert.Single(vm.IrreversibleWarningItems);
        Assert.Equal("test.dashboard.irreversible", vm.IrreversibleWarningItems[0].Id);

        vm.CancelIrreversible();
        bool cancelResult = await cancelTask;
        Assert.False(cancelResult);
        Assert.False(vm.IsIrreversibleDialogOpen);

        // Request and confirm
        var confirmTask = vm.RequestIrreversibleConfirmationAsync(new[] { tweak });
        Assert.True(vm.IsIrreversibleDialogOpen);

        vm.ConfirmIrreversible();
        bool confirmResult = await confirmTask;
        Assert.True(confirmResult);
        Assert.False(vm.IsIrreversibleDialogOpen);
    }

    [Fact]
    public async Task UnifiedExecutionDialog_IrreversibleApply_ShowsReasonsAndBlocksCommandAndMethodUntilAcknowledged()
    {
        var reversible = new TweakDefinition
        {
            Id = "test.reversible",
            Name = "Reversible Tweak",
            Category = "UI",
            Subcategory = "Taskbar",
            Risk = "Safe",
            Reversible = true
        };
        var irreversibleWithReason = new TweakDefinition
        {
            Id = "test.irreversible.reason",
            Name = "Remove Component",
            Category = "Advanced",
            Subcategory = "Cleanup",
            Risk = "High",
            Reversible = false,
            IrreversibleReason = "Permanently removes the inbox component."
        };
        var irreversibleDefaultReason = new TweakDefinition
        {
            Id = "test.irreversible.default",
            Name = "Permanent Wipe",
            Category = "Advanced",
            Subcategory = "Cleanup",
            Risk = "High",
            Reversible = false,
            IrreversibleReason = "   "
        };

        var fakeTweakService = new FakeIrreversibleTweakService(new List<TweakDefinition>
        {
            reversible,
            irreversibleWithReason,
            irreversibleDefaultReason
        });
        var dialog = new UnifiedExecutionDialogViewModel(fakeTweakService, new OperationRunner());

        List<TweakDefinition>? confirmed = null;
        int confirmCalls = 0;

        await dialog.OpenPreviewAsync(
            title: "Apply Tweaks",
            description: "Review changes",
            notice: "Preview notice",
            confirmText: "Apply Selected",
            tweaks: new[] { reversible, irreversibleWithReason, irreversibleDefaultReason },
            isUndo: false,
            onConfirmed: selected =>
            {
                confirmCalls++;
                confirmed = selected;
                return Task.CompletedTask;
            });

        Assert.True(dialog.IsPreviewOpen);
        Assert.True(dialog.RequiresIrreversibleAcknowledgement);
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.False(dialog.CanConfirmPreview);
        Assert.False(dialog.ConfirmPreviewCommand.CanExecute(null));

        Assert.Equal(2, dialog.SelectedIrreversibleItems.Count);
        Assert.Equal("test.irreversible.reason", dialog.SelectedIrreversibleItems[0].Id);
        Assert.Equal("Remove Component", dialog.SelectedIrreversibleItems[0].Name);
        Assert.Equal("Permanently removes the inbox component.", dialog.SelectedIrreversibleItems[0].Reason);
        Assert.Equal("test.irreversible.default", dialog.SelectedIrreversibleItems[1].Id);
        Assert.Equal("Permanent Wipe", dialog.SelectedIrreversibleItems[1].Name);
        Assert.False(string.IsNullOrWhiteSpace(dialog.SelectedIrreversibleItems[1].Reason));

        // Command path must not confirm while unacknowledged
        dialog.ConfirmPreviewCommand.Execute(null);
        Assert.True(dialog.IsPreviewOpen);
        Assert.Equal(0, confirmCalls);

        // Direct method call must also be guarded while unacknowledged
        await dialog.ConfirmPreviewAsync();
        Assert.True(dialog.IsPreviewOpen);
        Assert.Equal(0, confirmCalls);

        // Explicit acknowledgement unlocks both command and method
        dialog.IsIrreversibleAcknowledged = true;
        Assert.True(dialog.CanConfirmPreview);
        Assert.True(dialog.ConfirmPreviewCommand.CanExecute(null));

        await dialog.ConfirmPreviewCommand.ExecuteAsync(null);
        Assert.False(dialog.IsPreviewOpen);
        Assert.Equal(1, confirmCalls);
        Assert.NotNull(confirmed);
        Assert.Equal(3, confirmed!.Count);
    }

    [Fact]
    public async Task UnifiedExecutionDialog_UndoPreview_UnaffectedByIrreversibleTweaks()
    {
        var irreversible = new TweakDefinition
        {
            Id = "test.irreversible.undo",
            Name = "Irreversible Undo Target",
            Category = "Advanced",
            Risk = "High",
            Reversible = false,
            IrreversibleReason = "Permanent system change."
        };

        var fakeTweakService = new FakeIrreversibleTweakService(new List<TweakDefinition> { irreversible });
        var dialog = new UnifiedExecutionDialogViewModel(fakeTweakService, new OperationRunner());

        List<TweakDefinition>? confirmed = null;

        await dialog.OpenPreviewAsync(
            title: "Undo Tweaks",
            description: "Review revert",
            notice: "Undo notice",
            confirmText: "Revert Selected",
            tweaks: new[] { irreversible },
            isUndo: true,
            onConfirmed: selected =>
            {
                confirmed = selected;
                return Task.CompletedTask;
            });

        Assert.True(dialog.IsPreviewOpen);
        Assert.False(dialog.RequiresIrreversibleAcknowledgement);
        Assert.Empty(dialog.SelectedIrreversibleItems);
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.True(dialog.CanConfirmPreview);
        Assert.True(dialog.ConfirmPreviewCommand.CanExecute(null));

        await dialog.ConfirmPreviewAsync();
        Assert.False(dialog.IsPreviewOpen);
        Assert.NotNull(confirmed);
        Assert.Single(confirmed!);
        Assert.Equal("test.irreversible.undo", confirmed![0].Id);
    }

    [Fact]
    public async Task UnifiedExecutionDialog_SelectionChangesAndNewPreview_ResetIrreversibleAcknowledgement()
    {
        var reversible = new TweakDefinition
        {
            Id = "test.reversible.reset",
            Name = "Safe Setting",
            Category = "UI",
            Subcategory = "Taskbar",
            Risk = "Safe",
            Reversible = true
        };
        var irreversible = new TweakDefinition
        {
            Id = "test.irreversible.reset",
            Name = "Remove Edge",
            Category = "Advanced",
            Subcategory = "Cleanup",
            Risk = "High",
            Reversible = false,
            IrreversibleReason = "Cannot be restored automatically."
        };

        var fakeTweakService = new FakeIrreversibleTweakService(new List<TweakDefinition> { reversible, irreversible });
        var dialog = new UnifiedExecutionDialogViewModel(fakeTweakService, new OperationRunner());

        int confirmCalls = 0;

        await dialog.OpenPreviewAsync(
            title: "Apply Tweaks",
            description: "Review changes",
            notice: "Preview notice",
            confirmText: "Apply Selected",
            tweaks: new[] { reversible, irreversible },
            isUndo: false,
            onConfirmed: _ =>
            {
                confirmCalls++;
                return Task.CompletedTask;
            });

        var reversibleItem = dialog.PreviewItems.Single(i => i.Id == reversible.Id);
        var irreversibleItem = dialog.PreviewItems.Single(i => i.Id == irreversible.Id);
        var irreversibleGroup = dialog.ItemGroups.Single(g => g.Items.Contains(irreversibleItem));

        // 1. Toggling another item resets acknowledgement while irreversible item remains selected
        dialog.IsIrreversibleAcknowledged = true;
        Assert.True(dialog.CanConfirmPreview);

        reversibleItem.IsSelected = false;
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.True(dialog.RequiresIrreversibleAcknowledgement);
        Assert.False(dialog.CanConfirmPreview);
        Assert.False(dialog.ConfirmPreviewCommand.CanExecute(null));

        await dialog.ConfirmPreviewAsync();
        Assert.True(dialog.IsPreviewOpen);
        Assert.Equal(0, confirmCalls);

        // 2. Unselecting the irreversible tweak removes requirement; re-selecting restores it unchecked
        dialog.IsIrreversibleAcknowledged = true;
        irreversibleItem.IsSelected = false;
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.False(dialog.RequiresIrreversibleAcknowledgement);
        Assert.Empty(dialog.SelectedIrreversibleItems);
        Assert.True(dialog.CanConfirmPreview);
        Assert.True(dialog.ConfirmPreviewCommand.CanExecute(null));

        irreversibleItem.IsSelected = true;
        Assert.True(dialog.RequiresIrreversibleAcknowledgement);
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.False(dialog.CanConfirmPreview);

        // 3. Group SelectNone / SelectAll resets acknowledgement
        dialog.IsIrreversibleAcknowledged = true;
        irreversibleGroup.SelectNoneCommand.Execute(null);
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.False(dialog.RequiresIrreversibleAcknowledgement);

        irreversibleGroup.SelectAllCommand.Execute(null);
        Assert.True(dialog.RequiresIrreversibleAcknowledgement);
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.False(dialog.CanConfirmPreview);

        // 4. Opening a new preview resets acknowledgement even for the same irreversible tweak
        dialog.IsIrreversibleAcknowledged = true;
        Assert.True(dialog.CanConfirmPreview);

        await dialog.OpenPreviewAsync(
            title: "Apply Again",
            description: "Review new selection",
            notice: "Preview notice",
            confirmText: "Apply Selected",
            tweaks: new[] { irreversible },
            isUndo: false,
            onConfirmed: _ =>
            {
                confirmCalls++;
                return Task.CompletedTask;
            });

        Assert.True(dialog.IsPreviewOpen);
        Assert.True(dialog.RequiresIrreversibleAcknowledgement);
        Assert.False(dialog.IsIrreversibleAcknowledged);
        Assert.False(dialog.CanConfirmPreview);
        Assert.False(dialog.ConfirmPreviewCommand.CanExecute(null));
        Assert.Equal(0, confirmCalls);
    }

    [Fact]
    public async Task UnifiedExecutionDialog_DefaultExecutionPath_GuardedWhenUnacknowledged()
    {
        var irreversible = new TweakDefinition
        {
            Id = "test.irreversible.defaultpath",
            Name = "Permanent Cleanup",
            Category = "Essential",
            Risk = "Medium",
            Reversible = false,
            IrreversibleReason = "Deletes temporary files permanently."
        };

        var fakeTweakService = new FakeIrreversibleTweakService(new List<TweakDefinition> { irreversible });
        var dialog = new UnifiedExecutionDialogViewModel(fakeTweakService, new OperationRunner());

        await dialog.OpenPreviewAsync(
            title: "Apply Cleanup",
            description: "Review cleanup",
            notice: "Preview notice",
            confirmText: "Confirm & Apply",
            tweaks: new[] { irreversible },
            isUndo: false);

        await dialog.ConfirmPreviewAsync();
        Assert.True(dialog.IsPreviewOpen);
        Assert.False(dialog.IsResultOpen);
        Assert.Equal(0, fakeTweakService.ApplyCallCount);

        dialog.IsIrreversibleAcknowledged = true;
        await dialog.ConfirmPreviewAsync();
        Assert.False(dialog.IsPreviewOpen);
        Assert.True(dialog.IsResultOpen);
        Assert.Equal(1, fakeTweakService.ApplyCallCount);
    }

    [Fact]
    public void UnifiedExecutionDialogView_BindsIrreversibleReasonsAndAcknowledgementCheckBox()
    {
        string? solutionRoot = FindSolutionRoot();
        Assert.NotNull(solutionRoot);

        string xamlPath = Path.Combine(solutionRoot, "src", "WinVelo.App", "Views", "UnifiedExecutionDialogView.xaml");
        string xaml = File.ReadAllText(xamlPath);
        var doc = XDocument.Parse(xaml);

        Assert.Contains("RequiresIrreversibleAcknowledgement", xaml);
        Assert.Contains("SelectedIrreversibleItems", xaml);
        Assert.Contains("IsIrreversibleAcknowledged", xaml);
        Assert.Contains("Preview_IrreversibleWarningSummary", xaml);
        Assert.Contains("Preview_IrreversibleAcknowledgeCheckBox", xaml);

        var itemsControl = doc.Descendants().Single(e =>
            e.Name.LocalName == "ItemsControl" &&
            e.Attribute("ItemsSource")?.Value == "{Binding SelectedIrreversibleItems}");
        Assert.Contains(itemsControl.Descendants().Attributes(), a => a.Value == "{Binding Reason}");

        var ackCheckBox = doc.Descendants().Single(e =>
            e.Name.LocalName == "CheckBox" &&
            e.Attribute("AutomationProperties.AutomationId")?.Value == "PreviewIrreversibleAcknowledgeCheckBox");
        Assert.Contains(ackCheckBox.Attributes(), a => a.Name.LocalName == "IsChecked" && a.Value.Contains("IsIrreversibleAcknowledged", StringComparison.Ordinal));
        Assert.False(string.IsNullOrWhiteSpace(ackCheckBox.Attribute("AutomationProperties.Name")?.Value));
    }

    private static string? FindSolutionRoot()
    {
        string? current = AppContext.BaseDirectory;
        while (current != null)
        {
            if (File.Exists(Path.Combine(current, "WinVelo.sln")))
            {
                return current;
            }
            current = Directory.GetParent(current)?.FullName;
        }
        return null;
    }

    private sealed class FakeIrreversibleTweakService : ITweakService
    {
        private readonly List<TweakDefinition> _catalog;

        public int ApplyCallCount { get; private set; }
        public int UndoCallCount { get; private set; }

        public FakeIrreversibleTweakService(List<TweakDefinition> catalog)
        {
            _catalog = catalog;
            BackupManager = new BackupManager(new FakeRegistryService(), new FakeServicesService(), new FakeRestoreService(), Path.GetTempPath());
        }

        public BackupManager BackupManager { get; }
        public IReadOnlyList<TweakDefinition> LoadCatalog() => _catalog;
        public bool DetectState(TweakDefinition tweak) => false;
        public Task<bool> DetectStateAsync(TweakDefinition tweak, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<TweakState> DetectTweakStateAsync(TweakDefinition tweak, CancellationToken cancellationToken = default) => Task.FromResult(TweakState.NotApplied);
        public Task<string> GenerateDryRunDiffAsync(IEnumerable<TweakDefinition> tweaks) => Task.FromResult(string.Empty);

        public Task<OperationExecutionReport> ApplyTweaksAsync(IReadOnlyList<TweakDefinition> tweaks, IOperationRunner runner, CancellationToken cancellationToken = default)
        {
            ApplyCallCount++;
            return Task.FromResult(new OperationExecutionReport
            {
                Title = "Apply",
                StartTime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow,
                Results = tweaks.Select(t => new OperationItemResult
                {
                    Id = t.Id,
                    Name = t.Name,
                    Status = OperationItemStatus.Succeeded
                }).ToList()
            });
        }

        public Task<OperationExecutionReport> UndoTweaksAsync(IReadOnlyList<TweakDefinition> tweaks, IOperationRunner runner, CancellationToken cancellationToken = default)
        {
            UndoCallCount++;
            return Task.FromResult(new OperationExecutionReport
            {
                Title = "Undo",
                StartTime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow,
                Results = tweaks.Select(t => new OperationItemResult
                {
                    Id = t.Id,
                    Name = t.Name,
                    Status = OperationItemStatus.Restored
                }).ToList()
            });
        }

        public Task<bool> SetPerformancePlanAsync(string planName) => Task.FromResult(true);
        public Task<bool> SetDnsAsync(string primary, string secondary) => Task.FromResult(true);
    }
}
