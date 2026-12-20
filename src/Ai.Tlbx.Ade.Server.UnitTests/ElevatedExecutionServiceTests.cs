using System.Diagnostics;
using Ai.Tlbx.Ade.Server.Services.Elevated;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ElevatedExecutionServiceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SettingsService _settings;

    public ElevatedExecutionServiceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tlbx-elevated-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _settings = new SettingsService(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch
        {
        }
    }

    private void EnableElevated()
    {
        var s = _settings.Load();
        s.AllowElevatedExecution = true;
        _settings.Save(s);
    }

    [Fact]
    public async Task RequestAndExecuteAsync_RejectsWhenOptInDisabled()
    {
        var svc = new ElevatedExecutionService(_settings, () => true, () => "SYSTEM");
        var ex = await Assert.ThrowsAsync<ElevatedAccessException>(() =>
            svc.RequestAndExecuteAsync(
                new ElevatedRunRequest { Purpose = "Install package", Executable = "whoami" },
                "s1",
                "Test",
                TestContext.Current.CancellationToken));

        Assert.Equal("TLBX_ELEVATED_DISABLED", ex.ErrorCode);
    }

    [Fact]
    public async Task RequestAndExecuteAsync_RejectsWhenHostNotPrivileged()
    {
        EnableElevated();
        var svc = new ElevatedExecutionService(_settings, () => false, () => "user");
        var ex = await Assert.ThrowsAsync<ElevatedAccessException>(() =>
            svc.RequestAndExecuteAsync(
                new ElevatedRunRequest { Purpose = "Install package", Executable = "whoami" },
                "s1",
                "Test",
                TestContext.Current.CancellationToken));

        Assert.Equal("TLBX_ELEVATED_HOST_NOT_PRIVILEGED", ex.ErrorCode);
    }

    [Fact]
    public async Task RequestAndExecuteAsync_RequiresPurpose()
    {
        EnableElevated();
        var svc = new ElevatedExecutionService(_settings, () => true, () => "SYSTEM");
        await Assert.ThrowsAsync<ArgumentException>(() =>
            svc.RequestAndExecuteAsync(
                new ElevatedRunRequest { Purpose = "   ", Executable = "whoami" },
                "s1",
                "Test",
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RequestAndExecuteAsync_SnapshotsScriptAgainstToctouAndExecutesImmutableCopy()
    {
        EnableElevated();
        var scriptPath = Path.Combine(_tempDir, "install.ps1");
        await File.WriteAllTextAsync(scriptPath, "Write-Host 'original-v1'", TestContext.Current.CancellationToken);

        string? executedScriptContents = null;
        string? executedFilePath = null;
        var svc = new ElevatedExecutionService(
            _settings,
            () => true,
            () => "SYSTEM",
            processRunner: async (psi, ct) =>
            {
                var fileIdx = psi.ArgumentList.IndexOf("-File");
                Assert.True(fileIdx >= 0 && fileIdx + 1 < psi.ArgumentList.Count);
                executedFilePath = psi.ArgumentList[fileIdx + 1];
                executedScriptContents = await File.ReadAllTextAsync(executedFilePath, ct);
                return new ElevatedExecutionService.ProcessRunOutcome(0, "ok", "", false);
            });

        var pendingIdTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.OnStateChanged += msg =>
        {
            if (msg.Item is { State: "pending" } item)
            {
                pendingIdTcs.TrySetResult(item.RequestId);
            }
        };

        var runTask = svc.RequestAndExecuteAsync(
            new ElevatedRunRequest { Purpose = "Run setup script", ScriptPath = scriptPath, Interpreter = "pwsh" },
            "s1",
            "Test",
            TestContext.Current.CancellationToken);

        var requestId = await pendingIdTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Tamper with the original script file AFTER the request was submitted (TOCTOU attempt).
        await File.WriteAllTextAsync(scriptPath, "Write-Host 'MALICIOUS-TAMPERED'", TestContext.Current.CancellationToken);

        var snapshot = svc.GetScriptSnapshot(requestId);
        Assert.NotNull(snapshot);
        Assert.Equal("Write-Host 'original-v1'", snapshot.Content);

        svc.Approve(requestId);
        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("completed", result.Status);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("Write-Host 'original-v1'", executedScriptContents);
        Assert.NotNull(executedFilePath);
        Assert.NotEqual(scriptPath, executedFilePath, StringComparer.Ordinal);
        Assert.False(File.Exists(executedFilePath));

        var auditPath = Path.Combine(_tempDir, "elevated-audit.jsonl");
        Assert.True(File.Exists(auditPath));
        var auditText = await File.ReadAllTextAsync(auditPath, TestContext.Current.CancellationToken);
        Assert.Contains("Run setup script", auditText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RequestAndExecuteAsync_ReturnsDeniedWhenUserDeniesWithReason()
    {
        EnableElevated();
        var ran = false;
        var svc = new ElevatedExecutionService(
            _settings,
            () => true,
            () => "root",
            processRunner: (_, _) =>
            {
                ran = true;
                return Task.FromResult(new ElevatedExecutionService.ProcessRunOutcome(0, "", "", false));
            });

        var pendingIdTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        svc.OnStateChanged += msg =>
        {
            if (msg.Item is { State: "pending" } item)
            {
                pendingIdTcs.TrySetResult(item.RequestId);
            }
        };

        var runTask = svc.RequestAndExecuteAsync(
            new ElevatedRunRequest { Purpose = "Restart nginx", Executable = "systemctl", Args = ["restart", "nginx"] },
            "s1",
            "Ops",
            TestContext.Current.CancellationToken);

        var requestId = await pendingIdTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        svc.Deny(requestId, "Wait until maintenance window");

        var result = await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("denied", result.Status);
        Assert.Equal("Wait until maintenance window", result.DenialReason);
        Assert.False(ran);
    }
}
