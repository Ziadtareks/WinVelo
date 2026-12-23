using System;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using WinVelo.App.Services;
using WinVelo.Core.Interfaces;
using WinVelo.App.Localization;
using WinVelo.Modules.Tweaks;

namespace WinVelo.App.ViewModels;

public sealed partial class ToolsViewModel : ObservableObject
{
    private const string OosuUrl = "https://www.oo-software.com/en/shutup10";

    private readonly ISystemRestoreService? _restoreService;
    private readonly ITweakService? _tweakService;
    private readonly IShellService? _shell;

    public AppxViewModel? AppxVM { get; }
    public StartupViewModel StartupVM { get; }
    public UpdatesViewModel UpdatesVM { get; }
    public ConfigViewModel ConfigVM { get; }
    public ToolboxViewModel ToolboxVM { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverview))]
    [NotifyPropertyChangedFor(nameof(IsSubtoolOpen))]
    private string _activeTool = ""; // Empty = overview tile grid

    public bool IsOverview => string.IsNullOrEmpty(ActiveTool);
    public bool IsSubtoolOpen => !string.IsNullOrEmpty(ActiveTool);

    [ObservableProperty]
    private string _restorePointDescription = "WinVelo Checkpoint";

    [ObservableProperty]
    private string _restoreStatusText = string.Empty;

    [ObservableProperty]
    private int _restorePointCount;

    [ObservableProperty]
    private bool _isRestoreEnabled;

    [ObservableProperty]
    private bool _isCreatingRestorePoint;

    [ObservableProperty]
    private string _powerPlanStatusText = LocalizationManager.T("Choose a power plan. Balanced is the Windows default.");

    public ToolsViewModel(
        StartupViewModel startupVM,
        UpdatesViewModel updatesVM,
        ConfigViewModel configVM,
        ToolboxViewModel toolboxVM,
        ISystemRestoreService? restoreService = null,
        ITweakService? tweakService = null,
        IShellService? shell = null)
    {
        StartupVM = startupVM;
        UpdatesVM = updatesVM;
        ConfigVM = configVM;
        ToolboxVM = toolboxVM;
        _restoreService = restoreService;
        _tweakService = tweakService;
        _shell = shell;
        if (shell != null) AppxVM = new AppxViewModel(shell);

    }

    [RelayCommand]
    public void SelectTool(string? toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName) || string.Equals(toolName, "Overview", StringComparison.OrdinalIgnoreCase))
        {
            ActiveTool = "";
            return;
        }

        ActiveTool = toolName switch
        {
            "Startup" or "StartupApps" => "Startup",
            "Services" or "ServicesManager" => "Services",
            "Cleaner" or "SmartCleaner" => "Cleaner",
            "DNS" or "Network" or "DnsSwitcher" => "DNS",
            "Fixes" or "FixesCenter" or "Repairs" => "Fixes",
            "Updates" or "WindowsUpdates" or "UpdateMode" => "Updates",
            "Features" or "OptionalFeatures" => "Features",
            "RestorePoints" or "Restore" or "SystemRestore" => "RestorePoints",
            "PowerPlan" or "Power" or "Performance" => "PowerPlan",
            _ => toolName
        };

        if (ActiveTool == "RestorePoints")
        {
            _ = RefreshRestoreInfoAsync();
        }
        if (ActiveTool == "Startup") _ = StartupVM.RefreshAsync();
        if (ActiveTool == "Appx" && AppxVM != null) _ = AppxVM.RefreshAsync();
        if (ActiveTool == "Features") _ = ConfigVM.RefreshFeatureStatesAsync();
        if (ActiveTool == "DNS") _ = ToolboxVM.RefreshDnsAdaptersAsync();
    }

    [RelayCommand]
    public void BackToOverview()
    {
        ActiveTool = "";
    }

    [ObservableProperty]
    private bool _isRefreshingRestoreInfo;

    public async Task RefreshRestoreInfoAsync()
    {
        if (_restoreService == null)
        {
            IsRestoreEnabled = false;
            RestorePointCount = 0;
            RestoreStatusText = LocalizationManager.T("Restore service not available.");
            return;
        }

        if (IsRefreshingRestoreInfo) return;
        IsRefreshingRestoreInfo = true;
        try
        {
            var info = await Task.Run(() => (
                Enabled: _restoreService.IsSystemRestoreEnabled(),
                Count: _restoreService.GetRestorePointCount()));
            IsRestoreEnabled = info.Enabled;
            RestorePointCount = info.Count;
            RestoreStatusText = IsRestoreEnabled
                ? LocalizationManager.T("System Restore is enabled. {0} restore point(s) found.", RestorePointCount)
                : LocalizationManager.T("System Protection is currently turned off in Windows.");
        }
        catch (Exception ex)
        {
            RestoreStatusText = LocalizationManager.T("Unable to read restore points: {0}", ex.Message);
        }
        finally { IsRefreshingRestoreInfo = false; }
    }

    [RelayCommand]
    public async Task CreateRestorePointAsync()
    {
        if (!AppAdminGuard.EnsureAdmin("create a Windows System Restore point"))
        {
            RestoreStatusText = LocalizationManager.T("Administrator privileges required to create a restore point.");
            return;
        }

        if (_restoreService == null)
        {
            RestoreStatusText = LocalizationManager.T("Restore service not available.");
            return;
        }

        IsCreatingRestorePoint = true;
        RestoreStatusText = LocalizationManager.T("Creating Windows System Restore point...");
        await Task.Yield();

        try
        {
            string desc = string.IsNullOrWhiteSpace(RestorePointDescription) ? "WinVelo Checkpoint" : RestorePointDescription.Trim();
            var result = await Task.Run(() => _restoreService.CreateRestorePoint(desc));

            if (result.Success)
            {
                RestoreStatusText = LocalizationManager.T("Restore point created successfully (Seq #{0}).", result.SequenceNumber);
            }
            else if (result.WasThrottledOrSkipped)
            {
                RestoreStatusText = LocalizationManager.T("Windows throttled restore point creation (24-hour frequency limit). Existing restore point preserved.");
            }
            else
            {
                RestoreStatusText = LocalizationManager.T("Failed to create restore point: {0}", result.ErrorMessage ?? LocalizationManager.T("Unknown error"));
            }

            await RefreshRestoreInfoAsync();
        }
        catch (Exception ex)
        {
            RestoreStatusText = LocalizationManager.T("Restore point creation failed: {0}", ex.Message);
        }
        finally
        {
            IsCreatingRestorePoint = false;
        }
    }

    [RelayCommand]
    public async Task ApplyPowerPlanAsync(string? plan)
    {
        if (string.IsNullOrWhiteSpace(plan))
        {
            return;
        }

        if (!AppAdminGuard.EnsureAdmin("change the Windows power plan"))
        {
            PowerPlanStatusText = LocalizationManager.T("Administrator privileges required to change the power plan.");
            return;
        }

        if (_tweakService == null)
        {
            PowerPlanStatusText = LocalizationManager.T("Power plan controls are not available.");
            return;
        }

        string selectedPlan = plan.Trim();
        PowerPlanStatusText = LocalizationManager.T("Changing the Windows power plan...");

        try
        {
            bool success = await _tweakService.SetPerformancePlanAsync(selectedPlan);
            PowerPlanStatusText = success
                ? LocalizationManager.T("Power plan changed to {0}.", selectedPlan)
                : LocalizationManager.T("Could not change the power plan. Windows may require administrator rights.");
        }
        catch (Exception ex)
        {
            PowerPlanStatusText = LocalizationManager.T("Power plan change failed: {0}", ex.Message);
        }
    }

    [RelayCommand]
    public void OpenOosu()
    {
        _shell?.OpenUrl(OosuUrl);
    }
}
