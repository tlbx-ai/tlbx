using System.Collections.Concurrent;

namespace Ai.Tlbx.Ade.Server.Services.Secrets;

public sealed class SecretPromptService(SecretVault vault)
{
    private const int DefaultTimeoutSeconds = 300;
    private const int MinTimeoutSeconds = 15;
    private const int MaxTimeoutSeconds = 900;
    private const int MaxFields = 12;

    private sealed class PendingPrompt
    {
        public required SecretPromptItem Item { get; init; }
        public required string[] Tags { get; init; }
        public required TaskCompletionSource<SecretPromptResult> Completion { get; init; }
    }

    private readonly ConcurrentDictionary<string, PendingPrompt> _pending = new(StringComparer.Ordinal);

    public event Action<SecretPromptStateMessage>? OnStateChanged;

    public SecretPromptSnapshotMessage GetSnapshot() => new()
    {
        Items = _pending.Values
            .Select(static p => p.Item)
            .OrderBy(static i => i.CreatedAt, StringComparer.Ordinal)
            .ToList()
    };

    public async Task<SecretPromptResult> RequestAsync(
        SecretPromptRequest request,
        string? sessionId,
        string? sessionLabel,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var name = (request.Name ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 120 || name.Any(char.IsControl))
            throw new ArgumentException("A valid vault entry name is required.");

        var purpose = (request.Purpose ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(purpose) || purpose.Length > 400)
            throw new ArgumentException("A concise purpose (1-400 characters) is required.");

        var timeoutSeconds = request.TimeoutSeconds ?? DefaultTimeoutSeconds;
        if (timeoutSeconds is < MinTimeoutSeconds or > MaxTimeoutSeconds)
            throw new ArgumentException($"timeoutSeconds must be between {MinTimeoutSeconds} and {MaxTimeoutSeconds}.");

        var fields = NormalizeFields(request.Fields);
        var description = string.IsNullOrWhiteSpace(request.Description)
            ? purpose
            : request.Description.Trim();
        var tags = (request.Tags ?? [])
            .Where(static t => !string.IsNullOrWhiteSpace(t))
            .Select(static t => t.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var requestId = Guid.NewGuid().ToString("N")[..12];
        var item = new SecretPromptItem
        {
            RequestId = requestId,
            SessionId = string.IsNullOrWhiteSpace(sessionId) ? "ad-hoc" : sessionId.Trim(),
            SessionLabel = string.IsNullOrWhiteSpace(sessionLabel) ? null : sessionLabel.Trim(),
            Name = name,
            Purpose = purpose,
            Description = description,
            Overwrite = request.Overwrite,
            Fields = fields,
            TimeoutSeconds = timeoutSeconds,
            CreatedAt = DateTimeOffset.UtcNow.ToString("O")
        };

        var pending = new PendingPrompt
        {
            Item = item,
            Tags = tags,
            Completion = new TaskCompletionSource<SecretPromptResult>(TaskCreationOptions.RunContinuationsAsynchronously)
        };

        if (!_pending.TryAdd(requestId, pending))
            throw new InvalidOperationException("Failed to register credential prompt.");

        Broadcast("pending", requestId, item);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        try
        {
            return await pending.Completion.Task.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (_pending.TryRemove(requestId, out _))
            {
                Broadcast("expired", requestId, null);
            }
            return new SecretPromptResult
            {
                Status = "timed_out",
                Name = name,
                Reason = FormattableString.Invariant($"Credential prompt timed out after {timeoutSeconds}s without user submission.")
            };
        }
        catch (OperationCanceledException)
        {
            if (_pending.TryRemove(requestId, out _))
            {
                Broadcast("cancelled", requestId, null);
            }
            throw;
        }
    }

    public SecretPromptResult Submit(string requestId, Dictionary<string, string>? values)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !_pending.TryGetValue(requestId, out var pending))
            throw new KeyNotFoundException("Credential prompt not found or already completed.");

