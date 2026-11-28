using System;
using WinVelo.Platform;
using Xunit;

namespace WinVelo.Tests;

public sealed class PlatformCommandTests
{
    [Fact]
    public void RestorePoint_ReadsNumericTypeAndRoundTripDate()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""
            { "SequenceNumber": 123, "Description": "Checkpoint", "RestorePointType": 12,
              "CreationTimeString": "2026-11-25T02:30:00.0000000Z" }
            """);
        var point = WindowsRestoreService.ParseRestorePointElement(document.RootElement);
        Assert.Equal(123, point.SequenceNumber);
        Assert.Equal("12", point.RestorePointType);
        Assert.Equal(new DateTime(2026, 11, 25, 2, 30, 0, DateTimeKind.Utc), point.CreationTime);
    }

    [Fact]
    public void NativeCommand_NonzeroExitCodeIsAnError()
    {
        var error = Assert.Throws<InvalidOperationException>(() => WindowsShellService.RunChecked(
            "cmd.exe", new[] { "/c", "echo denied 1>&2 & exit /b 7" }, 5));
        Assert.Contains("exit code 7", error.Message);
        Assert.Contains("denied", error.Message);
    }

    [Fact]
    public void NativeCommand_TimeoutIsAnError()
    {
        Assert.Throws<TimeoutException>(() => WindowsShellService.RunChecked(
            "powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 10" }, 1));
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("0", false)]
    public void ScheduledTaskState_ReadsXmlInsteadOfTranslatedConsoleText(string enabled, bool expected)
    {
        string xml = $"<Task xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\"><RegistrationInfo><Description>مهمة مجدولة</Description></RegistrationInfo><Settings><Enabled>{enabled}</Enabled></Settings></Task>";
        Assert.Equal(expected, WindowsTaskSchedulerService.ReadEnabledFromXml(xml));
    }
}
