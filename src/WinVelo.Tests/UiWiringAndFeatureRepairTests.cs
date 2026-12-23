using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using WinVelo.App.ViewModels;
using WinVelo.Core.Engine;
using WinVelo.Core.Engine.Runners;
using WinVelo.Core.Interfaces;
using WinVelo.Core.Models;
using WinVelo.Core.Operations;
using WinVelo.Core.Safety;
using WinVelo.Core.Updates;
using WinVelo.Modules.Advisor;
using WinVelo.Modules.Apps;
using WinVelo.Modules.Cleaner;
using WinVelo.Modules.Config;
using WinVelo.Modules.Memory;
using WinVelo.Modules.Network;
using WinVelo.Modules.Services;
using WinVelo.Modules.Startup;
using WinVelo.Modules.Tweaks;
using WinVelo.Modules.Updates;
using WinVelo.Simulation;
using Xunit;

namespace WinVelo.Tests;

public sealed class UiWiringAndFeatureRepairTests : IDisposable
{
    private readonly List<string> _tempDirs = new();

    public UiWiringAndFeatureRepairTests()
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

    private static string RepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            if (File.Exists(Path.Combine(dir, "WinVelo.sln"))) return dir;
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("Repository root not found.");
    }

    [Fact]
    public void ToolsTabView_ReusesViews_FixesBrokenBindings_AndGroupsOverviewCards()
    {
        string xamlPath = Path.Combine(RepoRoot(), "src", "WinVelo.App", "Views", "ToolsTabView.xaml");
        string xaml = File.ReadAllText(xamlPath);
        var doc = XDocument.Parse(xaml);

        // 1. Reuses StartupTabView and UpdatesTabView; no broken legacy bindings remain
        Assert.Contains("ItemsSource=\"{Binding StartupVM.FilteredApps}\"", xaml);
        Assert.Contains("<views:UpdatesTabView DataContext=\"{Binding UpdatesVM}\"", xaml);
        Assert.DoesNotContain("StartupVM.FilteredItems", xaml);
        Assert.DoesNotContain("ToggleStartupItemCommand", xaml);
        Assert.DoesNotContain("UpdatesVM.ApplyModeCommand", xaml);

        // 2. Optional Features uses ConfigVM.FilteredFeatures, ConfigVM.StatusMessage, and valid item bindings
        Assert.Contains("ItemsSource=\"{Binding ConfigVM.FilteredFeatures}\"", xaml);
        Assert.Contains("Text=\"{Binding ConfigVM.StatusMessage}\"", xaml);
        Assert.DoesNotContain("ConfigVM.Features\"", xaml);
        var featureList = doc.Descendants().Single(e => e.Attribute("ItemsSource")?.Value == "{Binding ConfigVM.FilteredFeatures}");
        Assert.DoesNotContain(featureList.Descendants().Attributes(), a => a.Value == "{Binding BrokenLegacyStatus}");

        // 3. Nagle toggle is wired to ToggleNagleCommand with OneWay IsChecked and displays NetworkStatusText
        Assert.Contains("IsChecked=\"{Binding ToolboxVM.IsNagleDisabled, Mode=OneWay}\"", xaml);
        Assert.Contains("Command=\"{Binding ToolboxVM.ToggleNagleCommand}\"", xaml);
        Assert.Contains("Text=\"{Binding ToolboxVM.NetworkStatusText}\"", xaml);

        // 4. Fixes & Repairs binds FixStatusText
        Assert.Contains("Text=\"{Binding ToolboxVM.FixStatusText}\"", xaml);

        // 5. Overview groups exist and all 10 tool AutomationIds are preserved
        Assert.Contains("{loc:Tr Tools_GroupSystemBoot}", xaml);
        Assert.Contains("{loc:Tr Tools_GroupMaintenanceNetwork}", xaml);
        string[] expectedIds =
        {
            "Tool_Startup", "Tool_Services", "Tool_Updates", "Tool_Features", "Tool_RestorePoints",
            "Tool_PowerPlan", "Tool_Cleaner", "Tool_DNS", "Tool_Fixes", "Tool_OOSU"
        };
        foreach (string id in expectedIds)
        {
            Assert.Contains($"AutomationProperties.AutomationId=\"{id}\"", xaml);
        }

        // 6. All interactive controls in ToolsTabView have AutomationProperties.Name
        var interactiveTags = new HashSet<string> { "Button", "CheckBox", "TextBox", "RadioButton", "ToggleSwitch" };
        var missingNames = doc.Descendants()
            .Where(e => interactiveTags.Contains(e.Name.LocalName))
            .Where(e => e.Attributes().All(a => a.Name.LocalName != "AutomationProperties.Name" || string.IsNullOrWhiteSpace(a.Value)))
            .ToList();
        Assert.Empty(missingNames);
    }

    [Fact]
    public void HistoryTabView_UsesDataTriggersForActionStatus_NotBoolToVisConverterForBrushOrText()
    {
        string xamlPath = Path.Combine(RepoRoot(), "src", "WinVelo.App", "Views", "HistoryTabView.xaml");
        string xaml = File.ReadAllText(xamlPath);
        _ = XDocument.Parse(xaml);

        Assert.DoesNotContain("Background=\"{Binding IsReverted, Converter={StaticResource BoolToVisConverter}", xaml);
        Assert.DoesNotContain("Text=\"{Binding IsReverted, Converter={StaticResource BoolToVisConverter}", xaml);
        Assert.Contains("<DataTrigger Binding=\"{Binding IsReverted}\" Value=\"True\">", xaml);
        Assert.Contains("{loc:Tr History_Active}", xaml);
        Assert.Contains("{loc:Tr History_Reverted}", xaml);
    }

    [Fact]
    public async Task DnsService_IsObservable_HasNoInventedActiveProvider_AndSkipsNetworkPingInTestMode()
    {
        var shell = new FakeShellService();
        var service = new DnsService(shell);

        var providers = service.GetProviders();
        Assert.NotEmpty(providers);
        Assert.All(providers, p =>
        {
            Assert.IsAssignableFrom<ObservableObject>(p);
            Assert.False(p.IsActive, $"Provider '{p.Id}' should not be invented as active before detection/apply.");
            Assert.False(p.HasPing);
        });

        var cf = providers.First(p => p.PrimaryDns == "1.1.1.1");
        var changedProps = new List<string>();
        cf.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != null) changedProps.Add(e.PropertyName);
        };

        int ping = await service.PingDnsAsync(cf.PrimaryDns);
        Assert.True(ping > 0);
        cf.PingMs = ping;
        cf.IsActive = true;

        Assert.True(cf.HasPing);
        Assert.Contains(nameof(DnsProviderDefinition.PingMs), changedProps);
        Assert.Contains(nameof(DnsProviderDefinition.HasPing), changedProps);
        Assert.Contains(nameof(DnsProviderDefinition.IsActive), changedProps);
        Assert.Equal(-1, await service.PingDnsAsync("DHCP"));
    }

    [Fact]
    public async Task ToolboxViewModel_ToggleNagleAndDnsCommands_UpdateObservableState()
    {
        var fakeReg = new FakeRegistryService();
        var fakeSvc = new FakeServicesService();
        var fakeShell = new FakeShellService();
        var runner = new OperationRunner();

        var cleaner = new CleanerService(fakeSvc);
        var startup = new StartupService(fakeReg);
        var servicesMgr = new ServicesManagerService(fakeSvc);
        var fixService = new FixService(fakeShell);
        var dnsService = new DnsService(fakeShell);
        var memOpt = new MemoryOptimizerService();
        var netOpt = new FakeNetworkOptimizerService();

        var vm = new ToolboxViewModel(cleaner, startup, servicesMgr, fixService, dnsService, runner, memOpt, netOpt);
        await vm.InitializationTask;

        // Nagle command updates service, state, and status text
        await vm.ToggleNagleCommand.ExecuteAsync(true);
        Assert.True(netOpt.SetCalled);
        Assert.True(netOpt.LastRequestedDisable);
        Assert.True(vm.IsNagleDisabled);
        Assert.Contains("Nagle", vm.NetworkStatusText);

        // DNS apply & ping commands update observable properties on DnsProviderDefinition
        var target = vm.DnsProviders.First(p => p.Id == "dns.cloudflare.standard");
        Assert.False(target.IsActive);
        Assert.False(target.HasPing);

        var notified = new List<string>();
        target.PropertyChanged += (_, e) => { if (e.PropertyName != null) notified.Add(e.PropertyName); };

        await vm.TestDnsLatencyCommand.ExecuteAsync(target);
        Assert.True(target.PingMs > 0);
        Assert.Contains(nameof(DnsProviderDefinition.PingMs), notified);

        await vm.ApplyDnsCommand.ExecuteAsync(target);
        Assert.True(target.IsActive);
        Assert.Equal(1, vm.DnsProviders.Count(p => p.IsActive));
        Assert.Contains(nameof(DnsProviderDefinition.IsActive), notified);
    }

    [Fact]
    public async Task ToolsViewModel_ApplyPowerPlan_GuardsAdminAndCallsService()
    {
        string vmSource = File.ReadAllText(Path.Combine(RepoRoot(), "src", "WinVelo.App", "ViewModels", "ToolsViewModel.cs"));
        int applyIdx = vmSource.IndexOf("ApplyPowerPlanAsync", StringComparison.Ordinal);
        int ensureIdx = vmSource.IndexOf("AppAdminGuard.EnsureAdmin", applyIdx, StringComparison.Ordinal);
        int serviceIdx = vmSource.IndexOf("SetPerformancePlanAsync", applyIdx, StringComparison.Ordinal);
        Assert.True(applyIdx >= 0 && ensureIdx > applyIdx && serviceIdx > ensureIdx,
            "ApplyPowerPlanAsync must guard with AppAdminGuard.EnsureAdmin before calling SetPerformancePlanAsync.");

        var (mainVm, _, _, shell, _) = CreateMainFixture();
        await mainVm.ToolsVM.ApplyPowerPlanCommand.ExecuteAsync("Ultimate Performance");
        Assert.Contains(shell.ExecutedScripts, s => s.Contains("e9a42b02-d5df-448d-aa00-03f14749eb61", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("Ultimate Performance", mainVm.ToolsVM.PowerPlanStatusText);
    }

    [Fact]
    public void MainViewModel_TopSearch_PowerPlanRoute_AndCanonicalPaletteIds()
    {
        var (mainVm, _, _, _, _) = CreateMainFixture();

        // 1. TopSearch forwards to Apps tab (ActiveTab == "Apps")
        mainVm.SwitchTab("Apps");
        Assert.Equal("Apps", mainVm.ActiveTab);
        mainVm.TopSearchText = "Firefox";
        Assert.Equal("Firefox", mainVm.InstallVM.SearchQuery);

        // 2. TopSearch forwards to Startup inside Tools (ActiveTab == "Tools", ActiveTool == "Startup")
        mainVm.SwitchTab("Startup");
        Assert.Equal("Tools", mainVm.ActiveTab);
        Assert.Equal("Startup", mainVm.ToolsVM.ActiveTool);
        mainVm.TopSearchText = "Discord";
        Assert.Equal("Discord", mainVm.StartupVM.SearchText);

        // 3. TopSearch forwards to Features inside Tools
        mainVm.SwitchTab("Features");
        Assert.Equal("Features", mainVm.ToolsVM.ActiveTool);
        mainVm.TopSearchText = "Hyper-V";
        Assert.Equal("Hyper-V", mainVm.ConfigVM.SearchQuery);

        // 4. PowerPlan direct route works in SwitchTab and in Command Palette
        mainVm.SwitchTab("PowerPlan");
        Assert.Equal("Tools", mainVm.ActiveTab);
        Assert.Same(mainVm.ToolsVM, mainVm.CurrentPage);
        Assert.Equal("PowerPlan", mainVm.ToolsVM.ActiveTool);

        mainVm.SwitchTab("Home");
        mainVm.PaletteQuery = "Power Plan";
        var powerItem = Assert.Single(mainVm.PaletteResults, i => i.Title == "Power Plan");
        mainVm.ExecutePaletteItem(powerItem);
        Assert.Equal("Tools", mainVm.ActiveTab);
        Assert.Equal("PowerPlan", mainVm.ToolsVM.ActiveTool);

        // 5. Palette category & preset actions pass canonical IDs, never translated strings
        mainVm.PaletteQuery = "Privacy & Telemetry";
        var privacyItem = Assert.Single(mainVm.PaletteResults, i => i.Title == "Privacy & Telemetry");
        mainVm.ExecutePaletteItem(privacyItem);
        Assert.Equal("Tweaks", mainVm.ActiveTab);
        Assert.Equal("Privacy", mainVm.TweaksVM.SelectedCategory);

        string mainVmSource = File.ReadAllText(Path.Combine(RepoRoot(), "src", "WinVelo.App", "ViewModels", "MainViewModel.cs"));
        Assert.DoesNotContain("NavigateCategory(LocalizationManager.T(", mainVmSource);
        Assert.DoesNotContain("ApplyPreset(LocalizationManager.T(", mainVmSource);
    }

    [Fact]
    public void SettingsViewModel_ConstructorAppliesSavedRecommendedOnlyAndShowExperimentalToTweaksVm()
    {
        var (_, tweaksVm, _, _, _) = CreateMainFixture();
        Assert.True(tweaksVm.IsRecommendedOnly);
        Assert.False(tweaksVm.ShowExperimentalTweaks);

        var settingsStore = new InMemorySettingsService(new UserSettings
        {
            AppMode = "Advanced",
            RecommendedOnly = false,
            ShowExperimental = true,
            HasCompletedFirstRunWizard = true
        });

        var settingsVm = new SettingsViewModel(settingsStore, tweaksVm, new StubUpdateChecker());

        Assert.False(settingsVm.RecommendedOnly);
        Assert.True(settingsVm.ShowExperimental);
        Assert.False(tweaksVm.IsRecommendedOnly);
        Assert.True(tweaksVm.ShowExperimentalTweaks);
        Assert.Equal(0, settingsStore.SaveCallCount);
    }

    [Fact]
    public async Task DashboardViewModel_ForwardsExcludedTweaks_AndDoesNotOverwriteJournalCount()
    {
        var fakeReg = new FakeRegistryService();
        var fakeSvc = new FakeServicesService();
        var fakeSched = new FakeTaskSchedulerService();
        var fakeRestore = new FakeRestoreService();
        var fakeShell = new FakeShellService();
        var journal = new RollbackJournalManager(CreateTempDir("dash_journal"));
        var runner = new OperationRunner();

        var tweakService = new TweakService(fakeReg, fakeSvc, fakeSched, fakeRestore, fakeShell, journal);
        var memOpt = new MemoryOptimizerService();
        var advisor = new StubAdvisorService(appliedCount: 17, totalScored: 20);
        var dialog = new UnifiedExecutionDialogViewModel(tweakService, runner);

        using var vm = new DashboardViewModel(tweakService, runner, fakeRestore, memOpt, advisor, null, fakeShell, dialog);

        // 1. OpenProfilePreviewAsync forwards excludedTweaks to shared UnifiedExecutionDialogViewModel
        var catalog = tweakService.LoadCatalog();
        var sampleTweak = catalog.First();
        var excluded = new List<ExcludedPresetTweak>
        {
            new() { Id = "privacy.telemetry.block", Reason = "Excluded for test verification." }
        };

        await vm.OpenProfilePreviewAsync(
            "Test Preset",
            "Description",
            "Notice",
            "Apply",
            new[] { sampleTweak },
            isUndo: false,
            card: null,
            excludedTweaks: excluded);

        Assert.True(dialog.IsPreviewOpen);
        Assert.True(dialog.HasExcludedItems);
        var excItem = Assert.Single(dialog.ExcludedItems);
        Assert.Equal("privacy.telemetry.block", excItem.Id);
        Assert.Equal("Excluded for test verification.", excItem.Reason);

        // 2. RecalculateOptimizationScoreAsync must NOT overwrite AppliedTweaksSummaryText (which reflects actual WinVelo journal)
        await vm.RefreshCalmStatusAsync();
        Assert.Equal(0, vm.AppliedTweaksCount);
        Assert.Equal("0 tweaks applied by WinVelo", vm.AppliedTweaksSummaryText);

        await vm.RecalculateOptimizationScoreAsync();
        Assert.Equal(85, vm.ConfiguredSettingsPercentage);
        Assert.Equal("0 tweaks applied by WinVelo", vm.AppliedTweaksSummaryText);
    }

    private (MainViewModel Main, TweaksViewModel Tweaks, DashboardViewModel Dashboard, FakeShellService Shell, TweakService TweakSvc) CreateMainFixture()
    {
        var fakeReg = new FakeRegistryService();
        var fakeSvc = new FakeServicesService();
        var fakeSched = new FakeTaskSchedulerService();
        var fakeRestore = new FakeRestoreService();
        var fakeShell = new FakeShellService();
        var journal = new RollbackJournalManager(CreateTempDir("main_journal"));
        var runner = new OperationRunner();

        var tweakService = new TweakService(fakeReg, fakeSvc, fakeSched, fakeRestore, fakeShell, journal);
        var cleaner = new CleanerService(fakeSvc);
        var startup = new StartupService(fakeReg);
        var servicesMgr = new ServicesManagerService(fakeSvc);
        var fixService = new FixService(fakeShell);
        var dnsService = new DnsService(fakeShell);
        var memOpt = new MemoryOptimizerService();
        var netOpt = new NetworkOptimizerService(fakeReg, fakeShell);
        var advisor = new SmartAdvisorService(fakeReg, fakeShell);
        var appInstall = new AppInstallService(fakeShell);
        var featureService = new FeatureService(fakeShell);
        var updateMode = new UpdateModeService(fakeReg, fakeSvc, fakeSched);
        var dialog = new UnifiedExecutionDialogViewModel(tweakService, runner);

        var dashboardVm = new DashboardViewModel(tweakService, runner, fakeRestore, memOpt, advisor, null, fakeShell, dialog);
        var tweaksVm = new TweaksViewModel(tweakService, runner, null, dialog);
        var installVm = new InstallViewModel(appInstall, runner);
        var configVm = new ConfigViewModel(featureService, fixService, runner);
        var updatesVm = new UpdatesViewModel(updateMode, runner);
        var toolboxVm = new ToolboxViewModel(cleaner, startup, servicesMgr, fixService, dnsService, runner, memOpt, netOpt);
        var startupVm = new StartupViewModel(startup);
        var settingsStore = new InMemorySettingsService(new UserSettings { HasCompletedFirstRunWizard = true });

        var mainVm = new MainViewModel(
            dashboardVm,
            installVm,
            tweaksVm,
            configVm,
            updatesVm,
            toolboxVm,
            startupVm,
            tweakService: tweakService,
            appSettings: settingsStore,
            restoreService: fakeRestore,
            executionDialogVM: dialog,
            updateChecker: new StubUpdateChecker(),
            shell: fakeShell);

        return (mainVm, tweaksVm, dashboardVm, fakeShell, tweakService);
    }

    private sealed class InMemorySettingsService : IAppSettingsService
    {
        private UserSettings _settings;
        public int SaveCallCount { get; private set; }

        public InMemorySettingsService(UserSettings initial) => _settings = initial;

        public UserSettings GetSettings() => new()
        {
            HasCompletedFirstRunWizard = _settings.HasCompletedFirstRunWizard,
            AppMode = _settings.AppMode,
            RecommendedOnly = _settings.RecommendedOnly,
            ShowExperimental = _settings.ShowExperimental,
            Language = _settings.Language
        };

        public void SaveSettings(UserSettings settings)
        {
            SaveCallCount++;
            _settings = settings;
        }
    }

    private sealed class StubUpdateChecker : IUpdateChecker
    {
        public Task<UpdateCheckResult> CheckAsync(string currentVersion, CancellationToken cancellationToken = default)
            => Task.FromResult(new UpdateCheckResult(UpdateCheckStatus.UpToDate));
    }

    private sealed class StubAdvisorService : ISmartAdvisorService
    {
        private readonly int _appliedCount;
        private readonly int _totalScored;

        public StubAdvisorService(int appliedCount, int totalScored)
        {
            _appliedCount = appliedCount;
            _totalScored = totalScored;
        }

        public Task<HardwareProfile> AnalyzeHardwareAsync()
            => Task.FromResult(new HardwareProfile());

        public Task<OptimizationAssessment> CalculateOptimizationScoreAsync(
            IReadOnlyList<TweakDefinition> catalog,
            ITweakService tweakService)
            => Task.FromResult(new OptimizationAssessment
            {
                ScorePercent = (int)Math.Round(100.0 * _appliedCount / Math.Max(1, _totalScored)),
                AppliedCount = _appliedCount,
                TotalScoredCount = _totalScored
            });

        public Task<OperationExecutionReport> ApplySmartTailoredOptimizationsAsync(
            IReadOnlyList<TweakDefinition> catalog,
            ITweakService tweakService,
            IOperationRunner runner)
            => Task.FromResult(new OperationExecutionReport
            {
                Title = "Stub",
                StartTime = DateTime.UtcNow,
                EndTime = DateTime.UtcNow,
                Results = new List<OperationItemResult>()
            });

        public Task<IReadOnlyList<TweakDefinition>> GetSmartRecommendationsAsync(
            IReadOnlyList<TweakDefinition> catalog,
            ITweakService tweakService)
            => Task.FromResult<IReadOnlyList<TweakDefinition>>(Array.Empty<TweakDefinition>());
    }

    private sealed class FakeNetworkOptimizerService : INetworkOptimizerService
    {
        public bool SetCalled { get; private set; }
        public bool LastRequestedDisable { get; private set; }
        private bool _nagleDisabled;

        public Task<IReadOnlyList<DnsBenchmarkResult>> BenchmarkDnsProvidersAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DnsBenchmarkResult>>(Array.Empty<DnsBenchmarkResult>());

        public Task<bool> ApplyDnsAsync(string primaryDns, string secondaryDns, CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> ResetDnsToDhcpAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(true);

        public Task<bool> DetectNagleAlgorithmDisabledAsync()
            => Task.FromResult(_nagleDisabled);

        public Task<bool> SetNagleAlgorithmStateAsync(bool disableNagle, CancellationToken cancellationToken = default)
        {
            SetCalled = true;
            LastRequestedDisable = disableNagle;
            _nagleDisabled = disableNagle;
            return Task.FromResult(true);
        }

        public Task<IReadOnlyList<string>> GetActiveNetworkAdapterGuidsAsync()
            => Task.FromResult<IReadOnlyList<string>>(new[] { "{TEST-GUID}" });
    }
}