        var submitted = values ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var fieldsToSave = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var field in pending.Item.Fields)
        {
            submitted.TryGetValue(field.Key, out var raw);
            var val = raw ?? string.Empty;
            if (field.Required && string.IsNullOrEmpty(val))
                throw new ArgumentException($"Field '{field.Label ?? field.Key}' is required.");
            if (!string.IsNullOrEmpty(val) || field.Required)
                fieldsToSave[field.Key] = val;
        }

        if (fieldsToSave.Count == 0)
            throw new ArgumentException("At least one field value must be provided.");

        var existing = vault.List().Any(entry => string.Equals(entry.Name, pending.Item.Name, StringComparison.Ordinal));
        if (existing && !pending.Item.Overwrite)
            throw new InvalidOperationException($"Vault entry '{pending.Item.Name}' already exists.");

        var entry = new VaultEntry
        {
            Name = pending.Item.Name,
            Description = pending.Item.Description,
            Tags = pending.Tags,
            Fields = fieldsToSave,
            BinaryFields = []
        };

        vault.Set(entry, existing ? pending.Item.Name : null);

        if (!_pending.TryRemove(requestId, out _))
            throw new KeyNotFoundException("Credential prompt already completed.");

        var escapedName = Uri.EscapeDataString(pending.Item.Name);
        var references = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in fieldsToSave.Keys)
        {
            references[key] = $"secret://{escapedName}/{Uri.EscapeDataString(key)}";
        }

        var result = new SecretPromptResult
        {
            Status = "saved",
            Name = pending.Item.Name,
            Fields = [.. fieldsToSave.Keys],
            References = references,
            Note = "Saved encrypted in tlbx Secret Vault. Use secrets_exec with secret://<name>/<field> references to run connection tests without exposing values to the model."
        };

        Broadcast("saved", requestId, null);
        pending.Completion.TrySetResult(result);
        return result;
    }

    public SecretPromptResult Cancel(string requestId, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !_pending.TryRemove(requestId, out var pending))
            throw new KeyNotFoundException("Credential prompt not found or already completed.");

        var cleanReason = string.IsNullOrWhiteSpace(reason) ? "Cancelled by user." : reason.Trim();
        var result = new SecretPromptResult
        {
            Status = "cancelled",
            Name = pending.Item.Name,
            Reason = cleanReason
        };

        Broadcast("cancelled", requestId, null);
        pending.Completion.TrySetResult(result);
        return result;
    }

    private static List<SecretPromptFieldSpec> NormalizeFields(List<SecretPromptFieldSpec>? requested)
    {
        if (requested is null || requested.Count == 0)
        {
            return
            [
                new SecretPromptFieldSpec
                {
                    Key = "username",
                    Label = "Username",
                    Secret = false,
                    Placeholder = "User or DOMAIN\\User",
                    Required = true
                },
                new SecretPromptFieldSpec
                {
                    Key = "password",
                    Label = "Password",
                    Secret = true,
                    Placeholder = "Password",
                    Required = true
                }
            ];
        }

        if (requested.Count > MaxFields)
            throw new ArgumentException($"At most {MaxFields} fields are supported.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var normalized = new List<SecretPromptFieldSpec>(requested.Count);
        foreach (var spec in requested)
        {
            var key = (spec?.Key ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(key) || key.Length > 64 || key.Any(char.IsControl) || !seen.Add(key))
                throw new ArgumentException("Each field must have a unique, valid key.");
            normalized.Add(new SecretPromptFieldSpec
            {
                Key = key,
                Label = string.IsNullOrWhiteSpace(spec!.Label) ? key : spec.Label.Trim(),
                Secret = spec.Secret,
                Placeholder = string.IsNullOrWhiteSpace(spec.Placeholder) ? null : spec.Placeholder.Trim(),
                Required = spec.Required
            });
        }
        return normalized;
    }

    private void Broadcast(string action, string requestId, SecretPromptItem? item)
    {
        OnStateChanged?.Invoke(new SecretPromptStateMessage
        {
            Action = action,
            RequestId = requestId,
            Item = item
        });
    }
}
