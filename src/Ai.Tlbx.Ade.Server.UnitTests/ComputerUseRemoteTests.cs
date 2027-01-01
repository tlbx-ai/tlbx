using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Ai.Tlbx.Ade.Server.Services.ComputerUse;
using Ai.Tlbx.Ade.Server.Settings;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ComputerUseRemoteTests
{
    private static SettingsService CreateTempSettings(bool computerUseEnabled = true)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"tlbx-cu-remote-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var settingsPath = Path.Combine(dir, "settings.json");
        var svc = new SettingsService(settingsPath);
        var cfg = svc.Load();
        cfg.ComputerUseEnabled = computerUseEnabled;
        svc.Save(cfg);
        return svc;
    }

    private sealed class StubLocalBackend : IComputerUseBackend
    {
        public string PlatformName => "stub-local";
        public event Action? OnGlobalKillHotkey { add { } remove { } }
        public Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct) => Task.FromResult<List<ComputerMonitorInfo>>([]);
        public Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
            => Task.FromResult(new ComputerWindowsResponse { Platform = PlatformName, Windows = [] });
        public Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
            => Task.FromResult<ComputerWindowInfo?>(null);
        public Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct) => Task.CompletedTask;
        public Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
            => throw new InvalidOperationException("Local backend should not be called when remote VNC backend is active.");
        public Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
            => throw new InvalidOperationException("Local backend should not be called when remote VNC backend is active.");
        public Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct) => Task.FromResult((0, 0));
        public Task SetCursorPositionAsync(int x, int y, CancellationToken ct) => Task.CompletedTask;
        public Task<string?> GetFocusedWindowIdAsync(CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct) => Task.FromResult<List<ComputerUiNode>>([]);
        public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct) => Task.FromResult(false);
        public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct) => Task.FromResult(false);
        public Task<string> ReadClipboardTextAsync(CancellationToken ct) => Task.FromResult(string.Empty);
        public Task WriteClipboardTextAsync(string text, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> WindowActionAsync(string windowId, string op, CancellationToken ct) => Task.FromResult(false);
        public void ReleaseAllInput() { }
        public void SetKillHotkeyEnabled(bool enabled) { }
        public void AddSetupHints(List<string> hints) { }
    }

    private sealed class MockRfbServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        private readonly byte _securityType;
        private readonly string? _password;
        private readonly int _width;
        private readonly int _height;
        private readonly bool _useZlib;

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public List<(int X, int Y, byte Mask)> PointerEvents { get; } = [];
        public List<(bool Down, uint KeySym)> KeyEvents { get; } = [];
        public List<string> ReceivedClipboards { get; } = [];

        public MockRfbServer(byte securityType = 1, string? password = null, int width = 32, int height = 24, bool useZlib = false)
        {
            _securityType = securityType;
            _password = password;
            _width = width;
            _height = height;
            _useZlib = useZlib;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _loop = Task.Run(() => AcceptLoopAsync(_cts.Token), _cts.Token);
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        await HandleClientAsync(client, ct).ConfigureAwait(false);
                    }
                }, ct);
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            await using (var stream = client.GetStream())
            {
                try
                {
                    // 1. Version
                    await stream.WriteAsync("RFB 003.008\n"u8.ToArray(), ct).ConfigureAwait(false);
                    var clientVer = new byte[12];
                    await stream.ReadExactlyAsync(clientVer, ct).ConfigureAwait(false);

                    // 2. Security types
                    await stream.WriteAsync(new byte[] { 1, _securityType }, ct).ConfigureAwait(false);
                    var chosen = new byte[1];
                    await stream.ReadExactlyAsync(chosen, ct).ConfigureAwait(false);

                    if (_securityType == 2)
                    {
                        var challenge = RandomNumberGenerator.GetBytes(16);
                        await stream.WriteAsync(challenge, ct).ConfigureAwait(false);
                        var response = new byte[16];
                        await stream.ReadExactlyAsync(response, ct).ConfigureAwait(false);
                        var expected = ComputeVncDes(challenge, _password ?? string.Empty);
                        if (!CryptographicOperations.FixedTimeEquals(response, expected))
                        {
                            var reason = Encoding.UTF8.GetBytes("Wrong VNC password");
                            var fail = new byte[8 + reason.Length];
                            BinaryPrimitives.WriteUInt32BigEndian(fail.AsSpan(0, 4), 1);
                            BinaryPrimitives.WriteUInt32BigEndian(fail.AsSpan(4, 4), (uint)reason.Length);
                            reason.CopyTo(fail, 8);
                            await stream.WriteAsync(fail, ct).ConfigureAwait(false);
                            return;
                        }
                    }

                    // SecurityResult = OK
                    await stream.WriteAsync(new byte[4], ct).ConfigureAwait(false);

                    // 3. ClientInit
                    var clientInit = new byte[1];
                    await stream.ReadExactlyAsync(clientInit, ct).ConfigureAwait(false);

                    // 4. ServerInit
                    var nameBytes = Encoding.UTF8.GetBytes("MockVncDesktop");
                    var serverInit = new byte[24 + nameBytes.Length];
                    BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(0, 2), (ushort)_width);
                    BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(2, 2), (ushort)_height);
                    serverInit[4] = 32; // bpp
                    serverInit[5] = 24; // depth
                    serverInit[6] = 0;  // little endian
                    serverInit[7] = 1;  // true color
                    BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(8, 2), 255);
                    BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(10, 2), 255);
                    BinaryPrimitives.WriteUInt16BigEndian(serverInit.AsSpan(12, 2), 255);
                    serverInit[14] = 0;
                    serverInit[15] = 8;
                    serverInit[16] = 16;
                    BinaryPrimitives.WriteUInt32BigEndian(serverInit.AsSpan(20, 4), (uint)nameBytes.Length);
                    nameBytes.CopyTo(serverInit, 24);
                    await stream.WriteAsync(serverInit, ct).ConfigureAwait(false);

                    // Send initial ServerCutText
                    var clip = Encoding.Latin1.GetBytes("remote-clip-init");
                    var cutMsg = new byte[8 + clip.Length];
                    cutMsg[0] = 3;
                    BinaryPrimitives.WriteUInt32BigEndian(cutMsg.AsSpan(4, 4), (uint)clip.Length);
                    clip.CopyTo(cutMsg, 8);
                    await stream.WriteAsync(cutMsg, ct).ConfigureAwait(false);

                    // 5. Client message loop
                    using var zlibOut = new MemoryStream();
                    using var zlibStream = new ZLibStream(zlibOut, CompressionLevel.Fastest, leaveOpen: true);
                    var typeBuf = new byte[1];
                    while (!ct.IsCancellationRequested)
                    {
                        await stream.ReadExactlyAsync(typeBuf, ct).ConfigureAwait(false);
                        switch (typeBuf[0])
                        {
                            case 0: // SetPixelFormat
                                await stream.ReadExactlyAsync(new byte[19], ct).ConfigureAwait(false);
                                break;
                            case 2: // SetEncodings
                            {
                                var hdr = new byte[3];
                                await stream.ReadExactlyAsync(hdr, ct).ConfigureAwait(false);
                                var count = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(1, 2));
                                await stream.ReadExactlyAsync(new byte[count * 4], ct).ConfigureAwait(false);
                                break;
                            }
                            case 3: // FramebufferUpdateRequest
                            {
                                var req = new byte[9];
                                await stream.ReadExactlyAsync(req, ct).ConfigureAwait(false);
                                await SendFramebufferAsync(stream, zlibOut, zlibStream, ct).ConfigureAwait(false);
                                break;
                            }
                            case 4: // KeyEvent
                            {
                                var ke = new byte[7];
                                await stream.ReadExactlyAsync(ke, ct).ConfigureAwait(false);
                                var down = ke[0] != 0;
                                var ks = BinaryPrimitives.ReadUInt32BigEndian(ke.AsSpan(3, 4));
                                lock (KeyEvents) KeyEvents.Add((down, ks));
                                break;
                            }
                            case 5: // PointerEvent
                            {
                                var pe = new byte[5];
                                await stream.ReadExactlyAsync(pe, ct).ConfigureAwait(false);
                                var mask = pe[0];
                                var px = BinaryPrimitives.ReadUInt16BigEndian(pe.AsSpan(1, 2));
                                var py = BinaryPrimitives.ReadUInt16BigEndian(pe.AsSpan(3, 2));
                                lock (PointerEvents) PointerEvents.Add((px, py, mask));
                                break;
                            }
                            case 6: // ClientCutText
                            {
                                var ch = new byte[7];
                                await stream.ReadExactlyAsync(ch, ct).ConfigureAwait(false);
                                var len = (int)BinaryPrimitives.ReadUInt32BigEndian(ch.AsSpan(3, 4));
                                var payload = new byte[len];
                                await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
                                lock (ReceivedClipboards) ReceivedClipboards.Add(Encoding.Latin1.GetString(payload));
                                break;
                            }
                        }
                    }
                }
                catch { }
            }
        }

        private async Task SendFramebufferAsync(NetworkStream stream, MemoryStream zlibOut, ZLibStream zlibStream, CancellationToken ct)
        {
            // Fill pixel buffer: R=0x12, G=0x34, B=0x56, A=0xFF (matches RShift=0, GShift=8, BShift=16)
            var rawPixels = new byte[_width * _height * 4];
            for (var i = 0; i < rawPixels.Length; i += 4)
            {
                rawPixels[i] = 0x12;
                rawPixels[i + 1] = 0x34;
                rawPixels[i + 2] = 0x56;
                rawPixels[i + 3] = 0xFF;
            }

            if (_useZlib)
            {
                var startPos = (int)zlibOut.Length;
                zlibStream.Write(rawPixels, 0, rawPixels.Length);
                zlibStream.Flush();
                var endPos = (int)zlibOut.Length;
                var compressed = zlibOut.GetBuffer().AsSpan(startPos, endPos - startPos).ToArray();
                var packet = new byte[4 + 12 + 4 + compressed.Length];
                packet[0] = 0;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 1);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 0);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), 0);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(8, 2), (ushort)_width);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10, 2), (ushort)_height);
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12, 4), 6); // Zlib
                BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(16, 4), (uint)compressed.Length);
                compressed.CopyTo(packet, 20);
                await stream.WriteAsync(packet, ct).ConfigureAwait(false);
            }
            else
            {
                var packet = new byte[4 + 12 + rawPixels.Length];
                packet[0] = 0;
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2, 2), 1);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4, 2), 0);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(6, 2), 0);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(8, 2), (ushort)_width);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(10, 2), (ushort)_height);
                BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12, 4), 0); // Raw
                rawPixels.CopyTo(packet, 16);
                await stream.WriteAsync(packet, ct).ConfigureAwait(false);
            }
        }

        private static byte[] ComputeVncDes(byte[] challenge, string password)
        {
            var key = new byte[8];
            var pw = Encoding.Latin1.GetBytes(password);
            for (var i = 0; i < Math.Min(8, pw.Length); i++)
            {
                key[i] = VncComputerUseBackend.ReverseBits(pw[i]);
            }
#pragma warning disable CA5351
            using var des = DES.Create();
            des.Key = key;
            ReadOnlySpan<byte> zeroIv = stackalloc byte[8];
            var output = new byte[16];
            des.EncryptCbc(challenge.AsSpan(0, 8), zeroIv, output.AsSpan(0, 8), PaddingMode.None);
            des.EncryptCbc(challenge.AsSpan(8, 8), zeroIv, output.AsSpan(8, 8), PaddingMode.None);
            return output;
#pragma warning restore CA5351
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _listener.Stop();
            _listener.Dispose();
            try { await _loop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    [Fact]
    public void VncHelpersMapKeySymsAndReverseBitsCorrectly()
    {
        Assert.Equal((byte)0x80, VncComputerUseBackend.ReverseBits(0x01));
        Assert.Equal((byte)0xA5, VncComputerUseBackend.ReverseBits(0xA5));
        Assert.Equal((uint)'A', VncComputerUseBackend.RuneToX11KeySym(new Rune('A')));
        Assert.Equal(0x010020ACu, VncComputerUseBackend.RuneToX11KeySym(new Rune('€')));

        var hotkey = VncComputerUseBackend.ParseHotkeyKeySyms("Ctrl+Shift+Enter");
        Assert.Equal([0xFFE3u, 0xFFE1u, 0xFF0Du], hotkey);
    }

    [Fact]
    public async Task VncBackendAuthenticatesCapturesInputsAndSyncsClipboard()
    {
        await using var server = new MockRfbServer(securityType: 2, password: "s3cr3t", width: 40, height: 30, useZlib: true);
        var target = new ComputerRemoteTarget
        {
            Protocol = "vnc",
            Host = "127.0.0.1",
            Port = server.Port,
            DisplayTarget = string.Create(CultureInfo.InvariantCulture, $"127.0.0.1:{server.Port}")
        };

        // Wrong password must fail cleanly
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            VncComputerUseBackend.ConnectAsync(target, new ComputerRemoteCredentials { Password = "wrong" }, null, CancellationToken.None));

        // Correct password connects, captures Zlib framebuffer, sends input, and exchanges clipboard
        using var backend = await VncComputerUseBackend.ConnectAsync(
            target, new ComputerRemoteCredentials { Password = "s3cr3t" }, null, CancellationToken.None);

        Assert.Equal("vnc", backend.PlatformName);
        Assert.Equal(40, backend.Width);
        Assert.Equal(30, backend.Height);
        Assert.Equal("MockVncDesktop", backend.DesktopName);

        var capture = await backend.CaptureAsync(null, null, false, null, CancellationToken.None);
        Assert.Equal(40, capture.Width);
        Assert.Equal(30, capture.Height);
        Assert.Equal(0x12, capture.Rgba[0]);
        Assert.Equal(0x34, capture.Rgba[1]);
        Assert.Equal(0x56, capture.Rgba[2]);
        Assert.Equal(0xFF, capture.Rgba[3]);

        await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "click", Button = "left" }, 15, 10, null, null, CancellationToken.None);
        await backend.ExecuteInputStepAsync(new ComputerActionStep { Action = "hotkey", Keys = "Ctrl+C" }, null, null, null, null, CancellationToken.None);
        await backend.WriteClipboardTextAsync("hello-remote", CancellationToken.None);

        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Contains(server.PointerEvents, p => p.X == 15 && p.Y == 10 && p.Mask == 1);
        Assert.Contains(server.KeyEvents, k => k.Down && k.KeySym == 0xFFE3u);
        Assert.Contains(server.KeyEvents, k => k.Down && k.KeySym == (uint)'c');
        Assert.Contains("hello-remote", server.ReceivedClipboards, StringComparer.Ordinal);
    }

    [Fact]
    public async Task ComputerUseServiceRemoteVncApprovalRoutesSessionAndCleansUpOnKill()
    {
        await using var server = new MockRfbServer(securityType: 1, width: 32, height: 24, useZlib: false);
        var settings = CreateTempSettings(computerUseEnabled: true);
        using var service = new ComputerUseService(settings, new StubLocalBackend(), TimeSpan.FromSeconds(10), ownsBackend: false);

        var broadcasts = new List<ComputerSessionStateMessage>();
        service.OnStateChanged += msg => { lock (broadcasts) broadcasts.Add(msg); };

        var connectTask = service.HandleRemoteAsync(
            "sess-vnc",
            new ComputerRemoteRequest
            {
                Action = "connect",
                Protocol = "vnc",
                Host = "127.0.0.1",
                Port = server.Port,
                Reason = "Inspect remote build box"
            },
            linkService: null,
            policyService: null,
            CancellationToken.None);

        // Wait until pending broadcast arrives
        for (var i = 0; i < 40; i++)
        {
            var snap = service.GetSnapshot(["sess-vnc"]);
            if (snap.Items.Any(item => item.SessionId == "sess-vnc" && item.ApprovalState == "pending")) break;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        // User approves in UI with credentials
        var approvalMsg = await service.SetSessionApprovalAsync(
            "sess-vnc",
            new ComputerApprovalRequest
            {
                Approved = true,
                RemoteCredentials = new ComputerRemoteCredentials { Password = string.Empty }
            },
            linkService: null,
            CancellationToken.None);

        Assert.Equal("approved", approvalMsg.ApprovalState);
        Assert.True(approvalMsg.RemoteConnected);
        Assert.Equal("vnc", approvalMsg.RemoteTarget?.Protocol);

        var connectResult = await connectTask;
        Assert.True(connectResult.Connected);
        Assert.Equal(32, connectResult.Width);
        Assert.Equal(24, connectResult.Height);

        // Subsequent capture routes to the VNC backend (StubLocalBackend would throw!)
        var cap = await service.CaptureAsync("sess-vnc", new ComputerCaptureRequest { Format = "png", ReturnImage = true }, requireApproval: true, CancellationToken.None);
        Assert.Equal(32, cap.OriginalWidth);
        Assert.Equal(24, cap.OriginalHeight);

        var status = await service.GetStatusAsync("sess-vnc", CancellationToken.None);
        Assert.Equal("vnc", status.Platform);
        Assert.True(status.RemoteConnected);

        // Kill disconnects and clears remote state
        var killed = service.KillSession("sess-vnc");
        Assert.Equal("unapproved", killed.ApprovalState);
        Assert.False(killed.RemoteConnected);
        Assert.Null(killed.RemoteTarget);
    }

    [Fact]
    public async Task ComputerUseServiceRemoteRdpIssuesOneTimeBridgeTokenExcludedFromBroadcasts()
    {
        var settings = CreateTempSettings(computerUseEnabled: true);
        using var service = new ComputerUseService(settings, new StubLocalBackend(), TimeSpan.FromSeconds(10), ownsBackend: false);

        var broadcasts = new List<ComputerSessionStateMessage>();
        service.OnStateChanged += msg => { lock (broadcasts) broadcasts.Add(msg); };

        using var cts = new CancellationTokenSource();
        var connectTask = service.HandleRemoteAsync(
            "sess-rdp",
            new ComputerRemoteRequest
            {
                Action = "connect",
                Protocol = "rdp",
                Host = "10.0.0.42",
                Port = 3389,
                Username = "alice",
                Domain = "CORP"
            },
            linkService: null,
            policyService: null,
            cts.Token);

        for (var i = 0; i < 40; i++)
        {
            var snap = service.GetSnapshot(["sess-rdp"]);
            if (snap.Items.Any(item => item.SessionId == "sess-rdp" && item.ApprovalState == "pending")) break;
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        var approveReply = await service.SetSessionApprovalAsync(
            "sess-rdp",
            new ComputerApprovalRequest { Approved = true, RdpBridgePending = true },
            linkService: null,
            CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(approveReply.RemoteBridgeToken));
        // Token must never be leaked via state broadcasts
        lock (broadcasts)
        {
            Assert.All(broadcasts, b => Assert.Null(b.RemoteBridgeToken));
        }

        var validated = service.ValidateRdpBridgeToken("sess-rdp", approveReply.RemoteBridgeToken!);
        Assert.NotNull(validated);
        Assert.Equal("10.0.0.42", validated.Host);
        Assert.Equal(3389, validated.Port);
        Assert.Null(service.ValidateRdpBridgeToken("sess-rdp", "wrong-token"));
        Assert.Null(service.ValidateRdpBridgeToken("other-session", approveReply.RemoteBridgeToken!));

        service.KillSession("sess-rdp");
        await Assert.ThrowsAsync<ComputerUseAccessException>(() => connectTask);
    }
}
