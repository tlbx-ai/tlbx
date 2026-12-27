using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Services.Connect;

namespace Ai.Tlbx.Ade.Server.Services.Voice;

internal sealed record VoiceBookmarkMatch(
    string Id,
    string? Label,
    string WorkingDirectory,
    string? Profile,
    string? ShellType,
    string? CommandLine,
    string LaunchMode,
    bool IsStarred);

/// <summary>
/// Cross-device Link v3 peer proxy helpers, bookmark resolution, and ACP configure map builders
/// shared by DirectTlbxVoiceTools.
/// </summary>
internal static class DirectTlbxVoiceHelpers
{
    internal static string? NormalizePeer(string? rawPeer)
    {
        if (string.IsNullOrWhiteSpace(rawPeer)) return null;
        var trimmed = rawPeer.Trim();
        if (string.Equals(trimmed, "local", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "localhost", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "self", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return trimmed;
    }

    internal static async Task<(bool Ok, int Status, JsonNode? Json, string? Error, string? PeerName)> CallPeerAsync(
        ConnectV3Service? connectV3,
        string peer,
        string method,
        string path,
        JsonObject? body,
        CancellationToken ct)
    {
        if (connectV3 is null)
        {
            return (false, 503, null, "Link v3 peer service is not available on this host.", null);
        }

        try
        {
            var payload = body?.ToJsonString();
            var contentType = payload is not null ? "application/json" : null;
            var res = await connectV3.SendPeerHttpAsync(peer, method, path, contentType, payload, ct).ConfigureAwait(false);
            JsonNode? parsed = null;
            if (!string.IsNullOrWhiteSpace(res.Body))
            {
                try { parsed = JsonNode.Parse(res.Body); }
                catch { /* plain text response */ }
            }

            if (res.Status is >= 200 and < 300)
            {
                return (true, res.Status, parsed, null, res.PeerName);
            }

            var detail = parsed?["detail"]?.GetValue<string>()
                ?? parsed?["error"]?.GetValue<string>()
                ?? parsed?["title"]?.GetValue<string>()
                ?? (string.IsNullOrWhiteSpace(res.Body) ? string.Create(CultureInfo.InvariantCulture, $"HTTP {res.Status}") : res.Body.Trim());
            return (false, res.Status, parsed, string.Create(CultureInfo.InvariantCulture, $"Peer '{peer}' returned HTTP {res.Status}: {detail}"), res.PeerName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (false, 502, null, $"Peer '{peer}' request failed: {ex.Message}", null);
        }
    }

    internal static VoiceBookmarkMatch? ResolveBookmarkMatch(
        IEnumerable<VoiceBookmarkMatch> entries,
        string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return null;
        var q = query.Trim();
        var list = entries.ToList();
        if (list.Count == 0) return null;

        // Priority: exact ID -> exact label -> starred label contains -> any label contains -> exact cwd -> cwd contains
        return list.FirstOrDefault(e => string.Equals(e.Id, q, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Label) && string.Equals(e.Label.Trim(), q, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => e.IsStarred && !string.IsNullOrWhiteSpace(e.Label) && e.Label.Contains(q, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => !string.IsNullOrWhiteSpace(e.Label) && e.Label.Contains(q, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => string.Equals(e.WorkingDirectory.Trim(), q, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => e.IsStarred && e.WorkingDirectory.Contains(q, StringComparison.OrdinalIgnoreCase))
            ?? list.FirstOrDefault(e => e.WorkingDirectory.Contains(q, StringComparison.OrdinalIgnoreCase));
    }

    internal static List<VoiceBookmarkMatch> FromLocalHistory(IReadOnlyList<LaunchEntry> entries) =>
        entries
            .Where(e => !string.IsNullOrWhiteSpace(e.WorkingDirectory))
            .OrderByDescending(e => e.IsStarred)
            .ThenBy(e => e.IsStarred ? e.Order : int.MaxValue)
            .ThenByDescending(e => e.LastUsed)
            .Select(e => new VoiceBookmarkMatch(
                e.Id,
                e.Label,
                e.WorkingDirectory,
                e.Profile,
                e.ShellType,
                e.CommandLine,
                e.LaunchMode,
                e.IsStarred))
            .ToList();

    internal static List<VoiceBookmarkMatch> FromRemoteHistoryJson(JsonNode? node)
    {
        if (node is not JsonArray arr) return [];
        var list = new List<VoiceBookmarkMatch>(arr.Count);
        foreach (var item in arr)
        {
            if (item is not JsonObject obj) continue;
            var cwd = obj["workingDirectory"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(cwd)) continue;
            list.Add(new VoiceBookmarkMatch(
                obj["id"]?.GetValue<string>() ?? "",
                obj["label"]?.GetValue<string>(),
                cwd,
                obj["profile"]?.GetValue<string>(),
                obj["shellType"]?.GetValue<string>(),
                obj["commandLine"]?.GetValue<string>(),
                obj["launchMode"]?.GetValue<string>() ?? "terminal",
                obj["isStarred"]?.GetValue<bool>() == true));
        }
        return list
            .OrderByDescending(e => e.IsStarred)
            .ToList();
    }

    private static JsonElement ToJsonElement(string value)
    {
        using var doc = JsonDocument.Parse(JsonValue.Create(value).ToJsonString());
        return doc.RootElement.Clone();
    }

    private static JsonElement ToJsonElement(bool value)
    {
        using var doc = JsonDocument.Parse(value ? "true" : "false");
        return doc.RootElement.Clone();
    }

    internal static Dictionary<string, JsonElement> BuildConfigureSettingsMap(JsonObject args)
    {
        var map = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        void PutString(string targetKey, params string[] argKeys)
        {
            var val = DirectTlbxVoiceTools.GetString(args, argKeys)?.Trim();
            if (!string.IsNullOrWhiteSpace(val))
            {
                map[targetKey] = ToJsonElement(val);
            }
        }

        PutString("model", "model");
        PutString("effort", "effort", "reasoning_effort", "reasoningEffort");
        PutString("permissionMode", "permission_mode", "permissionMode");

        var planMode = DirectTlbxVoiceTools.GetString(args, "plan_mode", "planMode")?.Trim();
        if (!string.IsNullOrWhiteSpace(planMode))
        {
            var normalizedPlan = planMode.ToLowerInvariant() switch
            {
                "true" or "on" or "yes" or "plan" => "on",
                "false" or "off" or "no" or "default" => "off",
                _ => planMode
            };
            map["planMode"] = ToJsonElement(normalizedPlan);
        }

        var fastMode = DirectTlbxVoiceTools.GetString(args, "fast_mode", "fastMode")?.Trim();
        if (!string.IsNullOrWhiteSpace(fastMode))
        {
            var normalizedFast = fastMode.ToLowerInvariant() switch
            {
                "true" or "on" or "yes" or "fast" => "on",
                "false" or "off" or "no" or "default" => "off",
                _ => fastMode
            };
            map["fastMode"] = ToJsonElement(normalizedFast);
        }

        var cfgId = DirectTlbxVoiceTools.GetString(args, "config_option_id", "configOptionId")?.Trim();
        var cfgVal = DirectTlbxVoiceTools.GetString(args, "config_option_value", "configOptionValue")?.Trim();
        if (!string.IsNullOrWhiteSpace(cfgId) && cfgVal is not null)
        {
            map[cfgId] = bool.TryParse(cfgVal, out var boolVal) ? ToJsonElement(boolVal) : ToJsonElement(cfgVal);
        }

        return map;
    }

    internal static JsonObject BuildRemoteConfigurePayload(Dictionary<string, JsonElement> settings)
    {
        var settingsObj = new JsonObject();
        foreach (var (k, v) in settings)
        {
            settingsObj[k] = JsonNode.Parse(v.GetRawText());
        }
        return new JsonObject { ["settings"] = settingsObj };
    }

    internal static JsonObject FormatQuickSettings(AppServerControlQuickSettingsSummary qs)
    {
        var obj = new JsonObject
        {
            ["model"] = qs.Model,
            ["effort"] = qs.Effort,
            ["planMode"] = qs.PlanMode,
            ["permissionMode"] = qs.PermissionMode,
            ["fastMode"] = qs.FastMode
        };

        if (qs.ModelOptions is { Count: > 0 })
        {
            var models = new JsonArray();
            foreach (var opt in qs.ModelOptions.Take(25))
            {
                models.Add((JsonNode)JsonValue.Create(opt.Value)!);
            }
            obj["availableModels"] = models;
        }

        if (qs.EffortOptions is { Count: > 0 })
        {
            var efforts = new JsonArray();
            foreach (var opt in qs.EffortOptions.Take(10))
            {
                efforts.Add((JsonNode)JsonValue.Create(opt.Value)!);
            }
            obj["availableEfforts"] = efforts;
        }

        if (qs.ConfigOptions is { Count: > 0 })
        {
            var opts = new JsonArray();
            foreach (var opt in qs.ConfigOptions.Take(15))
            {
                var node = JsonNode.Parse(opt.GetRawText());
                if (node is not null) opts.Add(node);
            }
            obj["configOptions"] = opts;
        }
        return obj;
    }

    internal static string Truncate(string? value, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var trimmed = value.Trim();
        return trimmed.Length <= maxChars ? trimmed : string.Concat(trimmed.AsSpan(0, maxChars - 1), "…");
    }

    internal static JsonArray FormatRemoteSessionsArray(JsonNode? remoteBody, string peerLabel, bool includeBackground)
    {
        var result = new JsonArray();
        var sessions = remoteBody?["sessions"] as JsonArray;
        if (sessions is null) return result;

        foreach (var item in sessions)
        {
            if (item is not JsonObject s) continue;
            if (!includeBackground && s["isBackground"]?.GetValue<bool>() == true) continue;
            var id = s["id"]?.GetValue<string>() ?? "";
            var topic = s["topic"]?.GetValue<string>();
            var name = s["name"]?.GetValue<string>();
            var title = !string.IsNullOrWhiteSpace(topic) ? topic : !string.IsNullOrWhiteSpace(name) ? name : id;
            var isAcp = s["appServerControlOnly"]?.GetValue<bool>() == true
                || s["hasAppServerControlHistory"]?.GetValue<bool>() == true
                || string.Equals(s["surface"]?.GetValue<string>(), "agent-control", StringComparison.OrdinalIgnoreCase);
            var sup = s["supervisor"] as JsonObject;
            var supState = sup?["state"]?.GetValue<string>();
            var needsAttention = sup?["needsAttention"]?.GetValue<bool>() == true;
            var normalizedState = DirectTlbxVoiceTools.NormalizeVoiceSessionState(null, supState, needsAttention && string.Equals(sup?["attentionReason"]?.GetValue<string>(), "approval", StringComparison.OrdinalIgnoreCase));

            result.Add((JsonNode)new JsonObject
            {
                ["id"] = id,
                ["peer"] = peerLabel,
                ["title"] = title,
                ["surface"] = isAcp ? "acp" : "terminal",
                ["profile"] = s["profileHint"]?.GetValue<string>() ?? sup?["profile"]?.GetValue<string>() ?? s["shellType"]?.GetValue<string>(),
                ["sessionStatus"] = "live",
                ["canSendPrompt"] = true,
                ["state"] = normalizedState,
                ["lastTurnState"] = supState ?? "idle",
                ["needsAttention"] = needsAttention,
                ["attentionReason"] = sup?["attentionReason"]?.GetValue<string>(),
                ["workingDirectory"] = s["currentDirectory"]?.GetValue<string>()
            });
        }
        return result;
    }

    internal static string EscapeSegment(string value) => Uri.EscapeDataString(value);

    internal static string FormatInt(int value) => value.ToString(CultureInfo.InvariantCulture);
}
