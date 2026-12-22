using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Threading.Channels;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.WebSockets;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class ConnectWebSocketRelayTests
{
    [Fact]
    public void TightJpegRequiresQualityAndStreamingRequiresBothControlExtensions()
    {
        byte[] tight = [0, 0, 0, 7];
        byte[] quality = [255, 255, 255, 230];
        byte[] continuous = [255, 255, 254, 199];
        byte[] fence = [255, 255, 254, 200];
        Assert.False(VncEncodings.Parse([.. tight, .. continuous, .. fence]).TightJpeg);
        Assert.False(VncEncodings.Parse([.. tight, .. quality, .. continuous]).Continuous);
        Assert.False(VncEncodings.Parse([.. tight, .. quality, .. fence]).Continuous);
        Assert.True(VncEncodings.Parse([.. tight, .. quality, .. continuous, .. fence]).Continuous);
    }

    [Fact]
    public async Task ContinuousVncPausesAfterThreeFramesAndAnAcknowledgementRestartsIt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var viewer = new FakeSocket();
        using var mac = new MacFrames();
        using var session = new MacVncSession(mac, viewer, new VncFramebuffer(2, 1, new VncViewport(2, 1)));
        viewer.EnqueueData([2], false);
        viewer.EnqueueData([0, 0, 4], false);
        viewer.EnqueueData([0, 0, 0, 7, 255, 255, 255, 230, 255, 255, 254, 199, 255, 255, 254, 200], true);
        viewer.EnqueueData([150], false);
        viewer.EnqueueData([1, 0, 0, 0, 0, 0, 2, 0, 1], true);
        var reader = session.ToServerAsync(ct);
        await mac.Started.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.Equal(new byte[] { 150 }, viewer.LastSentBytes);

        // The script ends after three local updates. No fourth request until
        // the viewer confirms that it processed the first BlockBefore fence.
        await Assert.ThrowsAsync<EndOfStreamException>(() => session.FromServerAsync(ct));
        Assert.Equal(3, mac.Requests);
        Assert.Equal(new byte[] { 248, 0, 0, 0, 128, 0, 0, 1, 4, 0, 0, 0, 3 }, viewer.LastSentBytes[^13..]);
        viewer.EnqueueData([248], false);
        viewer.EnqueueData([0, 0, 0, 0, 0, 0, 1, 4], false);
        viewer.EnqueueData([0, 0, 0, 1], true);
        viewer.EnqueueClose(WebSocketCloseStatus.NormalClosure);
        await Assert.ThrowsAsync<EndOfStreamException>(() => reader);
        Assert.Equal(4, mac.Requests);
    }

    private sealed class MacFrames() : MemoryStream(new byte[3 * 4]) // Three empty FramebufferUpdate messages.
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Requests { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.Span[0] == 3)
            {
                Requests++;
                Started.TrySetResult();
            }
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task ScaledVncRetainsNeighbouringSamplesAndMapsTheLastPixel()
    {
        var ct = TestContext.Current.CancellationToken;
        using var viewer = new FakeSocket();
        var output = new VncUpdateWriter(viewer);
        var screen = new VncFramebuffer(5, 3, new VncViewport(3, 2));
        byte[] full = [0, 0, 0, 0, 0, 5, 0, 3, 0, 0, 0, 0];
        using var first = new MemoryStream([0, 0, 1, .. full, .. Enumerable.Repeat((byte)40, 5 * 3 * 4)]);
        await screen.SendUpdateAsync(first, output, new(TightJpeg: true), false, ct);
        Assert.Empty(viewer.LastSentBytes);

        byte[] change = [0, 1, 0, 1, 0, 1, 0, 1, 0, 0, 0, 0];
        using var one = new MemoryStream([0, 0, 1, .. change, 200, 80, 0, 0]);
        await screen.SendUpdateAsync(one, output, new(TightJpeg: true), false, ct);
        await output.FlushAsync(ct);
        Assert.Equal(new byte[] { 0, 3, 0, 2 }, viewer.LastSentBytes[8..12]);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 1, 0, 1 }, viewer.LastSentBytes[^16..^8]);
        Assert.Equal(16 + 3 * 2 * 4 + 16 + 4, viewer.LastSentBytes.Length);
        Assert.Equal(new byte[] { 80, 50, 30, 255 }, viewer.LastSentBytes[^4..]);

        byte[] pointer = [0, 2, 0, 1];
        screen.TranslatePointer(pointer);
        Assert.Equal(new byte[] { 0, 4, 0, 2 }, pointer);
        byte[] request = new byte[8];
        screen.WriteRequestArea(request, [0, 1, 0, 1, 0, 2, 0, 1]);
        Assert.Equal(new byte[] { 0, 2, 0, 2, 0, 3, 0, 1 }, request);
    }

    [Fact]
    public async Task VncJoinsAdjacentTilesButKeepsDistantChangesSeparate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var viewer = new FakeSocket();
        var output = new VncUpdateWriter(viewer);
        var screen = new VncFramebuffer(8, 1, new VncViewport(8, 1));
        static byte[] Pixel(byte x) => [0, x, 0, 0, 0, 1, 0, 1, 0, 0, 0, 0, x, 64, 128, 0];
        using var adjacent = new MemoryStream([0, 0, 2, .. Pixel(0), .. Pixel(1)]);
        await screen.SendUpdateAsync(adjacent, output, new(), false, ct);
        await output.FlushAsync(ct);
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0, 0, 0, 0, 0, 2, 0, 1, 0, 0, 0, 0, 0, 64, 128, 0, 1, 64, 128, 0 },
            viewer.LastSentBytes);

        using var distant = new MemoryStream([0, 0, 2, .. Pixel(0), .. Pixel(7)]);
        await screen.SendUpdateAsync(distant, output, new(), false, ct);
        await output.FlushAsync(ct);
        Assert.Equal((byte[])[0, 0, 0, 2, .. Pixel(0), .. Pixel(7)], viewer.LastSentBytes);
    }

    [Theory]
    [InlineData(ConnectWebSocketRelay.DesktopWindow)]
    [InlineData(ConnectWebSocketRelay.MacVncWindow)]
    public async Task DesktopWindowResumesInOrderAndCloseUnblocksAStalledSender(int window)
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = new FakeSocket();
        for (var index = 0; index < window + 2; index++)
            socket.EnqueueData([(byte)index], end: true);

        var messages = new ConcurrentQueue<ConnectEnvelope>();
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var relay = new ConnectWebSocketRelay(socket, "desktop", (message, _) =>
        {
            messages.Enqueue(message);
            if (messages.Count == window + 1) resumed.TrySetResult();
            return Task.CompletedTask;
        }, maximumBody: 1024, desktopWindow: window);

        // All reads are already available. Only the negotiated window can stop the loop.
        relay.ReceiveTask = relay.ReceiveAsync(ct);
        Assert.Equal(window, messages.Count);
        await relay.DispatchAsync(new ConnectEnvelope { Type = "ws-ack", Id = "desktop" }, ct);
        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        await relay.DispatchAsync(new ConnectEnvelope { Type = "ws-close", Id = "desktop" }, ct);
        await relay.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var data = messages.Where(message => message.Type == "ws-data")
            .Select(message => Convert.FromBase64String(message.Data!)[0]);
        Assert.Equal(Enumerable.Range(0, window + 1).Select(i => (byte)i), data);
        Assert.Equal(1000, Assert.Single(messages, message => message.Type == "ws-close").Code);
    }

    [Theory]
    [InlineData("/ws/desktop?protocol=rdp")]
    [InlineData("/ws/desktop?protocol=vnc")]
    [InlineData("/ws/desktop?protocol=vnc&viewWidth=800&viewHeight=600")]
    public async Task DesktopViewerKeepsAScreenUpdateThatArrivesFasterThanTheBrowserReads(string path)
    {
        var ct = TestContext.Current.CancellationToken;
        var acknowledged = 0;
        Func<string, CancellationToken, Task> acknowledge = (_, _) =>
        {
            acknowledged++;
            return Task.CompletedTask;
        };
        await using var viewer = new ConnectOutgoingWebSocket("desktop", (_, _, _, _) => Task.CompletedTask,
            (_, _, _) => Task.CompletedTask, boundedStream: true,
            sendAck: ConnectOutgoingTunnel.UsesDesktopFlowControl(path) ? acknowledge : null);
        viewer.MarkOpened(null, desktopFlowControl: true);

        for (var index = 0; index < 100; index++)
        {
            var chunk = new byte[ConnectWebSocketRelay.DesktopChunkSize];
            chunk[0] = (byte)index;
            viewer.PushMessage(chunk, true);
        }
        for (var index = 0; index < 100; index++)
        {
            var message = await viewer.Incoming.ReadAsync(ct);
            Assert.Equal((byte)index, message.Payload[0]);
            await viewer.AcknowledgeAsync(ct);
        }
        Assert.Equal(100, acknowledged);
    }

    [Fact]
    public async Task BrowserCloseReceivesOneNormalAcknowledgementEvenWhenAbortWakesReceiver()
    {
        using var socket = new FakeSocket();
        var messages = new ConcurrentQueue<ConnectEnvelope>();
        await using var relay = Create(socket, messages);
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.DispatchAsync(new ConnectEnvelope { Type = "ws-close", Id = "socket" }, TestContext.Current.CancellationToken);
        await relay.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        var close = Assert.Single(messages);
        Assert.Equal("ws-close", close.Type);
        Assert.Equal(1000, close.Code);
        Assert.True(socket.Disposed);
    }

    [Theory]
    [InlineData(1000, 1000)]
    [InlineData(1005, 1006)]
    [InlineData(4001, 4001)]
    public async Task LocalCloseReportsOneSafeTerminalCode(int actual, int expected)
    {
        using var socket = new FakeSocket();
        socket.EnqueueClose((WebSocketCloseStatus)actual);
        var messages = new ConcurrentQueue<ConnectEnvelope>();
        await using var relay = Create(socket, messages);
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.ReceiveTask;
        Assert.Equal(expected, Assert.Single(messages).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedLocalFailureClosesBrowserInsteadOfLeavingItOpen(bool ioFailure)
    {
        using var socket = new FakeSocket();
        socket.EnqueueFailure(ioFailure ? new IOException("fixture") : new WebSocketException("fixture"));
        var messages = new ConcurrentQueue<ConnectEnvelope>();
        await using var relay = Create(socket, messages);
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.ReceiveTask;
        var close = Assert.Single(messages);
        Assert.Equal("ws-close", close.Type);
        Assert.Equal(1006, close.Code);
        Assert.DoesNotContain("fixture", close.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DesktopReaderReassemblesFragmentsAndAcceptsAnEmptyFinalFragmentAtTheLimit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = new FakeSocket();
        socket.EnqueueData([1, 2], end: false);
        socket.EnqueueData([3, 4], end: false);
        socket.EnqueueData([5, 6], end: false);
        socket.EnqueueData([], end: true);
        socket.EnqueueData([7], end: true);
        socket.EnqueueData([8, 9], end: false);
        socket.EnqueueClose(WebSocketCloseStatus.NormalClosure);

        var buffer = new byte[4];
        var (type, full) = await WebSocketMessageReader.ReadAsync(socket, buffer, 6, ct);
        Assert.Equal(WebSocketMessageType.Binary, type);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, full.ToArray());
        var (_, next) = await WebSocketMessageReader.ReadAsync(socket, buffer, 6, ct);
        Assert.Equal(new byte[] { 7 }, next.ToArray());
        var (close, incomplete) = await WebSocketMessageReader.ReadAsync(socket, buffer, 6, ct);
        Assert.Equal(WebSocketMessageType.Close, close);
        Assert.True(incomplete.IsEmpty);
    }

    [Fact]
    public async Task MacVncReprobesLargeMessagesAndStillCompressesSmallFlatUpdatesDuringBackoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var socket = new FakeSocket();
        var noise = new byte[32 * 1024];
        new Random(42).NextBytes(noise);
        var flat = new byte[noise.Length];
        socket.EnqueueData(noise, end: true);
        socket.EnqueueData(flat, end: true);
        socket.EnqueueData(new byte[4096], end: true);
        for (var i = 0; i < 20; i++) socket.EnqueueData(flat, end: true);
        socket.EnqueueClose(WebSocketCloseStatus.NormalClosure);

        var compressed = new List<bool>();
        await using var relay = new ConnectWebSocketRelay(socket, "desktop", (_, _) => Task.CompletedTask,
            maximumBody: noise.Length, gzipOutbound: true, adaptiveGzip: true, sendBinary: (meta, data, _) =>
            {
                var index = compressed.Count;
                compressed.Add(meta.BodyEncoding == "gzip");
                if (meta.BodyEncoding is null) Assert.True(data.Span.SequenceEqual(index == 0 ? noise : flat));
                return Task.CompletedTask;
            });
        await relay.ReceiveAsync(ct);
        Assert.Equal(23, compressed.Count);
        Assert.False(compressed[0]);
        Assert.False(compressed[1]);
        Assert.True(compressed[2]);
        Assert.True(compressed[^1]);
    }

    [Fact]
    public async Task OversizedFragmentedLocalMessageClosesWith1009WithoutLeakingPartialData()
    {
        using var socket = new FakeSocket();
        socket.EnqueueData(new byte[800], end: false);
        socket.EnqueueData(new byte[800], end: true);
        var messages = new ConcurrentQueue<ConnectEnvelope>();
        await using var relay = Create(socket, messages);
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.ReceiveTask;
        var close = Assert.Single(messages);
        Assert.Equal("ws-close", close.Type);
        Assert.Equal(1009, close.Code);
    }

    [Fact]
    public async Task LocalSendFailureAlsoClosesBrowserExactlyOnce()
    {
        using var socket = new FakeSocket { FailSend = true };
        var messages = new ConcurrentQueue<ConnectEnvelope>();
        await using var relay = Create(socket, messages);
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.DispatchAsync(new ConnectEnvelope
        {
            Type = "ws-data", Id = "socket", Data = Convert.ToBase64String([1, 2, 3]), Binary = true
        }, TestContext.Current.CancellationToken);
        await relay.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(1006, Assert.Single(messages).Code);
    }

    [Fact]
    public async Task StalledCloseNotificationIsBoundedAndNeverRetried()
    {
        using var socket = new FakeSocket();
        socket.EnqueueClose(WebSocketCloseStatus.NormalClosure);
        var attempts = 0;
        await using var relay = new ConnectWebSocketRelay(socket, "socket", async (_, ct) =>
        {
            Interlocked.Increment(ref attempts);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        }, maximumBody: 1024);
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, attempts);
        Assert.True(socket.Disposed);
    }

    [Fact]
    public async Task GzipNegotiatedRelayCompressesOutboundAndDecompressesInbound()
    {
        using var socket = new FakeSocket();
        var repeated = System.Text.Encoding.UTF8.GetBytes(new string('A', 2048));
        socket.EnqueueData(repeated, end: true);
        socket.EnqueueClose(WebSocketCloseStatus.NormalClosure);
        var messages = new ConcurrentQueue<ConnectEnvelope>();
        await using var relay = new ConnectWebSocketRelay(
            socket,
            "socket",
            (message, _) => { messages.Enqueue(message); return Task.CompletedTask; },
            maximumBody: 8192,
            gzipOutbound: true);
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var dataEnvelope = Assert.Single(messages, static m => m.Type == "ws-data");
        Assert.Equal("gzip", dataEnvelope.BodyEncoding);
        var compressedBytes = Convert.FromBase64String(dataEnvelope.Data!);
        Assert.True(compressedBytes.Length < repeated.Length / 4, $"Expected strong gzip compression, got {compressedBytes.Length} bytes");

        using var targetSocket = new FakeSocket();
        var outbound = new ConcurrentQueue<ConnectEnvelope>();
        await using var inboundRelay = new ConnectWebSocketRelay(
            targetSocket,
            "socket",
            (message, _) => { outbound.Enqueue(message); return Task.CompletedTask; },
            maximumBody: 8192);
        await inboundRelay.DispatchAsync(dataEnvelope, TestContext.Current.CancellationToken);
        Assert.Equal(repeated, targetSocket.LastSentBytes);
    }

    [Fact]
    public async Task BinaryModeRelaySendsRawCompressedBytesAndDispatchesRawInboundBytes()
    {
        using var socket = new FakeSocket();
        var repeated = System.Text.Encoding.UTF8.GetBytes(new string('B', 2048));
        socket.EnqueueData(repeated, end: true);
        socket.EnqueueClose(WebSocketCloseStatus.NormalClosure);
        var jsonMessages = new ConcurrentQueue<ConnectEnvelope>();
        var binaryMessages = new ConcurrentQueue<(ConnectEnvelope Meta, byte[] Payload)>();
        await using var relay = new ConnectWebSocketRelay(
            socket,
            "socket",
            (message, _) => { jsonMessages.Enqueue(message); return Task.CompletedTask; },
            maximumBody: 8192,
            gzipOutbound: true,
            sendBinary: (meta, payload, _) => { binaryMessages.Enqueue((meta, payload.ToArray())); return Task.CompletedTask; });
        relay.ReceiveTask = relay.ReceiveAsync(TestContext.Current.CancellationToken);
        await relay.ReceiveTask.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var (meta, payload) = Assert.Single(binaryMessages);
        Assert.Equal("ws-data", meta.Type);
        Assert.Null(meta.Data);
        Assert.Equal("gzip", meta.BodyEncoding);
        Assert.True(payload.Length < repeated.Length / 4);

        using var targetSocket = new FakeSocket();
        await using var inboundRelay = new ConnectWebSocketRelay(
            targetSocket,
            "socket",
            (_, _) => Task.CompletedTask,
            maximumBody: 8192);
        await inboundRelay.DispatchAsync(meta, TestContext.Current.CancellationToken, payload);
        Assert.Equal(repeated, targetSocket.LastSentBytes);
    }

    private static ConnectWebSocketRelay Create(FakeSocket socket, ConcurrentQueue<ConnectEnvelope> messages) =>
        new(socket, "socket", (message, _) => { messages.Enqueue(message); return Task.CompletedTask; }, maximumBody: 1024);

    private sealed class FakeSocket : WebSocket
    {
        private readonly Channel<Step> _steps = Channel.CreateUnbounded<Step>();
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        public bool Disposed { get; private set; }
        public bool FailSend { get; init; }
        public byte[] LastSentBytes { get; private set; } = [];
        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => new('x', 500);
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public void EnqueueClose(WebSocketCloseStatus status)
        {
            _closeStatus = status;
            _steps.Writer.TryWrite(new Step([], WebSocketMessageType.Close, true));
        }
        public void EnqueueData(byte[] data, bool end) => _steps.Writer.TryWrite(new Step(data, WebSocketMessageType.Binary, end));
        public void EnqueueFailure(Exception error) => _steps.Writer.TryWrite(new Step([], WebSocketMessageType.Binary, true, error));
        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            EnqueueFailure(new WebSocketException("aborted"));
        }
        public override void Dispose() { Disposed = true; _state = WebSocketState.Closed; }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken)
        {
            var result = await ReceiveAsync(buffer.AsMemory(), cancellationToken);
            return new WebSocketReceiveResult(result.Count, result.MessageType, result.EndOfMessage);
        }
        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            var step = await _steps.Reader.ReadAsync(cancellationToken);
            if (step.Error is not null) throw step.Error;
            step.Data.CopyTo(buffer);
            if (step.Type == WebSocketMessageType.Close) _state = WebSocketState.CloseReceived;
            return new ValueWebSocketReceiveResult(step.Data.Length, step.Type, step.End);
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            if (FailSend) return Task.FromException(new WebSocketException("fixture send failure"));
            LastSentBytes = buffer.ToArray();
            return Task.CompletedTask;
        }
        private sealed record Step(byte[] Data, WebSocketMessageType Type, bool End, Exception? Error = null);
    }
}
