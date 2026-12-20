using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

/// <summary>
/// Reads Antigravity account quota limits via the <c>agy 1.6.0+</c> subcommand
/// (<c>agy usage --output-format json</c>, zero model turns) because <c>agy acp</c>
/// does not currently expose a quota RPC.
/// Also checks the installed <c>agy --version</c> once per executable and logs a
/// startup warning when running an older Antigravity CLI (&lt; 1.6.0).
/// </summary>
internal static partial class AntigravityUsageReader
{
    internal static readonly Version MinimumRecommendedVersion = new(1, 6, 0);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(12);
    private static readonly string[] UsageCommandArgs = ["usage", "--output-format", "json"];
    private static readonly string[] VersionCommandArgs = ["--version"];
    private static readonly ConcurrentDictionary<string, string?> CachedVersionWarnings = new(StringComparer.OrdinalIgnoreCase);

    [GeneratedRegex(@"(?<!\d)(\d+)\.(\d+)\.(\d+)", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex SemverRegex();

    public static bool TryParseVersion(string? raw, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var match = SemverRegex().Match(raw);
        if (!match.Success) return false;
        if (int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) &&
            int.TryParse(match.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var minor) &&
            int.TryParse(match.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var patch))
        {
            version = new Version(major, minor, patch);
            return true;
        }
        return false;
    }

    public static string? BuildOutdatedVersionWarning(string? rawVersionOutput)
    {
        if (!TryParseVersion(rawVersionOutput, out var parsed) || parsed >= MinimumRecommendedVersion)
        {
            return null;
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Google Antigravity CLI v{parsed} detected; tlbx expects agy >= v{MinimumRecommendedVersion} for 'agy usage', '--add-dir', and custom '--agent' support. Run 'agy update' or update Antigravity in System Health.");
    }

    public static async Task<string?> CheckVersionWarningOnceAsync(
        MidTermSettings settings,
        string? workingDirectory,
        CancellationToken ct)
    {
        var userProfileDirectory = ResolveUserProfileDirectory(settings);
        var executable = AiCliCommandLocator.FindExecutableInPath("agy", userProfileDirectory) ?? "agy";
        if (CachedVersionWarnings.TryGetValue(executable, out var cached))
        {
            return cached;
        }

        var effectiveWorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : (!string.IsNullOrWhiteSpace(userProfileDirectory) && Directory.Exists(userProfileDirectory)
                ? userProfileDirectory
                : Environment.CurrentDirectory);

        SessionAppServerControlHostRuntimeService.BuildLaunchEnvironment(
            settings,
            executable,
            effectiveWorkingDirectory,
            null,
            out var environment,
            out var pathPrepend);

        var (exitCode, stdout) = await RunCliCommandAsync(
            executable,
            VersionCommandArgs,
            effectiveWorkingDirectory,
            environment,
            pathPrepend,
            settings,
            headless: true,
            ct).ConfigureAwait(false);

        if (exitCode == StatusDllInitFailed && OperatingSystem.IsWindows())
        {
            (exitCode, stdout) = await RunCliCommandAsync(
                executable,
                VersionCommandArgs,
                effectiveWorkingDirectory,
                environment,
                pathPrepend,
                settings,
                headless: false,
                ct).ConfigureAwait(false);
        }

        var warning = exitCode == 0 ? BuildOutdatedVersionWarning(stdout) : null;
        CachedVersionWarnings[executable] = warning;
        if (warning is not null)
        {
            Log.Warn(() => $"[Antigravity] {warning}");
        }
        return warning;
    }

    public static bool IsAntigravitySession(string? profile, string? provider, string? agentName) =>
        MatchesAntigravity(profile) || MatchesAntigravity(provider) || MatchesAntigravity(agentName);

    private static bool MatchesAntigravity(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (value.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "agy", StringComparison.OrdinalIgnoreCase));

    private const int StatusDllInitFailed = unchecked((int)0xC0000142);

    public static async Task<bool> TryReadIntoAsync(
        AppServerControlUsageSummary target,
        MidTermSettings settings,
        string? workingDirectory,
        CancellationToken ct)
    {
        var userProfileDirectory = ResolveUserProfileDirectory(settings);
        var executable = AiCliCommandLocator.FindExecutableInPath("agy", userProfileDirectory) ?? "agy";
        var effectiveWorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : (!string.IsNullOrWhiteSpace(userProfileDirectory) && Directory.Exists(userProfileDirectory)
                ? userProfileDirectory
                : Environment.CurrentDirectory);

        SessionAppServerControlHostRuntimeService.BuildLaunchEnvironment(
            settings,
            executable,
            effectiveWorkingDirectory,
            null,
            out var environment,
            out var pathPrepend);

        var (exitCode, stdout) = await RunCliCommandAsync(
            executable,
            UsageCommandArgs,
            effectiveWorkingDirectory,
            environment,
            pathPrepend,
            settings,
            headless: true,
            ct).ConfigureAwait(false);

        if (exitCode == StatusDllInitFailed && OperatingSystem.IsWindows())
        {
            (exitCode, stdout) = await RunCliCommandAsync(
                executable,
                UsageCommandArgs,
                effectiveWorkingDirectory,
                environment,
                pathPrepend,
                settings,
                headless: false,
                ct).ConfigureAwait(false);
        }

        if (exitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return false;
        return TryParseQuotaJson(stdout, target);
    }

    private static async Task<(int ExitCode, string? Stdout)> RunCliCommandAsync(
        string executable,
        string[] args,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environment,
        IReadOnlyList<string> pathPrepend,
        MidTermSettings settings,
        bool headless,
        CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CommandTimeout);

        var started = headless
            ? TtyHostSpawner.TryStartHeadlessRedirectedProcess(
                executable,
                args,
                workingDirectory,
                environment,
                pathPrepend,
                settings.RunAsUser,
                settings.RunAsUserSid,
                out var launchedHandle,
                out _)
            : TtyHostSpawner.TryStartRedirectedProcess(
                executable,
                args,
                workingDirectory,
                environment,
                pathPrepend,
                settings.RunAsUser,
                settings.RunAsUserSid,
                out launchedHandle,
                out _);
        if (!started || launchedHandle is null)
        {
            launchedHandle?.Dispose();
            return (-1, null);
        }

        using var handle = launchedHandle;
        Task<string>? stderrTask = null;
        try
        {
            handle.Input.Close();
            stderrTask = handle.Error.ReadToEndAsync(timeoutCts.Token);
            var stdoutTask = handle.Output.ReadToEndAsync(timeoutCts.Token);
            await handle.Process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            await stderrTask.ConfigureAwait(false);
            return (handle.Process.ExitCode, stdout);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return (-1, null);
        }
        finally
        {
            TryKill(handle.Process);
            await timeoutCts.CancelAsync().ConfigureAwait(false);
            if (stderrTask is not null)
            {
                try { await stderrTask.ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { }
            }
        }
    }

    private static void TryKill(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
            /* Best-effort process cleanup. */
        }
    }

    private static string? ResolveUserProfileDirectory(MidTermSettings settings)
    {
        return ProviderResumeCatalogService.ResolveProviderProfileDirectory(settings, "antigravity");
    }

    internal static bool TryParseQuotaJson(string stdout, AppServerControlUsageSummary target)
    {
        var jsonStart = stdout.IndexOf('{', StringComparison.Ordinal);
        if (jsonStart < 0) return false;

        using var doc = JsonDocument.Parse(stdout.AsMemory(jsonStart));
        var root = doc.RootElement;
        if (!root.TryGetProperty("command", out var command)
            || command.ValueKind != JsonValueKind.Object
            || !command.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("groups", out var groups)
            || groups.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var parsedLimits = new List<AppServerControlUsageLimit>();
        for (var groupIndex = 0; groupIndex < groups.GetArrayLength(); groupIndex++)
        {
            var group = groups[groupIndex];
            if (group.ValueKind != JsonValueKind.Object) continue;
            var groupName = GetString(group, "name") ?? "Models";
            if (!group.TryGetProperty("buckets", out var buckets) || buckets.ValueKind != JsonValueKind.Array)
                continue;

            for (var bucketIndex = 0; bucketIndex < buckets.GetArrayLength(); bucketIndex++)
            {
                var bucket = buckets[bucketIndex];
                if (bucket.ValueKind != JsonValueKind.Object) continue;
                if (!bucket.TryGetProperty("remaining_fraction", out var fracEl)
                    || fracEl.ValueKind != JsonValueKind.Number
                    || !fracEl.TryGetDouble(out var remainingFraction))
                {
                    continue;
                }

                var window = GetString(bucket, "window");
                var bucketName = GetString(bucket, "name");
                var id = GetString(bucket, "id") ?? $"{groupName}:{window ?? bucketName ?? "limit"}";
                var windowLabel = window?.ToLowerInvariant() switch
                {
                    "5h" => "5h",
                    "weekly" => "Weekly",
                    _ => !string.IsNullOrWhiteSpace(bucketName) ? bucketName : (window ?? "Limit"),
                };
                int? windowMinutes = window?.ToLowerInvariant() switch
                {
                    "5h" => 300,
                    "weekly" => 10_080,
                    _ => null,
                };

                DateTimeOffset? resetsAt = null;
                var resetStr = GetString(bucket, "reset_time");
                if (!string.IsNullOrWhiteSpace(resetStr)
                    && DateTimeOffset.TryParse(resetStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedReset)
                    && parsedReset.Year > 1971)
                {
                    resetsAt = parsedReset;
                }

                var usedPercent = Math.Round((1.0 - Math.Clamp(remainingFraction, 0.0, 1.0)) * 100.0, 2);
                parsedLimits.Add(new AppServerControlUsageLimit
                {
                    Id = id,
                    Label = $"{groupName} · {windowLabel}",
                    UsedPercent = usedPercent,
                    WindowMinutes = windowMinutes,
                    ResetsAt = resetsAt,
                });
            }
        }

        if (parsedLimits.Count == 0) return false;
        target.Limits = parsedLimits;
        target.LimitsStatus = "reported";
        target.LimitsCheckedAt = DateTimeOffset.UtcNow;
        return true;
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
