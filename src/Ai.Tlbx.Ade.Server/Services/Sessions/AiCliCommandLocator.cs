using System.Globalization;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Server.Models.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

internal static partial class AiCliCommandLocator
{
    [GeneratedRegex(@"(?ix)(?<path>[A-Z]:[^\r\n""']*?node_modules[\\/]@openai[\\/]codex[\\/]bin[\\/]codex\.js)", RegexOptions.None, 1000)]
    private static partial Regex CodexScriptPathRegex();

    [GeneratedRegex(@"[A-Za-z]:\\[^\r\n""']+", RegexOptions.None, 1000)]
    private static partial Regex AbsoluteWindowsPathTokenRegex();

    public static string? ResolveExecutablePath(string profile, SessionInfoDto session, string? userProfileDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        return profile switch
        {
            AiCliProfileService.CodexProfile => ResolveCodexExecutablePath(session, userProfileDirectory),
            AiCliProfileService.ClaudeProfile => ResolveExecutablePathFromForegroundCommand(session.ForegroundCommandLine, "claude")
                                               ?? FindExecutableInPath("claude", userProfileDirectory),
            AiCliProfileService.GrokProfile => ResolveExecutablePathFromForegroundCommand(session.ForegroundCommandLine, "grok")
                                             ?? FindExecutableInPath("grok", userProfileDirectory),
            AiCliProfileService.OpenCodeProfile => ResolveExecutablePathFromForegroundCommand(session.ForegroundCommandLine, "opencode")
                                                  ?? FindExecutableInPath("opencode", userProfileDirectory),
            _ => null
        };
    }

    internal static string? ResolveExecutablePathFromForegroundCommand(string? commandLine, string commandName)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        foreach (var candidate in ExtractAbsolutePathTokens(commandLine))
        {
            if (!File.Exists(candidate))
            {
                continue;
            }

            var fileName = Path.GetFileNameWithoutExtension(candidate);
            if (string.Equals(fileName, commandName, StringComparison.OrdinalIgnoreCase))
            {
                var extension = Path.GetExtension(candidate);
                if (OperatingSystem.IsWindows() &&
                    !string.IsNullOrWhiteSpace(extension) &&
                    extension is not ".exe" and not ".cmd" and not ".bat" and not ".ps1")
                {
                    continue;
                }

                return candidate;
            }
        }

