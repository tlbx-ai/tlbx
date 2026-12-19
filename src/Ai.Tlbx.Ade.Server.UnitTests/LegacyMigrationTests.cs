extern alias Supervisor;

using Supervisor::Ai.Tlbx.Ade.Supervisor;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class LegacyMigrationTests : IDisposable
{
    private readonly string _tempRoot;

    public LegacyMigrationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"tlbx-migration-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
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

    [Fact]
    public void MigrateAndCleanup_CopiesPreservedData_RemovesLegacyDirsAndTempClutter()
    {
        var legacySettingsDir = Path.Combine(_tempRoot, "legacy-settings-MidTerm");
        var legacyInstallDir = Path.Combine(_tempRoot, "legacy-install-MidTerm");
        var targetSettingsDir = Path.Combine(_tempRoot, "tlbx-settings");
        var fakeTempDir = Path.Combine(_tempRoot, "temp");

        Directory.CreateDirectory(legacySettingsDir);
        Directory.CreateDirectory(Path.Combine(legacySettingsDir, "keys"));
        Directory.CreateDirectory(Path.Combine(legacySettingsDir, "logs"));
        Directory.CreateDirectory(legacyInstallDir);
        Directory.CreateDirectory(fakeTempDir);

        File.WriteAllText(Path.Combine(legacySettingsDir, "settings.json"), """{"port":4444}""");
        File.WriteAllText(Path.Combine(legacySettingsDir, "midterm.pem"), "FAKE-CERT");
        File.WriteAllText(Path.Combine(legacySettingsDir, "keys", "key.bin"), "KEYDATA");
        File.WriteAllText(Path.Combine(legacySettingsDir, "logs", "old.log"), "OLD-LOG");
        File.WriteAllText(Path.Combine(legacySettingsDir, "mt.exe.bak"), "OLD-BAK");

        File.WriteAllText(Path.Combine(legacyInstallDir, "mt.exe"), "OLD-MT");
        File.WriteAllText(Path.Combine(legacyInstallDir, "mthost.exe"), "OLD-MTHOST");
        File.WriteAllText(Path.Combine(legacyInstallDir, "mt.exe.mcp-1234.old"), "OLD-MCP");

        var tempScript = Path.Combine(fakeTempDir, "mt-update-abc123.ps1");
        var tempDir = Path.Combine(fakeTempDir, "midterm-update-xyz");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(tempScript, "Write-Host old");
        File.WriteAllText(Path.Combine(tempDir, "mt.exe"), "STALE");

        var logs = new List<string>();
        var report = LegacyMigration.MigrateAndCleanup(
            targetSettingsDir,
            isSystemMode: false,
            logs.Add,
            explicitLegacySettingsDirs: [legacySettingsDir],
            explicitLegacyInstallDirs: [legacyInstallDir],
            tempDirectory: fakeTempDir);

        Assert.True(report.MigratedSettings);
        Assert.Equal(3, report.CopiedFiles);
        Assert.True(report.RemovedLegacyPaths >= 4);

        // Preserved user data is copied and renamed cleanly (midterm.pem -> tlbx.pem).
        Assert.Equal("""{"port":4444}""", File.ReadAllText(Path.Combine(targetSettingsDir, "settings.json")));
        Assert.Equal("FAKE-CERT", File.ReadAllText(Path.Combine(targetSettingsDir, "tlbx.pem")));
        Assert.Equal("KEYDATA", File.ReadAllText(Path.Combine(targetSettingsDir, "keys", "key.bin")));

        // Legacy clutter & directories are removed.
        Assert.False(Directory.Exists(legacySettingsDir));
        Assert.False(Directory.Exists(legacyInstallDir));
        Assert.False(File.Exists(tempScript));
        Assert.False(Directory.Exists(tempDir));
        Assert.False(File.Exists(Path.Combine(targetSettingsDir, "mt.exe.bak")));

        // Audit log written.
        Assert.True(File.Exists(Path.Combine(targetSettingsDir, "migration.log")));
    }
}
