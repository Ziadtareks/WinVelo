using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using WinVelo.Core.Models;
using Xunit;

namespace WinVelo.Tests.CatalogTests;

public sealed class WinUtilParityTests
{
    [Fact]
    public void StorageSenseDisable_CoversUpstreamButtonAndMirrorsEnableTweak()
    {
        var tweaks = LoadTweaks();
        var disable = Assert.Single(tweaks, t => string.Equals(t.Origin, "WPFTweaksStorage", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("performance.system.storage-sense-disable", disable.Id);
        Assert.Equal(0, disable.Detect.ExpectedValue!.Value.GetInt32());
        Assert.Equal(0, Assert.Single(disable.Apply).Data!.Value.GetInt32());
        Assert.Equal(1, Assert.Single(disable.Undo).Data!.Value.GetInt32());
        Assert.Contains("performance.system.storage-sense", disable.OppositeOf!);

        var enable = Assert.Single(tweaks, t => t.Id == "performance.system.storage-sense");
        Assert.Contains(disable.Id, enable.OppositeOf!);
    }

    [Fact]
    public void UpstreamTweaks_CommittedManifest_AllMappedOrExcluded()
    {
        string root = FindRepoRoot();
        string manifestPath = Path.Combine(root, "src", "WinVelo.Tests", "Fixtures", "winutil-tweaks-7514faf.json");
        using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var keys = manifest.RootElement.GetProperty("keys")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToList();

        Assert.Equal(67, keys.Count);
        Assert.Equal(keys.Count, keys.Distinct(StringComparer.OrdinalIgnoreCase).Count());

        var tweaks = LoadTweaks();
        var mapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tweak in tweaks)
        {
            if (!string.IsNullOrWhiteSpace(tweak.Origin))
            {
                mapped.Add(tweak.Origin);
            }
            mapped.Add(tweak.Id);
            if (tweak.Aliases != null)
            {
                foreach (string alias in tweak.Aliases)
                {
                    mapped.Add(alias);
                }
            }
        }

        using var overrides = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Catalog", "overrides.json")));
        var excluded = overrides.RootElement.GetProperty("excludedTweaks")
            .EnumerateObject()
            .Select(p => p.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var missing = keys
            .Where(key => !mapped.Contains(key) && !excluded.Contains(key) && !DeprecatedTweaks.IsDeprecated(key))
            .ToList();
        Assert.Empty(missing);

        string commit = manifest.RootElement.GetProperty("commit").GetString()!;
        string docs = File.ReadAllText(Path.Combine(root, "docs", "UPSTREAM.md"));
        Assert.Contains(commit, docs);
        foreach (string key in excluded)
        {
            Assert.True(docs.Contains(key, StringComparison.OrdinalIgnoreCase), $"{key} is excluded but not documented in docs/UPSTREAM.md");
        }
    }

    [Fact]
    public void MouseAccelerationUpstreamToggle_IsInverseMappedToDisableTweak()
    {
        const string upstreamKey = "WPFToggleMouseAcceleration";
        const string canonicalId = "gaming.input.disable-mouse-acceleration";

        Assert.True(DeprecatedTweaks.TryGetCanonicalId(upstreamKey, out string mappedId));
        Assert.Equal(canonicalId, mappedId);

        var tweak = Assert.Single(LoadTweaks(), t => t.Id == canonicalId);
        Assert.False(string.Equals(tweak.Origin, upstreamKey, StringComparison.OrdinalIgnoreCase));
        Assert.False(tweak.Aliases?.Contains(upstreamKey, StringComparer.OrdinalIgnoreCase) ?? false);
        Assert.Equal("0", tweak.Detect.ExpectedValue!.Value.GetString());

        var apply = tweak.Apply.Where(a => string.Equals(a.Type, "Registry", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(3, apply.Count);
        Assert.All(apply, a => Assert.Equal("0", a.Data!.Value.GetString()));

        var undo = tweak.Undo.Where(a => string.Equals(a.Type, "Registry", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(3, undo.Count);
        Assert.Equal(new[] { "1", "6", "10" }, undo.Select(a => a.Data!.Value.GetString()));
        Assert.Contains(tweak.Undo, a => string.Equals(a.Type, "PowerShell", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void TaskbarAlignmentUpstreamToggle_IsInverseMappedToLeftTweak()
    {
        const string upstreamKey = "WPFToggleTaskbarAlignment";
        const string canonicalId = "ui.taskbar.alignment-left";

        Assert.True(DeprecatedTweaks.TryGetCanonicalId(upstreamKey, out string mappedId));
        Assert.Equal(canonicalId, mappedId);

        var tweak = Assert.Single(LoadTweaks(), t => t.Id == canonicalId);
        Assert.False(string.Equals(tweak.Origin, upstreamKey, StringComparison.OrdinalIgnoreCase));
        Assert.False(tweak.Aliases?.Contains(upstreamKey, StringComparer.OrdinalIgnoreCase) ?? false);
        Assert.Equal(0, tweak.Detect.ExpectedValue!.Value.GetInt32());
        Assert.Equal(0, Assert.Single(tweak.Apply).Data!.Value.GetInt32());
        Assert.Equal(1, Assert.Single(tweak.Undo).Data!.Value.GetInt32());
        Assert.True(tweak.RequiresExplorerRestart);
    }

    [Fact]
    public void TaskViewUpstreamToggle_IsInverseMappedToHideTweak()
    {
        const string upstreamKey = "WPFToggleTaskView";
        const string canonicalId = "ui.taskbar.disable-task-view-button";

        Assert.True(DeprecatedTweaks.TryGetCanonicalId(upstreamKey, out string mappedId));
        Assert.Equal(canonicalId, mappedId);

        var tweak = Assert.Single(LoadTweaks(), t => t.Id == canonicalId);
        Assert.False(string.Equals(tweak.Origin, upstreamKey, StringComparison.OrdinalIgnoreCase));
        Assert.False(tweak.Aliases?.Contains(upstreamKey, StringComparer.OrdinalIgnoreCase) ?? false);
        Assert.Equal(0, tweak.Detect.ExpectedValue!.Value.GetInt32());
        Assert.Equal(0, Assert.Single(tweak.Apply).Data!.Value.GetInt32());
        Assert.Equal(1, Assert.Single(tweak.Undo).Data!.Value.GetInt32());
        Assert.True(tweak.RequiresExplorerRestart);
    }

    [Fact]
    public void ToolsTab_ExposesPowerPlanAndOfficialOosuLink()
    {
        string root = FindRepoRoot();
        string xaml = File.ReadAllText(Path.Combine(root, "src", "WinVelo.App", "Views", "ToolsTabView.xaml"));
        string viewModel = File.ReadAllText(Path.Combine(root, "src", "WinVelo.App", "ViewModels", "ToolsViewModel.cs"));

        Assert.Contains("AutomationProperties.AutomationId=\"Tool_PowerPlan\"", xaml);
        Assert.Contains("Command=\"{Binding ApplyPowerPlanCommand}\"", xaml);
        Assert.Contains("CommandParameter=\"Ultimate Performance\"", xaml);
        Assert.Contains("AutomationProperties.AutomationId=\"Tool_OOSU\"", xaml);
        Assert.Contains("Command=\"{Binding OpenOosuCommand}\"", xaml);
        Assert.Contains("SetPerformancePlanAsync", viewModel);
        Assert.Contains("https://www.oo-software.com/en/shutup10", viewModel);
    }

    [Fact]
    public void DocumentationAndOverrides_AreHonestAboutExclusionsAndCounts()
    {
        string root = FindRepoRoot();
        string overridesJson = File.ReadAllText(Path.Combine(root, "Catalog", "overrides.json"));
        using var overrides = JsonDocument.Parse(overridesJson);
        var excludedTweaks = overrides.RootElement.GetProperty("excludedTweaks");

        Assert.True(excludedTweaks.TryGetProperty("WPFTweaksBlockAdobeNet", out _));
        Assert.True(excludedTweaks.TryGetProperty("WPFToggleHideSettingsHome", out _));
        Assert.True(excludedTweaks.TryGetProperty("WPFOOSUbutton", out _));
        Assert.True(excludedTweaks.TryGetProperty("WPFAddUltPerf", out _));
        Assert.True(excludedTweaks.TryGetProperty("WPFRemoveUltPerf", out _));
        Assert.True(excludedTweaks.TryGetProperty("WPFchangedns", out _));

        string docs = File.ReadAllText(Path.Combine(root, "docs", "UPSTREAM.md"));
        Assert.Contains("7514faf0d0f4bff9b6c5d9213426ab52520cfac4", docs);
        Assert.Contains("WPFToggleMouseAcceleration", docs);
        Assert.Contains("WPFToggleTaskbarAlignment", docs);
        Assert.Contains("WPFToggleTaskView", docs);
        Assert.Contains("142 of 146", docs);
        Assert.Contains("Curated app catalog", docs);
        Assert.Contains("does not delete power schemes", docs);
        Assert.DoesNotContain("Power Plan Dropdown", docs, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("100% ported across all 10 categories", docs, StringComparison.OrdinalIgnoreCase);

        string readme = File.ReadAllText(Path.Combine(root, "README.md"));
        Assert.Contains("badge/tweaks-141-", readme);
    }

    private static List<TweakDefinition> LoadTweaks()
    {
        string tweaksDir = Path.Combine(FindRepoRoot(), "Catalog", "Tweaks");
        var result = new List<TweakDefinition>();
        var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        foreach (string file in Directory.GetFiles(tweaksDir, "*.json", SearchOption.AllDirectories))
        {
            var tweaks = JsonSerializer.Deserialize<List<TweakDefinition>>(File.ReadAllText(file), options);
            if (tweaks != null)
            {
                result.AddRange(tweaks);
            }
        }

        return result;
    }

    private static string FindRepoRoot()
    {
        string? dir = AppContext.BaseDirectory;
        while (dir != null)
        {
            if (Directory.Exists(Path.Combine(dir, "Catalog")) && File.Exists(Path.Combine(dir, "WinVelo.sln")))
            {
                return dir;
            }
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new InvalidOperationException("Could not locate the WinVelo repository root.");
    }
}
