using System.Diagnostics;
using Ai.Tlbx.Ade.Server.Services.Elevated;
using Ai.Tlbx.Ade.Server.Services.Secrets;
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

        await svc.ApproveAsync(requestId, null, TestContext.Current.CancellationToken);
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

    [Fact]
    public async Task Sudo_WrongPasswordKeepsRequestPendingAndRightPasswordRunsApprovedBytes()
    {
        EnableElevated();
        var sudo = new FakeSudo("right pass");
        var svc = new ElevatedExecutionService(_settings, () => false, () => "user", sudo: sudo);
        var (requestId, run) = await SubmitAsync(svc);
        Assert.True(svc.GetStatus().Available);
        Assert.True(svc.GetSnapshot().Items.Single().RequiresPassword);

        var rejected = await Assert.ThrowsAsync<ElevatedAccessException>(() =>
            svc.ApproveAsync(requestId, new ElevatedApprovalRequest { SudoPassword = "wrong", RememberSudoPassword = true }, TestContext.Current.CancellationToken));
        Assert.Equal("TLBX_ELEVATED_SUDO_REJECTED", rejected.ErrorCode);
        var missing = await Assert.ThrowsAsync<ElevatedAccessException>(() =>
            svc.ApproveAsync(requestId, null, TestContext.Current.CancellationToken));
        Assert.Equal("TLBX_ELEVATED_SUDO_PASSWORD_REQUIRED", missing.ErrorCode);
        Assert.Null(_settings.SecretStorage.GetSecret(SecretKeys.SudoPassword));
        Assert.Null(sudo.Executed);

        await svc.ApproveAsync(requestId, new ElevatedApprovalRequest { SudoPassword = "right pass" }, TestContext.Current.CancellationToken);
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        Assert.Equal("completed", result.Status);
        Assert.Equal("id -u", System.Text.Encoding.UTF8.GetString(sudo.Executed!.Script));
        Assert.Equal(_tempDir, sudo.Executed.WorkingDirectory);
        Assert.Null(_settings.SecretStorage.GetSecret(SecretKeys.SudoPassword));
        Assert.Empty(Directory.GetFiles(Path.Combine(_tempDir, "elevated-snapshots")));
        var audit = await File.ReadAllTextAsync(Path.Combine(_tempDir, "elevated-audit.jsonl"), TestContext.Current.CancellationToken);
        Assert.DoesNotContain("right pass", audit, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sudo_RememberedPasswordIsReusedUntilSudoRejectsIt()
    {
        EnableElevated();
        var sudo = new FakeSudo("first");
        var svc = new ElevatedExecutionService(_settings, () => false, () => "user", sudo: sudo);
        await svc.StoreSudoPasswordAsync("first", TestContext.Current.CancellationToken);

        var (firstId, firstRun) = await SubmitAsync(svc);
        Assert.False(svc.GetSnapshot().Items.Single().RequiresPassword);
        await svc.ApproveAsync(firstId, null, TestContext.Current.CancellationToken);
        Assert.Equal("completed", (await firstRun.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Status);

        sudo.Password = "changed";
        var (secondId, secondRun) = await SubmitAsync(svc);
        await Assert.ThrowsAsync<ElevatedAccessException>(() => svc.ApproveAsync(secondId, null, TestContext.Current.CancellationToken));
        Assert.Null(_settings.SecretStorage.GetSecret(SecretKeys.SudoPassword));
        Assert.True(svc.GetSnapshot().Items.Single().RequiresPassword);
        svc.Deny(secondId, null);
        Assert.Equal("denied", (await secondRun.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken)).Status);
    }

    private async Task<(string RequestId, Task<ElevatedRunResponse> Run)> SubmitAsync(ElevatedExecutionService svc)
    {
        var pendingId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnState(ElevatedStateMessage msg)
        {
            if (msg.Item is { State: "pending" } item) pendingId.TrySetResult(item.RequestId);
        }

        svc.OnStateChanged += OnState;
        var run = svc.RequestAndExecuteAsync(
            new ElevatedRunRequest { Purpose = "Check", ScriptContent = "id -u", Interpreter = "bash", WorkingDirectory = _tempDir },
            "s1",
            "Test",
            TestContext.Current.CancellationToken);
        var requestId = await pendingId.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        svc.OnStateChanged -= OnState;
        return (requestId, run);
    }

    private sealed class FakeSudo(string password) : ISudoElevation
    {
        public string Password { get; set; } = password;
        public SudoCommand? Executed { get; private set; }
        public bool IsAvailable => true;

        public Task<string?> VerifyAsync(string? password, CancellationToken ct) =>
            Task.FromResult(password == Password ? null : "1 incorrect password attempt");

        public Task<ElevatedExecutionService.ProcessRunOutcome> RunAsync(string? password, SudoCommand command, CancellationToken ct)
        {
            Executed = command;
            return Task.FromResult(new ElevatedExecutionService.ProcessRunOutcome(0, "0", "", false));
        }
    }
}
