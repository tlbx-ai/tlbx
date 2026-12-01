using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.MidTerm.Common.Protocol;
using Ai.Tlbx.MidTerm.Settings;

namespace Ai.Tlbx.MidTerm.Services.Sessions;

/// <summary>
/// Reads Grok Build session token/cost usage (via <c>grok usage &lt;sessionId&gt;</c>)
/// and optional plan quota limits (via <c>grok usage --json</c>) without invoking a
/// model turn, because <c>grok agent stdio</c> does not expose an ACP <c>usage.read</c> RPC.
/// Uses <see cref="TtyHostSpawner.TryStartRedirectedProcess"/> so Windows Service
/// (<c>NT AUTHORITY\SYSTEM</c>) deployments run <c>grok</c> under the configured
/// session user's token and profile directory.
/// </summary>
internal static class GrokUsageReader
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);
    private const decimal UsdTicksPerDollar = 10_000_000_000m;

    public static bool IsGrokSession(string? profile, string? provider, string? agentName) =>
        MatchesGrok(profile) || MatchesGrok(provider) || MatchesGrok(agentName);

    private static bool MatchesGrok(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Contains("grok", StringComparison.OrdinalIgnoreCase);

    public static async Task<bool> TryReadIntoAsync(
        AppServerControlUsageSummary target,
        MidTermSettings settings,
        string? workingDirectory,
        string? providerSessionId,
        string? currentModel,
        CancellationToken ct)
    {
        var userProfileDirectory = ResolveUserProfileDirectory(settings);
        var executable = ResolveGrokExecutable(userProfileDirectory);
        var effectiveWorkingDirectory = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? workingDirectory
            : (!string.IsNullOrWhiteSpace(userProfileDirectory) && Directory.Exists(userProfileDirectory)
                ? userProfileDirectory
                : Environment.CurrentDirectory);

        var updated = false;

        if (!string.IsNullOrWhiteSpace(providerSessionId))
        {
            var sessionJson = await RunGrokCommandAsync(
                executable,
                ["usage", providerSessionId.Trim()],
                effectiveWorkingDirectory,
                settings,
                ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(sessionJson) && TryParseSessionUsageJson(sessionJson, target, currentModel))
            {
                updated = true;
            }
        }

        if (target.ContextWindowTokens is null or <= 0)
        {
            var inferredWindow = InferContextWindowTokens(currentModel);
            if (inferredWindow > 0)
            {
                target.ContextWindowTokens = inferredWindow;
            }
        }

        // Plan quota limits via `grok usage --json` work when Grok's background leader service is running;
        // if unavailable, keep any session metrics we already populated cleanly.
        var planJson = await RunGrokCommandAsync(
            executable,
            ["usage", "--json"],
            effectiveWorkingDirectory,
            settings,
            ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(planJson) && TryParsePlanUsageJson(planJson, target))
        {
            updated = true;
        }

        if (updated)
        {
            target.LimitsCheckedAt = DateTimeOffset.UtcNow;
            target.LimitsStatus ??= target.Limits is { Count: > 0 } ? "ok" : "unavailable";
        }

        return updated;
    }

    internal static bool TryParseSessionUsageJson(string output, AppServerControlUsageSummary target, string? currentModel = null)
    {
        var jsonStart = output.IndexOf('{', StringComparison.Ordinal);
        if (jsonStart < 0) return false;

        using var document = JsonDocument.Parse(output[jsonStart..]);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        var session = root.TryGetProperty("session", out var sessionEl) && sessionEl.ValueKind == JsonValueKind.Object
            ? sessionEl
            : root;

        var parsedAny = false;
        if (TryReadLong(session, "inputTokens", out var inputTokens))
        {
            target.InputTokens = inputTokens;
            parsedAny = true;
        }
        if (TryReadLong(session, "outputTokens", out var outputTokens))
        {
            target.OutputTokens = outputTokens;
            parsedAny = true;
        }
        if (TryReadLong(session, "cachedReadTokens", out var cacheReadTokens))
        {
            target.CachedReadTokens = cacheReadTokens;
            parsedAny = true;
        }
        if (TryReadLong(session, "cacheCreationTokens", out var cacheCreationTokens))
        {
            target.CachedWriteTokens = cacheCreationTokens;
            parsedAny = true;
        }
        if (TryReadLong(session, "reasoningTokens", out var reasoningTokens))
        {
            target.ReasoningTokens = reasoningTokens;
            parsedAny = true;
        }
        if (TryReadLong(session, "costUsdTicks", out var costTicks) && costTicks >= 0)
        {
            target.CostAmount = Math.Round(costTicks / UsdTicksPerDollar, 6, MidpointRounding.AwayFromZero);
            target.CostCurrency = "USD";
            parsedAny = true;
        }

        var primaryModel = session.TryGetProperty("primaryModelId", out var modelEl) && modelEl.ValueKind == JsonValueKind.String
            ? modelEl.GetString()
            : currentModel;
        if (target.ContextWindowTokens is null or <= 0)
        {
            var window = InferContextWindowTokens(primaryModel ?? currentModel);
            if (window > 0) target.ContextWindowTokens = window;
        }
        if (target.ContextUsedTokens is null && TryReadLong(session, "totalTokens", out var totalTokens))
        {
            target.ContextUsedTokens = totalTokens;
            parsedAny = true;
        }

        return parsedAny;
    }

    internal static bool TryParsePlanUsageJson(string output, AppServerControlUsageSummary target)
    {
        var jsonStart = output.IndexOf('{', StringComparison.Ordinal);
        if (jsonStart < 0) return false;

        using var document = JsonDocument.Parse(output[jsonStart..]);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return false;

        var limits = new List<AppServerControlUsageLimit>();
        if (root.TryGetProperty("windows", out var windowsEl) && windowsEl.ValueKind == JsonValueKind.Array)
        {
            for (var i = 0; i < windowsEl.GetArrayLength(); i++)
            {
                if (TryParseLimitWindow(windowsEl[i], out var window)) limits.Add(window);
            }
        }
        else if (root.TryGetProperty("limits", out var limitsEl) && limitsEl.ValueKind == JsonValueKind.Array)
        {
            for (var i = 0; i < limitsEl.GetArrayLength(); i++)
            {
                if (TryParseLimitWindow(limitsEl[i], out var window)) limits.Add(window);
            }
        }

        if (limits.Count == 0) return false;

        target.Limits = limits;
        target.LimitsStatus = "ok";
        return true;
    }

    private static bool TryParseLimitWindow(JsonElement item, out AppServerControlUsageLimit window)
    {
        window = new AppServerControlUsageLimit();
        if (item.ValueKind != JsonValueKind.Object) return false;

        double? usedPercent = null;
        if (TryReadDouble(item, "usedPercent", out var usedPct))
        {
            usedPercent = Math.Clamp(usedPct, 0, 100);
        }
        else if (TryReadDouble(item, "remainingPercent", out var remPct))
        {
            usedPercent = Math.Clamp(100 - remPct, 0, 100);
        }
        else if (TryReadDouble(item, "used", out var used) && TryReadDouble(item, "limit", out var limit) && limit > 0)
        {
            usedPercent = Math.Clamp((used / limit) * 100d, 0, 100);
        }

        if (usedPercent is null) return false;

        var label = ReadString(item, "label") ?? ReadString(item, "name") ?? ReadString(item, "window") ?? "Grok Build";
        window = new AppServerControlUsageLimit
        {
            Id = ReadString(item, "id") ?? label.ToLowerInvariant().Replace(' ', '_'),
            Label = label,
            UsedPercent = Math.Round(usedPercent.Value, 1, MidpointRounding.AwayFromZero),
            ResetsAt = ReadResetAt(item),
        };
        return true;
    }

    private static long InferContextWindowTokens(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return 256_000;
        if (model.Contains("4.7", StringComparison.OrdinalIgnoreCase)) return 256_000;
        if (model.Contains("4.6", StringComparison.OrdinalIgnoreCase)
            || model.Contains("4.5", StringComparison.OrdinalIgnoreCase)) return 500_000;
        return 256_000;
    }

    private static string ResolveGrokExecutable(string? userProfileDirectory)
    {
        if (!string.IsNullOrWhiteSpace(userProfileDirectory))
        {
            var grokBin = Path.Combine(userProfileDirectory, ".grok", "bin", OperatingSystem.IsWindows() ? "grok.exe" : "grok");
            if (File.Exists(grokBin)) return grokBin;
        }
        return AiCliCommandLocator.FindExecutableInPath("grok", userProfileDirectory) ?? "grok";
    }

    private static async Task<string?> RunGrokCommandAsync(
        string executable,
        string[] args,
        string workingDirectory,
        MidTermSettings settings,
        CancellationToken ct)
    {
        SessionAppServerControlHostRuntimeService.BuildLaunchEnvironment(
            settings,
            executable,
            workingDirectory,
            null,
            out var environment,
            out var pathPrepend);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CommandTimeout);

        if (!TtyHostSpawner.TryStartHeadlessRedirectedProcess(
                executable,
                args,
                workingDirectory,
                environment,
                pathPrepend,
                settings.RunAsUser,
                settings.RunAsUserSid,
                out var launchedHandle,
                out _) || launchedHandle is null)
        {
            launchedHandle?.Dispose();
            return null;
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
            return handle.Process.ExitCode == 0 ? stdout : null;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        finally
        {
            try
            {
                if (!handle.Process.HasExited) handle.Process.Kill(entireProcessTree: true);
            }
            catch
            {
                /* Best-effort process cleanup. */
            }
            await timeoutCts.CancelAsync().ConfigureAwait(false);
            if (stderrTask is not null)
            {
                try { await stderrTask.ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException) { }
            }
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

    private static bool TryReadLong(JsonElement element, string name, out long value)
    {
        if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static bool TryReadDouble(JsonElement element, string name, out double value)
    {
        if (element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetDouble(out value) && double.IsFinite(value))
        {
            return true;
        }
        value = 0;
        return false;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static DateTimeOffset? ReadResetAt(JsonElement element)
    {
        var raw = ReadString(element, "resetAt") ?? ReadString(element, "resetsAt");
        return !string.IsNullOrWhiteSpace(raw)
            && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)
            ? parsed
            : null;
    }
}
