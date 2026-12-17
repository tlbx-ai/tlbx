using System.Globalization;
using System.Text;

namespace Ai.Tlbx.Ade.Common.Identity;

/// <summary>
/// Single source of truth for tlbx binary names, versioned directory layout,
/// and supervisor update/rollback pointer files.
/// </summary>
public static class TlbxRuntimeLayout
{
    public const string SupervisorBaseName = "tlbx";
    public const string ServerBaseName = "tlbx-server";
    public const string PtyHostBaseName = "tlbx-pty";
    public const string AgentHostBaseName = "tlbx-agent";
    public const string TmuxShimBaseName = "tlbx-tmux";

    public const string LegacyServerBaseName = "mt";
    public const string LegacyPtyHostBaseName = "mthost";
    public const string LegacyAgentHostBaseName = "mtagenthost";
    public const string LegacyTmuxShimBaseName = "mttmux";

    public const string VersionsDirectoryName = "versions";
    public const string CurrentVersionFileName = "current.txt";
    public const string PreviousVersionFileName = "previous.txt";
    public const string PendingVersionFileName = "pending.txt";

    /// <summary>
    /// Exit code emitted by tlbx-server when an update has been staged into versions/&lt;ver&gt;/
    /// and pending.txt has been written. The tlbx supervisor immediately launches the new version
    /// without stopping the OS service.
    /// </summary>
    public const int RestartForUpdateExitCode = 42;

    /// <summary>
    /// Exit code emitted by tlbx-server when requesting an ordinary in-place restart
    /// (e.g. after settings/certificate change) under the supervisor.
    /// </summary>
    public const int RestartRequestedExitCode = 43;

    public const string SupervisorPidEnvVar = "TLBX_SUPERVISOR_PID";
    public const string InstallRootEnvVar = "TLBX_INSTALL_ROOT";
    public const string ManagedVersionEnvVar = "TLBX_MANAGED_VERSION";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string ExecutableName(string baseName) =>
        OperatingSystem.IsWindows() ? baseName + ".exe" : baseName;

    public static string SupervisorBinaryName => ExecutableName(SupervisorBaseName);
    public static string ServerBinaryName => ExecutableName(ServerBaseName);
    public static string PtyHostBinaryName => ExecutableName(PtyHostBaseName);
    public static string AgentHostBinaryName => ExecutableName(AgentHostBaseName);
    public static string TmuxShimBinaryName => ExecutableName(TmuxShimBaseName);

    public static string LegacyServerBinaryName => ExecutableName(LegacyServerBaseName);
    public static string LegacyPtyHostBinaryName => ExecutableName(LegacyPtyHostBaseName);
    public static string LegacyAgentHostBinaryName => ExecutableName(LegacyAgentHostBaseName);
    public static string LegacyTmuxShimBinaryName => ExecutableName(LegacyTmuxShimBaseName);

    public static string GetVersionsDirectory(string installRoot) =>
        Path.Combine(installRoot, VersionsDirectoryName);

    public static string GetVersionDirectory(string installRoot, string version) =>
        Path.Combine(installRoot, VersionsDirectoryName, version);

    public static string GetCurrentPointerPath(string installRoot) =>
        Path.Combine(installRoot, CurrentVersionFileName);

    public static string GetPreviousPointerPath(string installRoot) =>
        Path.Combine(installRoot, PreviousVersionFileName);

    public static string GetPendingPointerPath(string installRoot) =>
        Path.Combine(installRoot, PendingVersionFileName);

