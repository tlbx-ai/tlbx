using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.MidTerm.Common.Protocol;

namespace Ai.Tlbx.MidTerm.Services.Sessions;

/// <summary>
/// Reads Antigravity account quota limits via the local non-interactive CLI
/// built-in command (<c>agy -p /usage --output-format json</c>, zero model turns)
/// because <c>agy acp</c> does not currently expose a quota RPC.
/// </summary>
internal static class AntigravityUsageReader
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(12);

    public static bool IsAntigravitySession(string? profile, string? provider, string? agentName) =>
        MatchesAntigravity(profile) || MatchesAntigravity(provider) || MatchesAntigravity(agentName);

    private static bool MatchesAntigravity(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && (value.Contains("antigravity", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "agy", StringComparison.OrdinalIgnoreCase));

    public static async Task<bool> TryReadIntoAsync(
        AppServerControlUsageSummary target,
        string? workingDirectory,
        CancellationToken ct)
    {
        var executable = AiCliCommandLocator.FindExecutableInPath("agy") ?? "agy";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(CommandTimeout);

        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
        };
        startInfo.ArgumentList.Add("-p");
        startInfo.ArgumentList.Add("/usage");
        startInfo.ArgumentList.Add("--output-format");
        startInfo.ArgumentList.Add("json");
        startInfo.ArgumentList.Add("--print-timeout");
        startInfo.ArgumentList.Add("10s");

        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start()) return false;
            process.StandardInput.Close();

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout)) return false;
            return TryParseQuotaJson(stdout, target);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or InvalidOperationException or System.ComponentModel.Win32Exception or JsonException)
        {
            TryKill(process);
            return false;
        }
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

    private static void TryKill(Process process)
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
}
