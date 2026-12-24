using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Audit;

/// <summary>
/// Non-blocking structured audit service with rotating JSONL file sink, optional Windows Event Log,
/// Unix stdout/journald JSON sink, and optional RFC 5424 Syslog sink.
/// Completely inactive (zero disk/CPU overhead) when <c>audit.enabled</c> is false (pedestrian mode).
/// </summary>
public sealed class AuditLogService : IAsyncDisposable, IDisposable
{
    private const int RecentRingCapacity = 200;
    private const int ChannelCapacity = 2048;

    private readonly EffectivePolicyService _policyService;
    private readonly string _auditDirectory;
    private readonly string _serverVersion;
    private readonly Channel<AuditEvent>? _channel;
    private readonly Task? _writerTask;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _recentLock = new();
    private readonly Queue<AuditEvent> _recentEvents = new(RecentRingCapacity);
    private readonly Lock _fileLock = new();
    private readonly Lock _dynamicSecretsLock = new();
    private readonly HashSet<string> _dynamicSecrets = new(StringComparer.Ordinal);
    private DateOnly _lastPruneDate;
    private int _disposed;

    public bool IsEnabled => _policyService.IsCorporateManaged && _policyService.Policy.Audit.Enabled;
    public bool LogTerminalInput => IsEnabled && _policyService.Policy.Audit.LogTerminalInput;
    public string AuditDirectory => _auditDirectory;

    public AuditLogService(
        EffectivePolicyService policyService,
        SettingsService settingsService,
        string? serverVersion = null)
        : this(
            policyService,
            ResolveAuditDirectory(policyService, settingsService.SettingsDirectory),
            serverVersion)
    {
    }