    /// <summary>
    /// Resolves a binary inside a directory, preferring the new tlbx-* name
    /// and falling back to the legacy mt* name if present.
    /// </summary>
    public static string? ResolveBinaryInDirectory(string directory, string currentBaseName, string legacyBaseName)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }

        var primary = Path.Combine(directory, ExecutableName(currentBaseName));
        if (File.Exists(primary))
        {
            return primary;
        }

        var legacy = Path.Combine(directory, ExecutableName(legacyBaseName));
        return File.Exists(legacy) ? legacy : null;
    }

    public static string? ResolveServerBinaryInVersion(string installRoot, string version)
    {
        if (!IsValidVersionToken(version))
        {
            return null;
        }

        return ResolveBinaryInDirectory(
            GetVersionDirectory(installRoot, version),
            ServerBaseName,
            LegacyServerBaseName);
    }

    /// <summary>
    /// Detects whether <paramref name="currentBinaryPath"/> is running inside a
    /// supervisor-managed layout (&lt;installRoot&gt;/versions/&lt;version&gt;/tlbx-server).
    /// </summary>
    public static bool TryResolveManagedRoot(
        string? currentBinaryPath,
        out string installRoot,
        out string activeVersion)
    {
        installRoot = string.Empty;
        activeVersion = string.Empty;

        var envRoot = Environment.GetEnvironmentVariable(InstallRootEnvVar);
        var envVer = Environment.GetEnvironmentVariable(ManagedVersionEnvVar);
        if (!string.IsNullOrWhiteSpace(envRoot) && IsValidVersionToken(envVer))
        {
            installRoot = Path.GetFullPath(envRoot);
            activeVersion = envVer!;
            return true;
        }

        if (string.IsNullOrWhiteSpace(currentBinaryPath))
        {
            return false;
        }

        try
        {
            var versionDir = Path.GetDirectoryName(Path.GetFullPath(currentBinaryPath));
            if (string.IsNullOrWhiteSpace(versionDir))
            {
                return false;
            }

            var candidateVersion = Path.GetFileName(versionDir);
            var versionsDir = Path.GetDirectoryName(versionDir);
            if (string.IsNullOrWhiteSpace(versionsDir) ||
                !string.Equals(Path.GetFileName(versionsDir), VersionsDirectoryName, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var rootDir = Path.GetDirectoryName(versionsDir);
            if (string.IsNullOrWhiteSpace(rootDir) || !IsValidVersionToken(candidateVersion))
            {
                return false;
            }

            installRoot = rootDir;
            activeVersion = candidateVersion;
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValidVersionToken(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return false;
        }

        var trimmed = version.Trim();
        if (trimmed.Length is 0 or > 128 || trimmed is "." or "..")
        {
            return false;
        }

        foreach (var ch in trimmed)
        {
            if (ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\0' || char.IsControl(ch))
            {
                return false;
            }
        }

        return true;
    }

    public static string? ReadVersionPointer(string filePath)
    {
        try
        {
            if (!File.Exists(filePath))
            {
                return null;
            }

            var raw = File.ReadAllText(filePath, Utf8NoBom).Trim();
            return IsValidVersionToken(raw) ? raw : null;
        }
        catch
        {
            return null;
        }
    }

    public static void AtomicWriteVersionPointer(string filePath, string version)
    {
        if (!IsValidVersionToken(version))
        {
            throw new ArgumentException($"Invalid version token: '{version}'", nameof(version));
        }

        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tempPath = $"{filePath}.tmp.{Guid.NewGuid():N}";
        File.WriteAllText(tempPath, version.Trim() + "\n", Utf8NoBom);
        File.Move(tempPath, filePath, overwrite: true);
    }

    public static void TryDeleteFile(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch
        {
        }
    }

    /// <summary>
    /// Deletes old version directories under <c>versions/</c>, keeping only
    /// <paramref name="activeVersion"/>, an optional <paramref name="preserveVersion"/>
    /// (e.g. during the short post-update rollback window), and any currently staged
    /// <c>pending.txt</c> version. When a detached host still locks one file inside an
    /// old directory on Windows, unlocked files (such as <c>tlbx-server.exe</c>) are
    /// still removed immediately.
    /// </summary>
    public static int PruneOldVersions(
        string installRoot,
        string? activeVersion,
        string? preserveVersion,
        Action<string>? log = null)
    {
        var versionsDir = GetVersionsDirectory(installRoot);
        if (!Directory.Exists(versionsDir))
        {
            if (preserveVersion is null)
            {
                TryDeleteFile(GetPreviousPointerPath(installRoot));
            }
            return 0;
        }

        var pendingVersion = ReadVersionPointer(GetPendingPointerPath(installRoot));
        var nowUtc = DateTime.UtcNow;
        var prunedCount = 0;

        foreach (var dir in Directory.GetDirectories(versionsDir))
        {
            var name = Path.GetFileName(dir);
            if (string.Equals(name, activeVersion, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrWhiteSpace(preserveVersion) &&
                 string.Equals(name, preserveVersion, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(pendingVersion) &&
                 string.Equals(name, pendingVersion, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Do not race with an active staging directory created moments ago.
            if (name.StartsWith(".staging-", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    if (nowUtc - Directory.GetLastWriteTimeUtc(dir) < TimeSpan.FromMinutes(10))
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }
            }

            try
            {
                Directory.Delete(dir, recursive: true);
                prunedCount++;
                log?.Invoke($"Pruned old version directory '{name}'.");
            }
            catch
            {
                // A detached tlbx-pty / tlbx-agent host may still lock its binary on Windows.
                // Remove all unlocked files (especially the large tlbx-server binary) immediately.
                var removedFiles = TryDeleteUnlockedContents(dir);
                if (!Directory.Exists(dir))
                {
                    prunedCount++;
                    log?.Invoke($"Pruned old version directory '{name}'.");
                }
                else if (removedFiles > 0)
                {
                    log?.Invoke(string.Create(CultureInfo.InvariantCulture, $"Partially pruned old version directory '{name}' ({removedFiles} unlocked files removed; locked files will be cleaned up later)."));
                }
            }
        }

        if (preserveVersion is null)
        {
            TryDeleteFile(GetPreviousPointerPath(installRoot));
        }

        return prunedCount;
    }

    private static int TryDeleteUnlockedContents(string rootDir)
    {
        var removedFiles = 0;
        try
        {
            foreach (var file in Directory.EnumerateFiles(rootDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    File.Delete(file);
                    removedFiles++;
                }
                catch
                {
                }
            }

            foreach (var subDir in Directory.EnumerateDirectories(rootDir, "*", SearchOption.AllDirectories)
                         .OrderByDescending(static d => d.Length))
            {
                try
                {
                    Directory.Delete(subDir, recursive: false);
                }
                catch
                {
                }
            }

            try
            {
                Directory.Delete(rootDir, recursive: false);
            }
            catch
            {
            }
        }
        catch
        {
        }

        return removedFiles;
    }
}
