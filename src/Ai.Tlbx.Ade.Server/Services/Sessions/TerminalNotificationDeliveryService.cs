using System.Threading.Channels;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

/// <summary>
/// Resolves notification priority once per event and attempts native delivery
/// before forwarding the event to browser clients. This prevents one native
/// notification per connected State WebSocket and preserves browser fallback.
/// </summary>
public sealed class TerminalNotificationDeliveryService : BackgroundService
{
    private readonly SessionTelemetryService _telemetry;
    private readonly TtyHostSessionManager _sessionManager;
    private readonly SettingsService _settingsService;
    private readonly SessionAppServerControlRuntimeService? _appServerControlRuntime;
    private readonly Channel<TerminalNotificationMessage> _pending = Channel.CreateBounded<TerminalNotificationMessage>(
        new BoundedChannelOptions(256)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });

    public event Action<TerminalNotificationMessage>? NotificationReady;

    public TerminalNotificationDeliveryService(
        SessionTelemetryService telemetry,
        TtyHostSessionManager sessionManager,
        SettingsService settingsService,
        SessionAppServerControlRuntimeService? appServerControlRuntime = null)
    {
        _telemetry = telemetry;
        _sessionManager = sessionManager;
        _settingsService = settingsService;
        _appServerControlRuntime = appServerControlRuntime;
        _telemetry.TerminalNotificationReceived += OnNotificationReceived;
        if (_appServerControlRuntime is not null)
        {
            _appServerControlRuntime.NotificationRequested += OnNotificationReceived;
        }
    }

    private void OnNotificationReceived(TerminalNotificationMessage notification)
    {
        _pending.Writer.TryWrite(notification);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var notification in _pending.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
        {
            try
            {
                NotificationReady?.Invoke(await DeliverAsync(notification, stoppingToken).ConfigureAwait(false));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Exception(ex, "TerminalNotificationDeliveryService.Deliver");
                NotificationReady?.Invoke(WithDelivery(notification, ResolvePriority(notification), nativeHandled: false));
            }
        }
    }

    private async Task<TerminalNotificationMessage> DeliverAsync(
        TerminalNotificationMessage notification,
        CancellationToken ct)
    {
        var priority = ResolvePriority(notification);
        var settings = _settingsService.Load();
        var wantsDesktopNotification = settings.BellStyle is BellStyleSetting.Notification or BellStyleSetting.Both;
        if (priority != NotificationPrioritySetting.Important || !wantsDesktopNotification)
        {
            return WithDelivery(notification, priority, nativeHandled: false);
        }

        var session = _sessionManager.GetSession(notification.SessionId);
        var (nativeTitle, nativeBody) = FormatNativeNotification(notification, session);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var result = await _sessionManager.ShowNativeNotificationAsync(
            notification.SessionId,
            new TtyHostNotificationRequest
            {
                Title = nativeTitle,
                Body = nativeBody,
                Tag = notification.SessionId,
                Urgent = true
            },
            timeout.Token).ConfigureAwait(false);

        if (!result.Success && !string.IsNullOrWhiteSpace(result.Error))
        {
            Log.Warn(() => $"Native notification fallback for session {notification.SessionId}: {result.Error}");
        }

        return WithDelivery(notification, priority, result.Success);
    }

    private NotificationPrioritySetting ResolvePriority(TerminalNotificationMessage notification)
    {
        return notification.Priority ?? _settingsService.Load().NotificationPriority;
    }

    internal static (string Title, string Body) FormatNativeNotification(
        TerminalNotificationMessage notification,
        SessionInfo? session)
    {
        var rawTitle = notification.Title?.Trim();
        var rawBody = string.IsNullOrWhiteSpace(notification.Body)
            ? "Terminal attention requested"
            : notification.Body.Trim();
        var sessionName = ResolveSessionName(session, rawTitle);
        var topic = string.IsNullOrWhiteSpace(session?.Topic) ? null : session!.Topic!.Trim();

        var title = topic is not null
            ? $"{sessionName} — {topic}"
            : !string.IsNullOrEmpty(rawTitle) && !string.Equals(rawTitle, sessionName, StringComparison.OrdinalIgnoreCase)
                ? $"{sessionName} · {rawTitle}"
                : sessionName;

        var detail = !string.IsNullOrEmpty(rawTitle)
            && !string.Equals(rawTitle, sessionName, StringComparison.OrdinalIgnoreCase)
            && !rawBody.StartsWith(rawTitle, StringComparison.OrdinalIgnoreCase)
                ? $"{rawTitle}: {rawBody}"
                : rawBody;

        var contextHeader = topic is not null ? $"{sessionName} · {topic}" : sessionName;
        var body = $"{contextHeader}\n{detail}";
        return (title, body);
    }

    private static string ResolveSessionName(SessionInfo? session, string? fallbackTitle)
    {
        if (!string.IsNullOrWhiteSpace(session?.Name)) return session.Name.Trim();
        if (!string.IsNullOrWhiteSpace(session?.TerminalTitle)) return session.TerminalTitle.Trim();
        if (!string.IsNullOrWhiteSpace(session?.CurrentDirectory))
        {
            var trimmed = session.CurrentDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var leaf = Path.GetFileName(trimmed);
            if (!string.IsNullOrWhiteSpace(leaf)) return leaf;
            return session.CurrentDirectory.Trim();
        }
        if (!string.IsNullOrWhiteSpace(fallbackTitle)) return fallbackTitle.Trim();
        return "tlbx";
    }

    private static TerminalNotificationMessage WithDelivery(
        TerminalNotificationMessage source,
        NotificationPrioritySetting priority,
        bool nativeHandled)
    {
        return new TerminalNotificationMessage
        {
            SessionId = source.SessionId,
            Protocol = source.Protocol,
            Title = source.Title,
            Body = source.Body,
            Force = source.Force,
            Priority = priority,
            NativeHandled = nativeHandled
        };
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _telemetry.TerminalNotificationReceived -= OnNotificationReceived;
        if (_appServerControlRuntime is not null)
        {
            _appServerControlRuntime.NotificationRequested -= OnNotificationReceived;
        }
        _pending.Writer.TryComplete();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