    internal AuditLogService(
        EffectivePolicyService policyService,
        string auditDirectory,
        string? serverVersion = null)
    {
        _policyService = policyService;
        _auditDirectory = auditDirectory;
        _serverVersion = serverVersion ?? Startup.CliCommands.GetVersion();

        if (IsEnabled)
        {
            _channel = Channel.CreateBounded<AuditEvent>(new BoundedChannelOptions(ChannelCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _writerTask = Task.Run(() => ProcessEventsAsync(_cts.Token), _cts.Token);
        }
    }

    /// <summary>
    /// Registers an active runtime secret (e.g., unlocked vault value) so it can never leak into audit logs.
    /// </summary>
    public void RegisterSensitiveValue(string? secret)
    {
        if (!IsEnabled || string.IsNullOrEmpty(secret) || secret.Length < 6)
        {
            return;
        }

        lock (_dynamicSecretsLock)
        {
            if (_dynamicSecrets.Count < 256)
            {
                _dynamicSecrets.Add(secret);
            }
        }
    }

    public void Record(
        string category,
        string action,
        string outcome = "allow",
        string? actor = null,
        string? sourceIp = null,
        string? policyKey = null,
        string? target = null,
        string? detail = null)
    {
        if (!IsEnabled || _channel is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        string[]? secretsSnapshot;
        lock (_dynamicSecretsLock)
        {
            secretsSnapshot = _dynamicSecrets.Count > 0 ? [.. _dynamicSecrets] : null;
        }

        var evt = new AuditEvent
        {
            TimestampUtc = DateTimeOffset.UtcNow,
            Category = category,
            Action = action,
            Outcome = outcome,
            Actor = string.IsNullOrWhiteSpace(actor) ? "local" : actor.Trim(),
            SourceIp = sourceIp,
            PolicyKey = string.IsNullOrWhiteSpace(policyKey) ? null : policyKey,
            Target = AuditSecretRedactor.Redact(target, secretsSnapshot),
            Detail = AuditSecretRedactor.Redact(detail, secretsSnapshot),
            MachineName = Environment.MachineName,
            OrganizationName = _policyService.Policy.OrganizationName,
            ServerVersion = _serverVersion
        };

        lock (_recentLock)
        {
            if (_recentEvents.Count >= RecentRingCapacity)
            {
                _recentEvents.Dequeue();
            }
            _recentEvents.Enqueue(evt);
        }

        _channel.Writer.TryWrite(evt);
    }

    public void RecordHttp(
        HttpContext context,
        string category,
        string action,
        string outcome = "allow",
        string? policyKey = null,
        string? target = null,
        string? detail = null)
    {
        if (!IsEnabled)
        {
            return;
        }

        var actor = ResolveHttpActor(context);
        var sourceIp = context.Connection.RemoteIpAddress?.ToString();
        Record(category, action, outcome, actor, sourceIp, policyKey, target ?? context.Request.Path.Value, detail);
    }

    public void RecordPolicyDenied(HttpContext context, PolicyDecision decision)
    {
        RecordHttp(
            context,
            category: "policy",
            action: "policy.deny",
            outcome: "deny",
            policyKey: decision.PolicyKey,
            target: $"{context.Request.Method} {context.Request.Path}",
            detail: decision.Reason);
    }

    public AuditRecentResponse GetRecentEvents(int maxCount = 100)
    {
        var clamped = Math.Clamp(maxCount, 1, RecentRingCapacity);
        List<AuditEvent> snapshot;
        lock (_recentLock)
        {
            snapshot = _recentEvents.Reverse().Take(clamped).ToList();
        }

        return new AuditRecentResponse
        {
            Enabled = IsEnabled,
            LogTerminalInput = LogTerminalInput,
            AuditDirectory = IsEnabled ? _auditDirectory : null,
            Events = snapshot
        };
    }

    public async Task FlushAsync(CancellationToken ct = default)
    {
        if (_channel is null || _writerTask is null)
        {
            return;
        }

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_channel.Reader.Count > 0 && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            await Task.Delay(15, ct).ConfigureAwait(false);
        }
    }

    private async Task ProcessEventsAsync(CancellationToken ct)
    {
        if (_channel is null)
        {
            return;
        }

        try
        {
            await foreach (var evt in _channel.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var line = JsonSerializer.Serialize(evt, AuditJsonContext.Default.AuditEvent);
                WriteFileSink(evt, line);
                WriteStdoutSink(line);
                WriteWindowsEventLogSink(evt, line);
                await WriteSyslogSinkAsync(evt, line, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Drain remaining queued events cleanly on shutdown
            while (_channel.Reader.TryRead(out var remaining))
            {
                var line = JsonSerializer.Serialize(remaining, AuditJsonContext.Default.AuditEvent);
                WriteFileSink(remaining, line);
            }
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Audit writer stopped unexpectedly: {ex.Message}");
        }
    }

    private void WriteFileSink(AuditEvent evt, string jsonLine)
    {
        try
        {
            lock (_fileLock)
            {
                Directory.CreateDirectory(_auditDirectory);
                var today = DateOnly.FromDateTime(evt.TimestampUtc.UtcDateTime);
                var filePath = Path.Combine(_auditDirectory, string.Create(CultureInfo.InvariantCulture, $"audit-{today:yyyy-MM-dd}.jsonl"));

                var maxBytes = Math.Max(1, _policyService.Policy.Audit.MaxFileSizeMb) * 1024L * 1024L;
                if (File.Exists(filePath) && new FileInfo(filePath).Length >= maxBytes)
                {
                    RotateFile(filePath);
                }

                File.AppendAllText(filePath, jsonLine + "\n", Encoding.UTF8);

                if (today != _lastPruneDate)
                {
                    _lastPruneDate = today;
                    PruneOldAuditFiles(today);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Audit file sink failed: {ex.Message}");
        }
    }

    private static void RotateFile(string filePath)
    {
        var stamp = DateTime.UtcNow.ToString("HHmmssfff", CultureInfo.InvariantCulture);
        var dir = Path.GetDirectoryName(filePath) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(filePath);
        var rotated = Path.Combine(dir, $"{stem}-{stamp}.jsonl");
        File.Move(filePath, rotated, overwrite: true);
    }

    private void PruneOldAuditFiles(DateOnly today)
    {
        var retentionDays = Math.Max(1, _policyService.Policy.Audit.RetentionDays);
        var cutoff = today.AddDays(-retentionDays).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_auditDirectory, "audit-*.jsonl"))
            {
                var info = new FileInfo(file);
                if (info.LastWriteTimeUtc < cutoff)
                {
                    info.Delete();
                }
            }
        }
        catch
        {
        }
    }

    private void WriteStdoutSink(string jsonLine)
    {
        if (!_policyService.Policy.Audit.StdoutJson)
        {
            return;
        }

        try
        {
            Console.Out.WriteLine(jsonLine);
        }
        catch
        {
        }
    }

    private void WriteWindowsEventLogSink(AuditEvent evt, string jsonLine)
    {
#if WINDOWS
        if (!OperatingSystem.IsWindows() || !_policyService.Policy.Audit.WindowsEventLog)
        {
            return;
        }

        try
        {
            const string source = "MidTerm";
            if (!EventLog.SourceExists(source))
            {
                EventLog.CreateEventSource(source, "Application");
            }

            var entryType = evt.Outcome switch
            {
                "deny" => EventLogEntryType.Warning,
                "error" => EventLogEntryType.Error,
                _ => EventLogEntryType.Information
            };

            EventLog.WriteEntry(source, $"[tlbx-audit] {jsonLine}", entryType);
        }
        catch
        {
        }
#endif
    }

    private async Task WriteSyslogSinkAsync(AuditEvent evt, string jsonLine, CancellationToken ct)
    {
        var endpoint = _policyService.Policy.Audit.SyslogEndpoint;
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return;
        }

        if (!TryParseSyslogEndpoint(endpoint, out var host, out var port))
        {
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            using var client = new TcpClient();
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
            var severity = evt.Outcome switch
            {
                "error" => 3,
                "deny" => 4,
                _ => 6
            };
            // RFC 5424: facility=10 (authpriv) => PRI = 10*8 + severity
            var pri = 80 + severity;
            var msg = string.Create(
                CultureInfo.InvariantCulture,
                $"<{pri}>1 {evt.TimestampUtc:yyyy-MM-ddTHH:mm:ss.fffZ} {evt.MachineName} tlbx - {evt.EventId} - {jsonLine}\n");
            var bytes = Encoding.UTF8.GetBytes(msg);
            using var netStream = client.GetStream();
            await netStream.WriteAsync(bytes, timeoutCts.Token).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private static bool TryParseSyslogEndpoint(string endpoint, out string host, out int port)
    {
        host = string.Empty;
        port = 514;

        var trimmed = endpoint.Trim();
        if (Uri.TryCreate(trimmed.Contains("://", StringComparison.Ordinal) ? trimmed : $"tcp://{trimmed}", UriKind.Absolute, out var uri) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            host = uri.Host;
            port = uri.Port > 0 ? uri.Port : 514;
            return true;
        }

        return false;
    }

    private static string ResolveAuditDirectory(EffectivePolicyService policyService, string settingsDirectory)
    {
        var configured = policyService.Policy.Audit.FileDirectory;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return configured.Trim();
        }

        return Path.Combine(settingsDirectory, "audit");
    }

    private static string ResolveHttpActor(HttpContext context)
    {
        if (context.Items.TryGetValue("TlbxActor", out var actorObj) && actorObj is string actor && !string.IsNullOrWhiteSpace(actor))
        {
            return actor;
        }

        if (RequestAccessContext.IsApiKeyAuthenticated(context))
        {
            return "api-key";
        }

        if (RequestAccessContext.HasFullUserAccess(context))
        {
            return "authenticated-user";
        }

        return "anonymous";
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _channel?.Writer.TryComplete();
        _cts.Cancel();
        if (_writerTask is not null)
        {
            try
            {
                await _writerTask.WaitAsync(TimeSpan.FromSeconds(3), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
        _cts.Dispose();
    }
}
