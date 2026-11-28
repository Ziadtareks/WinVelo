using System;
using System.IO;
using System.Threading.Tasks;
using WinVelo.Core.Engine.Runners;
using WinVelo.Core.Models;
using WinVelo.Simulation;
using Xunit;

namespace WinVelo.Tests.EngineTests;

public sealed class BackupRoundTripTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "WinVeloBackupRoundTrip_" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Theory]
    [InlineData("Binary", "Value")]
    [InlineData("MultiString", "Value")]
    [InlineData("String", "")]
    public async Task Snapshot_RestoresOriginalTypeAndDefaultValues(string kind, string valueName)
    {
        const string key = @"Software\WinVeloBackupTest";
        object original = kind switch { "Binary" => new byte[] { 0, 1, 255 }, "MultiString" => new[] { "first", "second" }, _ => "original" };
        var registry = new FakeRegistryService();
        registry.SetValue("HKCU", key, valueName, original, kind);
        var backup = new BackupManager(registry, new FakeServicesService(), new FakeRestoreService(), _root);
        var tweak = new TweakDefinition
        {
            Id = "backup.test", Apply = new() { new() { Type = "Registry", Hive = "HKCU", Key = key, ValueName = valueName, Operation = "Set" } }
        };
        string path = await backup.CreateSnapshotAsync(new[] { tweak });
        registry.SetValue("HKCU", key, valueName, "changed", "String");

        Assert.True(await backup.RestoreBackupAsync(Path.GetFileName(path)));
        var restored = registry.GetValue("HKCU", key, valueName);
        Assert.NotNull(restored);
        Assert.Equal(original.GetType(), restored.GetType());
        Assert.Equivalent(original, restored);
        Assert.Equal(kind, registry.GetValueKind("HKCU", key, valueName));
    }
}