        return null;
    }

    internal static string? ResolveCodexWrapperFromScriptPath(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return null;
        }

        var match = CodexScriptPathRegex().Match(commandLine);
        if (!match.Success)
        {
            return null;
        }

        var scriptPath = NormalizePath(match.Groups["path"].Value);
        if (!File.Exists(scriptPath))
        {
            return null;
        }

        var npmBinDirectory = TryResolveNpmBinDirectory(scriptPath);
        if (npmBinDirectory is null)
        {
            return null;
        }

        foreach (var candidate in GetPreferredCommandNames("codex"))
        {
            var fullPath = Path.Combine(npmBinDirectory, candidate);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }

        return null;
    }

    internal static string? FindExecutableInPath(string commandName, string? userProfileDirectory = null)
    {
        if (Path.IsPathRooted(commandName) && File.Exists(commandName))
        {
            return commandName;
        }

        foreach (var directory in EnumerateSearchDirectories(userProfileDirectory))
        {
            foreach (var candidateName in GetPreferredCommandNames(commandName))
            {
                var fullPath = Path.Combine(directory, candidateName);
                if (File.Exists(fullPath))
                {
                    return fullPath;
                }
            }
        }

        return null;
    }

    internal static IReadOnlyList<string> GetUserCommandDirectories(string? userProfileDirectory)
    {
        var profileDirectory = ResolveEffectiveUserProfileDirectory(userProfileDirectory);
        if (string.IsNullOrWhiteSpace(profileDirectory))
        {
            return [];
        }

        var directories = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddDirectory(List<string> target, HashSet<string> seenDirectories, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var normalized = value.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(normalized) || !seenDirectories.Add(normalized))
            {
                return;
            }

            target.Add(normalized);
        }

        AddDirectory(directories, seen, Path.Combine(profileDirectory, ".local", "bin"));
        AddDirectory(directories, seen, Path.Combine(profileDirectory, ".grok", "bin"));

        if (!OperatingSystem.IsWindows())
        {
            AddDirectory(directories, seen, ResolveNpmBin(profileDirectory));
            AddDirectory(directories, seen, Path.Combine(profileDirectory, "bin"));
            foreach (var dir in GetUnixNodeManagerBinDirectories(profileDirectory))
            {
                AddDirectory(directories, seen, dir);
            }
            return directories;
        }

        if (OperatingSystem.IsWindows())
        {
            var appDataDirectory = Path.Combine(profileDirectory, "AppData", "Roaming");
            var localAppDataDirectory = Path.Combine(profileDirectory, "AppData", "Local");
            foreach (var directory in GetWellKnownWindowsCommandDirectories(appDataDirectory, localAppDataDirectory, profileDirectory))
            {
                AddDirectory(directories, seen, directory);
            }
        }

        return directories;
    }

    // A user service does not inherit the login shell's npm PATH. Never source shell files.
    private static string? ResolveNpmBin(string home)
    {
        var prefix = Environment.GetEnvironmentVariable("npm_config_prefix")
            ?? Environment.GetEnvironmentVariable("NPM_CONFIG_PREFIX");
        if (string.IsNullOrWhiteSpace(prefix))
        {
            var config = Environment.GetEnvironmentVariable("npm_config_userconfig")
                ?? Environment.GetEnvironmentVariable("NPM_CONFIG_USERCONFIG")
                ?? Path.Combine(home, ".npmrc");
            try
            {
                if (!Path.IsPathFullyQualified(config) || !File.Exists(config)) return null;
                if (new FileInfo(config).Length is 0 or > 1048576) return null;
                foreach (var line in File.ReadLines(config))
                {
                    var separator = line.IndexOf('=', StringComparison.Ordinal);
                    if (separator > 0 && line.AsSpan(0, separator).Trim().Equals("prefix", StringComparison.OrdinalIgnoreCase))
                    {
                        prefix = line[(separator + 1)..].Trim().Trim('"');
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }

        if (string.IsNullOrWhiteSpace(prefix)) return null;
        prefix = prefix.Replace("${HOME}", home, StringComparison.Ordinal);
        if (prefix.StartsWith("~/", StringComparison.Ordinal)) prefix = Path.Combine(home, prefix[2..]);
        return Path.IsPathFullyQualified(prefix) && !prefix.Contains(Path.PathSeparator, StringComparison.Ordinal)
            ? Path.Combine(prefix, "bin")
            : null;
    }

    internal static IReadOnlyList<string> GetUnixNodeManagerBinDirectories(string home)
    {
        if (string.IsNullOrWhiteSpace(home)) return [];

        var results = new List<string>();
        var candidates = new[]
        {
            Path.Combine(home, ".volta", "bin"),
            Path.Combine(home, ".asdf", "shims"),
            Path.Combine(home, ".local", "share", "mise", "shims"),
            Path.Combine(home, ".fnm", "current", "bin"),
            Path.Combine(home, "Library", "Application Support", "fnm", "current", "bin"),
            Path.Combine(home, ".bun", "bin"),
        };

        foreach (var candidate in candidates)
        {
            if (Directory.Exists(candidate))
            {
                results.Add(candidate);
            }
        }

        var nvmBin = ResolveLatestNvmNodeBin(home);
        if (!string.IsNullOrWhiteSpace(nvmBin))
        {
            results.Add(nvmBin);
        }

        return results;
    }

    internal static string? ResolveLatestNvmNodeBin(string home)
    {
        var versionsDir = Path.Combine(home, ".nvm", "versions", "node");
        try
        {
            if (!Directory.Exists(versionsDir)) return null;

            string? bestBin = null;
            (int Major, int Minor, int Patch) bestVersion = (-1, -1, -1);
            foreach (var dir in Directory.EnumerateDirectories(versionsDir))
            {
                var binDir = Path.Combine(dir, "bin");
                if (!Directory.Exists(binDir)) continue;

                var name = Path.GetFileName(dir).TrimStart('v', 'V');
                var parts = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
                var parsed = parts.Length >= 3 &&
                             int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var maj) &&
                             int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var min) &&
                             int.TryParse(parts[2].Split('-', '+')[0], NumberStyles.None, CultureInfo.InvariantCulture, out var pat)
                    ? (maj, min, pat)
                    : (0, 0, 0);

                if (bestBin is null || parsed.CompareTo(bestVersion) > 0)
                {
                    bestVersion = parsed;
                    bestBin = binDir;
                }
            }

            return bestBin;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static string[] FindOtherUnixInstallations(string command, string active, string? profile)
    {
        if (OperatingSystem.IsWindows()) return [];

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var others = new List<string>();
        foreach (var path in EnumerateSearchDirectories(profile).Select(dir => Path.Combine(dir, command)).Prepend(active))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var target = File.ResolveLinkTarget(path, returnFinalTarget: true)?.FullName ?? Path.GetFullPath(path);
                var directory = Path.GetDirectoryName(target);
                if (directory is not null && Directory.ResolveLinkTarget(directory, returnFinalTarget: true) is { } resolved)
                {
                    target = Path.Combine(resolved.FullName, Path.GetFileName(target));
                }

                if (seen.Add(target) && path != active) others.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An inaccessible alternative must not break the active version probe.
            }
        }

        return others.ToArray();
    }

    internal static IReadOnlyList<string> GetWellKnownUnixCommandDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            return [];
        }

        return
        [
            "/opt/homebrew/bin",
            "/opt/homebrew/sbin",
            "/usr/local/bin",
            "/usr/local/sbin",
            "/opt/local/bin",
            "/opt/local/sbin",
            "/usr/bin",
            "/bin",
            "/usr/sbin",
            "/sbin"
        ];
    }

    internal static string BuildFallbackPath(string? userProfileDirectory = null)
    {
        return string.Join(Path.PathSeparator, EnumerateFallbackDirectories(userProfileDirectory));
    }

    internal static IReadOnlyList<string> GetWellKnownWindowsCommandDirectories(
        string? appData = null,
        string? localAppData = null,
        string? userProfile = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var directories = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static void AddDirectory(List<string> target, HashSet<string> seenDirectories, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var normalized = value.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(normalized) || !seenDirectories.Add(normalized))
            {
                return;
            }

            target.Add(normalized);
        }

        AddDirectory(directories, seen, TryCombine(appData, "npm"));
        AddDirectory(directories, seen, TryCombine(localAppData, "Programs", "nodejs"));
        AddDirectory(directories, seen, TryCombine(localAppData, "agy", "bin"));
        AddDirectory(directories, seen, TryCombine(userProfile, ".grok", "bin"));

        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            AddDirectory(directories, seen, Path.Combine(userProfile, "AppData", "Roaming", "npm"));
            AddDirectory(directories, seen, Path.Combine(userProfile, "AppData", "Local", "Programs", "nodejs"));
            AddDirectory(directories, seen, Path.Combine(userProfile, ".grok", "bin"));
        }

        return directories;
    }

    private static string? ResolveCodexExecutablePath(SessionInfoDto session, string? userProfileDirectory)
    {
        return ResolveCodexWrapperFromScriptPath(session.ForegroundCommandLine)
               ?? ResolveExecutablePathFromForegroundCommand(session.ForegroundCommandLine, "codex")
               ?? FindExecutableInPath("codex", userProfileDirectory);
    }

    private static IEnumerable<string> ExtractAbsolutePathTokens(string commandLine)
    {
        foreach (Match match in AbsoluteWindowsPathTokenRegex().Matches(commandLine))
        {
            if (match.Success)
            {
                yield return NormalizePath(match.Value);
            }
        }
    }

    private static string NormalizePath(string path)
    {
        return path.Trim().Trim('"').Replace('/', Path.DirectorySeparatorChar);
    }

    private static IEnumerable<string> EnumerateSearchDirectories(string? userProfileDirectory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in GetUserCommandDirectories(userProfileDirectory))
        {
            if (seen.Add(directory))
            {
                yield return directory;
            }
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathVar))
        {
            foreach (var rawDirectory in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var directory = rawDirectory.Trim().Trim('"');
                if (!string.IsNullOrWhiteSpace(directory) && seen.Add(directory))
                {
                    yield return directory;
                }
            }
        }

        foreach (var directory in GetWellKnownWindowsCommandDirectories(
                     Environment.GetEnvironmentVariable("APPDATA"),
                     Environment.GetEnvironmentVariable("LOCALAPPDATA"),
                     Environment.GetEnvironmentVariable("USERPROFILE")))
        {
            if (seen.Add(directory))
            {
                yield return directory;
            }
        }

        foreach (var directory in GetWellKnownUnixCommandDirectories())
        {
            if (seen.Add(directory))
            {
                yield return directory;
            }
        }
    }

    private static IEnumerable<string> EnumerateFallbackDirectories(string? userProfileDirectory)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in GetUserCommandDirectories(userProfileDirectory))
        {
            if (seen.Add(directory))
            {
                yield return directory;
            }
        }

        foreach (var directory in GetWellKnownWindowsCommandDirectories(
                     Environment.GetEnvironmentVariable("APPDATA"),
                     Environment.GetEnvironmentVariable("LOCALAPPDATA"),
                     Environment.GetEnvironmentVariable("USERPROFILE")))
        {
            if (seen.Add(directory))
            {
                yield return directory;
            }
        }

        foreach (var directory in GetWellKnownUnixCommandDirectories())
        {
            if (seen.Add(directory))
            {
                yield return directory;
            }
        }
    }

    private static string? ResolveEffectiveUserProfileDirectory(string? userProfileDirectory)
    {
        if (!string.IsNullOrWhiteSpace(userProfileDirectory))
        {
            return userProfileDirectory;
        }

        if (OperatingSystem.IsWindows())
        {
            return null;
        }

        var home = Environment.GetEnvironmentVariable("HOME");
        if (!string.IsNullOrWhiteSpace(home))
        {
            return home;
        }

        var currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(currentProfile) ? null : currentProfile;
    }

    private static string? TryCombine(string? root, params string[] parts)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return null;
        }

        return Path.Combine([root, .. parts]);
    }

    private static string? TryResolveNpmBinDirectory(string scriptPath)
    {
        var current = new DirectoryInfo(Path.GetDirectoryName(scriptPath)!);
        for (var i = 0; i < 4 && current.Parent is not null; i++)
        {
            current = current.Parent;
        }

        return Directory.Exists(current.FullName) ? current.FullName : null;
    }

    private static string[] GetPreferredCommandNames(string commandName)
    {
        if (!string.IsNullOrWhiteSpace(Path.GetExtension(commandName)))
        {
            return [commandName];
        }

        if (!OperatingSystem.IsWindows())
        {
            return [commandName];
        }

        var pathext = Environment.GetEnvironmentVariable("PATHEXT");
        var extensions = new List<string> { ".exe", ".cmd", ".bat", ".ps1" };
        if (!string.IsNullOrWhiteSpace(pathext))
        {
            extensions.AddRange(pathext.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        return extensions
            .Select(ext => commandName + ext.ToLowerInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
