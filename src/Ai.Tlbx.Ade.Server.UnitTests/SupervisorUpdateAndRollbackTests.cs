extern alias Supervisor;

using Ai.Tlbx.Ade.Common.Identity;
using Ai.Tlbx.Ade.Server.Services.Updates;
using Supervisor::Ai.Tlbx.Ade.Supervisor;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class SupervisorUpdateAndRollbackTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _installRoot;
    private readonly string _settingsDir;

    public SupervisorUpdateAndRollbackTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"tlbx-supervisor-test-{Guid.NewGuid():N}");
        _installRoot = Path.Combine(_tempRoot, "install");
        _settingsDir = Path.Combine(_tempRoot, "settings");
        Directory.CreateDirectory(_installRoot);
        Directory.CreateDirectory(_settingsDir);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
        }
    }

    private string CreateFakeVersion(string version)
    {
        var versionDir = TlbxRuntimeLayout.GetVersionDirectory(_installRoot, version);
        Directory.CreateDirectory(versionDir);
        var serverPath = Path.Combine(versionDir, TlbxRuntimeLayout.ServerBinaryName);
        File.WriteAllText(serverPath, $"fake-server-{version}");
        return serverPath;
    }

    [Fact]
    public void TryResolveManagedRoot_IdentifiesVersionedServerLayout()
    {
        var serverPath = CreateFakeVersion("12.0.0-dev");

        Assert.True(TlbxRuntimeLayout.TryResolveManagedRoot(serverPath, out var root, out var version));
        Assert.Equal(Path.GetFullPath(_installRoot), Path.GetFullPath(root));
        Assert.Equal("12.0.0-dev", version);

        var flatPath = Path.Combine(_installRoot, TlbxRuntimeLayout.ServerBinaryName);
        Assert.False(TlbxRuntimeLayout.TryResolveManagedRoot(flatPath, out _, out _));
    }

    [Fact]
    public void PromotePendingVersionIfValid_UpdatesCurrentAndPreviousPointers()
    {
        CreateFakeVersion("12.0.0-dev");
        CreateFakeVersion("12.0.1-dev");
        TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(_installRoot), "12.0.0-dev");
        TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetPendingPointerPath(_installRoot), "12.0.1-dev");

        var logs = new List<string>();
        var previous = SupervisorEngine.PromotePendingVersionIfValid(_installRoot, logs.Add);

        Assert.Equal("12.0.0-dev", previous);
        Assert.Equal("12.0.1-dev", TlbxRuntimeLayout.ReadVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(_installRoot)));
        Assert.Equal("12.0.0-dev", TlbxRuntimeLayout.ReadVersionPointer(TlbxRuntimeLayout.GetPreviousPointerPath(_installRoot)));
        Assert.Null(TlbxRuntimeLayout.ReadVersionPointer(TlbxRuntimeLayout.GetPendingPointerPath(_installRoot)));
    }

    [Fact]
    public async Task RunAsync_PromotesPendingOnExitCode42_AndAutoRollsBackOnFastCrash()
    {
        CreateFakeVersion("12.0.0-dev");
        CreateFakeVersion("12.0.1-dev");
        TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(_installRoot), "12.0.0-dev");

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero));
        var launches = new List<string>();
        var logs = new List<string>();
        using var cts = new CancellationTokenSource();

        var options = new SupervisorOptions(
            InstallRoot: _installRoot,
            SettingsDirectory: _settingsDir,
            ForwardedArgs: ["--port", "4000"],
            RollbackWindow: TimeSpan.FromSeconds(15),
            CrashBackoffInitial: TimeSpan.FromMilliseconds(1),
            CrashBackoffMax: TimeSpan.FromMilliseconds(5));

        var engine = new SupervisorEngine(
            options,
            logs.Add,
            runChildAsync: (binaryPath, version, _, _) =>
            {
                launches.Add(version ?? Path.GetFileName(binaryPath));

                if (launches.Count == 1)
                {
                    // First run (12.0.0-dev) runs fine, stages pending 12.0.1-dev, and exits with 42.
                    fakeTime.Advance(TimeSpan.FromSeconds(60));
                    TlbxRuntimeLayout.AtomicWriteVersionPointer(
                        TlbxRuntimeLayout.GetPendingPointerPath(_installRoot),
                        "12.0.1-dev");
                    return Task.FromResult(TlbxRuntimeLayout.RestartForUpdateExitCode);
                }

                if (launches.Count == 2)
                {
                    // New version (12.0.1-dev) crashes immediately (within 15s rollback window).
                    fakeTime.Advance(TimeSpan.FromSeconds(2));
                    return Task.FromResult(1);
                }

                // Third launch should be automatically rolled back to 12.0.0-dev!
                cts.Cancel();
                return Task.FromResult(0);
            },
            timeProvider: fakeTime);

        await engine.RunAsync(cts.Token);

        Assert.Equal(["12.0.0-dev", "12.0.1-dev", "12.0.0-dev"], launches);
        Assert.Equal("12.0.0-dev", TlbxRuntimeLayout.ReadVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(_installRoot)));

        var updateResultPath = Path.Combine(_settingsDir, "update-result.json");
        Assert.True(File.Exists(updateResultPath));
        var resultJson = await File.ReadAllTextAsync(updateResultPath, TestContext.Current.CancellationToken);
        Assert.Contains("\"rollbackAttempted\":true", resultJson, StringComparison.Ordinal);
        Assert.Contains("12.0.0-dev", resultJson, StringComparison.Ordinal);
    }

    [Fact]
    public void PruneOldVersions_PreservesCurrentAndPreviousAndDeletesOlder()
    {
        CreateFakeVersion("12.0.0-dev");
        CreateFakeVersion("12.0.1-dev");
        CreateFakeVersion("12.0.2-dev");

        var logs = new List<string>();
        SupervisorEngine.PruneOldVersions(_installRoot, "12.0.2-dev", "12.0.1-dev", logs.Add);

        Assert.False(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.0-dev")));
        Assert.True(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.1-dev")));
        Assert.True(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.2-dev")));
    }

    [Fact]
    public void PruneOldVersions_DeletesAllOldVersionsAndPreviousPointer_WhilePreservingActiveAndPending()
    {
        CreateFakeVersion("12.0.0-dev");
        CreateFakeVersion("12.0.1-dev");
        CreateFakeVersion("12.0.2-dev");
        CreateFakeVersion("12.0.3-dev");
        TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetPreviousPointerPath(_installRoot), "12.0.1-dev");
        TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetPendingPointerPath(_installRoot), "12.0.3-dev");

        var logs = new List<string>();
        SupervisorEngine.PruneOldVersions(_installRoot, "12.0.2-dev", previousVersion: null, logs.Add);

        Assert.False(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.0-dev")));
        Assert.False(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.1-dev")));
        Assert.True(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.2-dev")));
        Assert.True(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.3-dev")));
        Assert.False(File.Exists(TlbxRuntimeLayout.GetPreviousPointerPath(_installRoot)));
    }

    [Fact]
    public void PruneOldVersions_DeletesUnlockedServerBinary_WhenAnotherFileInOldVersionIsLocked()
    {
        var oldServerPath = CreateFakeVersion("12.0.0-dev");
        var lockedPath = Path.Combine(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.0-dev"), TlbxRuntimeLayout.PtyHostBinaryName);
        File.WriteAllText(lockedPath, "locked-pty");
        CreateFakeVersion("12.0.1-dev");

        using var lockStream = new FileStream(lockedPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var logs = new List<string>();
        SupervisorEngine.PruneOldVersions(_installRoot, "12.0.1-dev", previousVersion: null, logs.Add);

        Assert.False(File.Exists(oldServerPath));
        Assert.True(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.1-dev")));
    }

    [Fact]
    public async Task RunAsync_PrunesOldVersionsOnNormalUpdateCycle_AfterRollbackWindow()
    {
        CreateFakeVersion("12.0.0-dev");
        CreateFakeVersion("12.0.1-dev");
        CreateFakeVersion("12.0.2-dev");
        TlbxRuntimeLayout.AtomicWriteVersionPointer(TlbxRuntimeLayout.GetCurrentPointerPath(_installRoot), "12.0.1-dev");

        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 17, 12, 0, 0, TimeSpan.Zero));
        var launches = new List<string>();
        var logs = new List<string>();
        using var cts = new CancellationTokenSource();

        var options = new SupervisorOptions(
            InstallRoot: _installRoot,
            SettingsDirectory: _settingsDir,
            ForwardedArgs: ["--port", "4000"],
            RollbackWindow: TimeSpan.FromSeconds(15),
            CrashBackoffInitial: TimeSpan.FromMilliseconds(1),
            CrashBackoffMax: TimeSpan.FromMilliseconds(5));

        var engine = new SupervisorEngine(
            options,
            logs.Add,
            runChildAsync: (binaryPath, version, _, _) =>
            {
                launches.Add(version ?? Path.GetFileName(binaryPath));

                if (launches.Count == 1)
                {
                    // Stage update to 12.0.2-dev and exit with 42 after running past rollback window.
                    fakeTime.Advance(TimeSpan.FromSeconds(60));
                    TlbxRuntimeLayout.AtomicWriteVersionPointer(
                        TlbxRuntimeLayout.GetPendingPointerPath(_installRoot),
                        "12.0.2-dev");
                    return Task.FromResult(TlbxRuntimeLayout.RestartForUpdateExitCode);
                }

                // Launch 1 pruned 12.0.0-dev while preserving pending 12.0.2-dev!
                Assert.False(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.0-dev")));

                // Second launch is 12.0.2-dev; survives past rollback window and exits cleanly.
                fakeTime.Advance(TimeSpan.FromSeconds(30));
                return Task.FromResult(0);
            },
            timeProvider: fakeTime);

        await engine.RunAsync(cts.Token);

        Assert.Equal(["12.0.1-dev", "12.0.2-dev"], launches);
        Assert.False(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.1-dev")));
        Assert.True(Directory.Exists(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.2-dev")));
        Assert.False(File.Exists(TlbxRuntimeLayout.GetPreviousPointerPath(_installRoot)));
    }

    [Fact]
    public void StageManagedVersionUpdate_StagesFilesAndWritesPendingPointer()
    {
        var extractedDir = Path.Combine(_tempRoot, "extracted");
        Directory.CreateDirectory(extractedDir);
        File.WriteAllText(Path.Combine(extractedDir, TlbxRuntimeLayout.ServerBinaryName), "new-server");
        File.WriteAllText(Path.Combine(extractedDir, TlbxRuntimeLayout.PtyHostBinaryName), "new-pty");
        File.WriteAllText(Path.Combine(extractedDir, TlbxRuntimeLayout.AgentHostBinaryName), "new-agent");
        File.WriteAllText(Path.Combine(extractedDir, "version.json"), """{"web":"12.0.2-dev","pty":"12.0.2-dev"}""");

        var artifacts = new UpdateArtifacts(
            Path.Combine(_settingsDir, "update.log"),
            Path.Combine(_settingsDir, "update-result.json"));

        var result = UpdateService.StageManagedVersionUpdate(
            _installRoot,
            extractedDir,
            "12.0.2-dev",
            artifacts);

        Assert.True(result.Success, result.Message);
        Assert.Equal("12.0.2-dev", TlbxRuntimeLayout.ReadVersionPointer(TlbxRuntimeLayout.GetPendingPointerPath(_installRoot)));
        Assert.True(File.Exists(Path.Combine(TlbxRuntimeLayout.GetVersionDirectory(_installRoot, "12.0.2-dev"), TlbxRuntimeLayout.ServerBinaryName)));
        Assert.True(File.Exists(artifacts.ResultPath));
        Assert.True(File.Exists(Path.Combine(extractedDir, "version.json")));
    }

    [Fact]
    public async Task LegacyMigration_CleansFailedAndInterruptedPayloadsWithoutTouchingActiveWork()
    {
        var preserved = Path.Combine(_installRoot, "current.txt");
        File.WriteAllText(preserved, "12.0.0");
        var stale = Directory.CreateDirectory(Path.Combine(_installRoot, ".tlbx-bridge-staging"));
        File.WriteAllText(Path.Combine(stale.FullName, "partial.tar.gz"), "partial");

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            LegacyBridgeTrampoline.WithMigrationStageAsync(_installRoot, async stage =>
            {
                Assert.Empty(Directory.GetFileSystemEntries(stage));
                var archive = Path.Combine(stage, "archive");
                File.WriteAllText(archive, "in use");
                await Assert.ThrowsAnyAsync<IOException>(() =>
                    LegacyBridgeTrampoline.WithMigrationStageAsync(_installRoot, _ => Task.FromResult(0)));
                Assert.Equal("in use", File.ReadAllText(archive));
                throw new InvalidDataException("Interrupted extraction");
            }));
        Assert.False(Directory.Exists(stale.FullName));
        Assert.Equal(0, await LegacyBridgeTrampoline.WithMigrationStageAsync(_installRoot, stage =>
        {
            Directory.CreateDirectory(Path.Combine(stage, "payload"));
            return Task.FromResult(0);
        }));
        Assert.False(Directory.Exists(stale.FullName));
        Assert.Equal("12.0.0", File.ReadAllText(preserved));
    }

    [Fact]
    public async Task LegacyMigration_RejectsLinkedStage()
    {
        if (OperatingSystem.IsWindows()) return;
        var marker = Path.Combine(_settingsDir, "settings.json");
        File.WriteAllText(marker, "preserve");
        Directory.CreateSymbolicLink(Path.Combine(_installRoot, ".tlbx-bridge-staging"), _settingsDir);
        await Assert.ThrowsAsync<IOException>(() =>
            LegacyBridgeTrampoline.WithMigrationStageAsync(_installRoot, _ => Task.FromResult(0)));
        Assert.Equal("preserve", File.ReadAllText(marker));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(403)]
    public async Task LegacyMigration_OnlyRecoversExpiredArchivesFromExactRelease(int status)
    {
        const string version = "12.16.8-dev";
        var url = LegacyBridgeTrampoline.BuildArchiveDownloadUrl(version, "dev", "linux-arm64");
        using var handler = new BridgeHandler(status);
#pragma warning disable IDISP014
        using var http = new HttpClient(handler, disposeHandler: false);
#pragma warning restore IDISP014
        using var payload = new MemoryStream();
        async Task Download() => await LegacyBridgeTrampoline.DownloadArchiveAsync(http, url, version, payload, _ => { }, CancellationToken.None);
        if (status == 403)
        {
            await Assert.ThrowsAsync<HttpRequestException>(Download);
            Assert.Single(handler.Urls);
            Assert.Equal(0, payload.Length);
            return;
        }
        await Download();
        Assert.Equal([url, "https://github.com/tlbx-ai/tlbx/releases/download/v12.16.8-dev/mt-linux-arm64.tar.gz"], handler.Urls);
        Assert.Equal("archive", System.Text.Encoding.UTF8.GetString(payload.ToArray()));
    }

    private sealed class BridgeHandler(int status) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Urls.Add(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)(Urls.Count == 1 ? status : 200))
            {
                Content = new StringContent(Urls.Count == 1 ? "error" : "archive")
            });
        }
    }

    [Fact]
    public void LegacyBridgeTrampoline_DetectsMtAndBuildsExactDistributionUrl()
    {
        Assert.True(LegacyBridgeTrampoline.IsInvokedAsLegacyMt(@"C:\Program Files\MidTerm\mt.exe"));
        Assert.True(LegacyBridgeTrampoline.IsInvokedAsLegacyMt("/usr/local/bin/mt"));
        Assert.False(LegacyBridgeTrampoline.IsInvokedAsLegacyMt(@"C:\Program Files\tlbx\tlbx.exe"));
        Assert.False(LegacyBridgeTrampoline.IsInvokedAsLegacyMt("/usr/local/lib/tlbx/tlbx"));

        Assert.Equal(
            "https://builds.tlbx.ai/dev/12.0.3-dev/win-x64/mt-win-x64.zip",
            LegacyBridgeTrampoline.BuildArchiveDownloadUrl("v12.0.3-dev", "dev", "win-x64"));
        Assert.Equal(
            "https://builds.tlbx.ai/main/12.0.3/osx-arm64/mt-osx-arm64.tar.gz",
            LegacyBridgeTrampoline.BuildArchiveDownloadUrl("12.0.3", "stable", "osx-arm64"));
    }
}
