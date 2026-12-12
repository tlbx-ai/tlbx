using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Models;
using Ai.Tlbx.Ade.Server.Models.Mods;
using Ai.Tlbx.Ade.Server.Models.Update;
using Ai.Tlbx.Ade.Server.Services.Mods;
using Ai.Tlbx.Ade.Server.Settings;

using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Certificates;
using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Models.History;
using Ai.Tlbx.Ade.Server.Models.Sessions;
using Ai.Tlbx.Ade.Server.Models.System;
namespace Ai.Tlbx.Ade.Server.Services.WebSockets;

public sealed class SettingsWebSocketHandler
{
    private readonly SettingsService _settingsService;
    private readonly UpdateService _updateService;
    private readonly ModStorageService _modStorageService;
    private readonly AuthService _authService;
    private readonly ShutdownService _shutdownService;

    public SettingsWebSocketHandler(
        SettingsService settingsService,
        UpdateService updateService,
        ModStorageService modStorageService,
        AuthService authService,
        ShutdownService shutdownService)
    {
        _settingsService = settingsService;
        _updateService = updateService;
        _modStorageService = modStorageService;
        _authService = authService;
        _shutdownService = shutdownService;
    }

    public async Task HandleAsync(HttpContext context)
    {
        // SECURITY: Validate auth before accepting WebSocket
        var authentication = _authService.AuthenticateRequestWithContext(context.Request);
        if (authentication.Method == RequestAuthMethod.None)
        {
            context.Response.StatusCode = 401;
            return;
        }

        using var ws = await context.WebSockets.AcceptWebSocketAsync(new WebSocketAcceptContext
        {
            DangerousEnableCompression = true
        });
        using var authLease = _authService.TrackWebSocketAuthentication(authentication, ws);
        var sendLock = new SemaphoreSlim(1, 1);
        var shutdownToken = _shutdownService.Token;

        async Task SendMessageAsync(SettingsWsMessage message)
        {
            if (ws.State != WebSocketState.Open)
            {
                return;
            }

            await sendLock.WaitAsync(shutdownToken);
            try
            {
                if (ws.State != WebSocketState.Open)
                {
                    return;
                }

                var json = JsonSerializer.Serialize(message, AppJsonContext.Default.SettingsWsMessage);
                var bytes = Encoding.UTF8.GetBytes(json);
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, shutdownToken);
            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                sendLock.Release();
            }
        }

        void OnSettingsChange(MidTermSettings s) => _ = SendMessageAsync(new SettingsWsMessage
        {
            Type = "settings",
            Settings = MidTermSettingsPublic.FromSettings(s)
        });

        void OnUpdateChange(UpdateInfo u) => _ = SendMessageAsync(new SettingsWsMessage
        {
            Type = "update",
            Update = u
        });

        void OnModsChange(ModRuntimeSnapshot snapshot) => _ = SendMessageAsync(new SettingsWsMessage
        {
            Type = "mods",
            Mods = snapshot
        });

        var settingsListenerId = _settingsService.AddSettingsListener(OnSettingsChange);
        var updateListenerId = _updateService.AddUpdateListener(OnUpdateChange);
        var modsListenerId = _modStorageService.AddModsListener(OnModsChange);

        try
        {
            await SendMessageAsync(new SettingsWsMessage
            {
                Type = "settings",
                Settings = MidTermSettingsPublic.FromSettings(_settingsService.Load())
            });

            await SendMessageAsync(new SettingsWsMessage
            {
                Type = "mods",
                Mods = _modStorageService.GetRuntimeSnapshot()
            });

            var latestUpdate = _updateService.LatestUpdate;
            if (latestUpdate is not null)
            {
                await SendMessageAsync(new SettingsWsMessage
                {
                    Type = "update",
                    Update = latestUpdate
                });
            }

            var buffer = new byte[1024];
            while (ws.State == WebSocketState.Open && !shutdownToken.IsCancellationRequested)
            {
                try
                {
                    var result = await ws.ReceiveAsync(buffer, shutdownToken);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }
                    // A foreground client requests a fresh snapshot to prove that
                    // this settings connection survived browser suspension.
                    if (result.MessageType == WebSocketMessageType.Text &&
                        result.EndOfMessage && result.Count == 1 && buffer[0] == (byte)'?')
                    {
                        await SendMessageAsync(new SettingsWsMessage
                        {
                            Type = "settings",
                            Settings = MidTermSettingsPublic.FromSettings(_settingsService.Load())
                        });
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    break;
                }
            }
        }
        finally
        {
            _settingsService.RemoveSettingsListener(settingsListenerId);
            _updateService.RemoveUpdateListener(updateListenerId);
            _modStorageService.RemoveModsListener(modsListenerId);
            sendLock.Dispose();

            if (ws.State == WebSocketState.Open)
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, cts.Token);
                }
                catch
                {
                }
            }
        }
    }
}
