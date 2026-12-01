using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.MidTerm.Common.Protocol;
using Ai.Tlbx.MidTerm.Settings;

namespace Ai.Tlbx.MidTerm.Services.Sessions;

/// <summary>
/// Reads Antigravity account quota limits via the local non-interactive CLI
/// built-in command (<c>agy -p /usage --output-format json</c>, zero model turns)
/// because <c>agy acp</c> does not currently expose a quota RPC.
/// Uses <see cref="TtyHostSpawner.TryStartRedirectedProcess"/> so Windows Service
/// (<c>NT AUTHORITY\SYSTEM</c>) deployments run <c>agy</c> under the configured
/// session user's token and profile directory.
/// </summary>
internal static class AntigravityUsageReader
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(12);
    private static readonly string[] UsageCommandArgs = ["-p", "/usage", "--output-format", "json", "--print-timeout", "10s"];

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

        var (exitCode, stdout) = await RunUsageCommandAsync(
            executable,
            effectiveWorkingDirectory,
            environment,
            pathPrepend,
            settings,
            headless: true,
            ct).ConfigureAwait(false);

        if (exitCode == StatusDllInitFailed && OperatingSystem.IsWindows())
        {
            (exitCode, stdout) = await RunUsageCommandAsync(
                executable,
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

    private static async Task<(int ExitCode, string? Stdout)> RunUsageCommandAsync(
        string executable,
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
                UsageCommandArgs,
                workingDirectory,
                environment,
                pathPrepend,
                settings.RunAsUser,
                settings.RunAsUserSid,
                out var launchedHandle,
                out _)
            : TtyHostSpawner.TryStartRedirectedProcess(
                executable,
                UsageCommandArgs,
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
        if (OperatingSystem.IsWindows()
            && (!string.IsNullOrWhiteSpace(settings.RunAsUser) || !string.IsNullOrWhiteSpace(settings.RunAsUserSid)))
        {
            return AppServerControlHostEnvironmentResolver.ResolveWindowsProfileDirectory(settings.RunAsUser, settings.RunAsUserSid);
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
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
