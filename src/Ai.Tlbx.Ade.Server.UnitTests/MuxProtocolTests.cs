using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Services.WebSockets;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public class MuxProtocolTests
{
    [Theory]
    [InlineData(MuxProtocol.TypeUserInput, true, true)]
    [InlineData(MuxProtocol.TypeBufferedUserInput, true, true)]
    [InlineData(MuxProtocol.TypeTerminalInput, true, false)]
    [InlineData(MuxProtocol.TypeResize, false, false)]
    public void BufferedUserInputRemainsUserBytesRatherThanTerminalReplies(byte type, bool input, bool user)
    {
        Assert.Equal(input, MuxProtocol.IsInput(type));
        Assert.Equal(user, MuxProtocol.IsUserInput(type));
    }

    [Fact]
    public void CreateOutputFrame_RoundTrip_ParsesCorrectly()
    {
        var sessionId = "abc12345";
        var cols = 120;
        var rows = 40;
        var data = Encoding.UTF8.GetBytes("Hello, World!");
        const ulong sequenceEnd = 4096;

        var frame = MuxProtocol.CreateOutputFrame(sessionId, sequenceEnd, cols, rows, data);

        Assert.True(MuxProtocol.TryParseFrame(frame, out var type, out var parsedSessionId, out var payload));
        Assert.Equal(MuxProtocol.TypeTerminalOutput, type);
        Assert.Equal(sessionId, parsedSessionId);

        Assert.Equal(sequenceEnd, MuxProtocol.ParseOutputSequenceEnd(payload));
        var (parsedCols, parsedRows) = MuxProtocol.ParseOutputDimensions(payload);
        Assert.Equal(cols, parsedCols);
        Assert.Equal(rows, parsedRows);

        var outputData = MuxProtocol.GetOutputData(payload);
        Assert.Equal(data, outputData.ToArray());
    }

    [Fact]
    public void CreateCompressedOutputFrame_Decompresses_ToOriginalData()
    {
        var sessionId = "xyz98765";
        var cols = 80;
        var rows = 24;
        var originalData = Encoding.UTF8.GetBytes(new string('A', 10000));
        const ulong sequenceEnd = 8192;

        var frame = new byte[MuxProtocol.CompressedOutputHeaderSize + originalData.Length + 100];
        var frameLength = MuxProtocol.WriteCompressedOutputFrameInto(
            sessionId,
            sequenceEnd,
            cols,
            rows,
            originalData,
            frame);

        Assert.Equal(MuxProtocol.TypeCompressedOutput, frame[0]);
        Assert.Equal(sessionId, Encoding.ASCII.GetString(frame, 1, 8));

        var parsedSequence = BitConverter.ToUInt64(frame, 9);
        var parsedCols = BitConverter.ToUInt16(frame, 17);
        var parsedRows = BitConverter.ToUInt16(frame, 19);
        Assert.Equal(sequenceEnd, parsedSequence);
        Assert.Equal(cols, parsedCols);
        Assert.Equal(rows, parsedRows);

        var uncompressedLen = BitConverter.ToInt32(frame, 21);
        Assert.Equal(originalData.Length, uncompressedLen);

        using var compressedStream = new MemoryStream(frame, MuxProtocol.CompressedOutputHeaderSize, frameLength - MuxProtocol.CompressedOutputHeaderSize);
        using var gzip = new GZipStream(compressedStream, CompressionMode.Decompress);
        using var resultStream = new MemoryStream();
        gzip.CopyTo(resultStream);

        Assert.Equal(originalData, resultStream.ToArray());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(8192)]
    [InlineData(65536)]
    [InlineData(MuxProtocol.CompressionChunkSize)]
    public void CompressedReplay_IncompressibleData_FitsDeclaredBoundAndRoundTrips(int length)
    {
        var original = new byte[length];
        new Random(42).NextBytes(original);
        var frame = new byte[MuxProtocol.GetMaxCompressedOutputFrameSize(length)];
        var written = MuxProtocol.WriteCompressedOutputFrameInto("abc12345", (ulong)length, 120, 40, original, frame);
        Assert.InRange(written, MuxProtocol.CompressedOutputHeaderSize, frame.Length);
        Assert.Equal(length, BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(21, 4)));
        using var input = new MemoryStream(frame, MuxProtocol.CompressedOutputHeaderSize, written - MuxProtocol.CompressedOutputHeaderSize);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var decoded = new MemoryStream();
        gzip.CopyTo(decoded);
        Assert.Equal(original, decoded.ToArray());
    }

    [Fact]
    public void TryParseFrame_TruncatedData_ReturnsFalse()
    {
        var tooShort = new byte[MuxProtocol.HeaderSize - 1];

        var result = MuxProtocol.TryParseFrame(tooShort, out _, out _, out _);

        Assert.False(result);
    }

    [Fact]
    public void TryParseFrame_ExactHeaderSize_Succeeds()
    {
        var frame = new byte[MuxProtocol.HeaderSize];
        frame[0] = MuxProtocol.TypeResync;
        Encoding.ASCII.GetBytes("session1").CopyTo(frame, 1);

        var result = MuxProtocol.TryParseFrame(frame, out var type, out var sessionId, out var payload);

        Assert.True(result);
        Assert.Equal(MuxProtocol.TypeResync, type);
        Assert.Equal("session1", sessionId);
        Assert.Empty(payload.ToArray());
    }

    [Fact]
    public void TryParseFrame_WithPayload_ExtractsCorrectly()
    {
        var payloadData = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var frame = new byte[MuxProtocol.HeaderSize + payloadData.Length];
        frame[0] = MuxProtocol.TypeTerminalInput;
        Encoding.ASCII.GetBytes("inputsid").CopyTo(frame, 1);
        payloadData.CopyTo(frame, MuxProtocol.HeaderSize);

        var result = MuxProtocol.TryParseFrame(frame, out var type, out var sessionId, out var payload);

        Assert.True(result);
        Assert.Equal(MuxProtocol.TypeTerminalInput, type);
        Assert.Equal("inputsid", sessionId);
        Assert.Equal(payloadData, payload.ToArray());
    }

    [Fact]
    public void ParseResizePayload_ExtractsDimensions()
    {
        var payload = MuxProtocol.CreateResizePayload(132, 50);

        var (cols, rows) = MuxProtocol.ParseResizePayload(payload);

        Assert.Equal(132, cols);
        Assert.Equal(50, rows);
    }

    [Fact]
    public void ParseResizePayload_TooShort_ReturnsDefaults()
    {
        var tooShort = new byte[3];

        var (cols, rows) = MuxProtocol.ParseResizePayload(tooShort);

        Assert.Equal(80, cols);
        Assert.Equal(24, rows);
    }

    [Fact]
    public void ParseOutputDimensions_TooShort_ReturnsZeros()
    {
        var tooShort = new byte[3];

        var (cols, rows) = MuxProtocol.ParseOutputDimensions(tooShort);

        Assert.Equal(0, cols);
        Assert.Equal(0, rows);
    }

    [Fact]
    public void CreateStateFrame_Created_HasCorrectFormat()
    {
        var sessionId = "stateid1";

        var frame = MuxProtocol.CreateStateFrame(sessionId, created: true);

        Assert.Equal(MuxProtocol.HeaderSize + 1, frame.Length);
        Assert.Equal(MuxProtocol.TypeSessionState, frame[0]);
        Assert.Equal(sessionId, Encoding.ASCII.GetString(frame, 1, 8));
        Assert.Equal(1, frame[MuxProtocol.HeaderSize]);
    }

    [Fact]
    public void CreateStateFrame_Destroyed_HasCorrectFormat()
    {
        var sessionId = "stateid2";

        var frame = MuxProtocol.CreateStateFrame(sessionId, created: false);

        Assert.Equal(0, frame[MuxProtocol.HeaderSize]);
    }

    [Fact]
    public void WriteSessionId_ShortId_PadsWithZeros()
    {
        var shortId = "abc";
        var data = Encoding.UTF8.GetBytes("test");

        var frame = MuxProtocol.CreateOutputFrame(shortId, 1, 80, 24, data);

        var result = MuxProtocol.TryParseFrame(frame, out _, out var parsedId, out _);
        Assert.True(result);
        Assert.StartsWith("abc", parsedId, StringComparison.Ordinal);
        Assert.Equal(8, parsedId.Length);
    }

    [Fact]
    public void WriteSessionId_LongId_Truncates()
    {
        var longId = "abcdefghijklmnop";
        var data = Encoding.UTF8.GetBytes("test");

        var frame = MuxProtocol.CreateOutputFrame(longId, 1, 80, 24, data);

        var result = MuxProtocol.TryParseFrame(frame, out _, out var parsedId, out _);
        Assert.True(result);
        Assert.Equal("abcdefgh", parsedId);
    }

    [Fact]
    public void CreateDataLossFrame_RoundTrips_ReasonAndDroppedBytes()
    {
        var frame = MuxProtocol.CreateDataLossFrame(
            "session1",
            1234,
            TerminalReplayReason.MuxOverflow,
            100,
            1334);

        Assert.True(MuxProtocol.TryParseFrame(frame, out var type, out var sessionId, out var payload));
        Assert.Equal(MuxProtocol.TypeDataLoss, type);
        Assert.Equal("session1", sessionId);

        var (reason, droppedBytes) = MuxProtocol.ParseDataLossPayload(payload);
        Assert.Equal(TerminalReplayReason.MuxOverflow, reason);
        Assert.Equal(1234, droppedBytes);
        var details = MuxProtocol.ParseDataLossDetails(payload);
        Assert.Equal(100UL, details.MissingSequenceStart);
        Assert.Equal(1334UL, details.MissingSequenceEndExclusive);
    }

    [Fact]
    public void RecoveryFrames_RoundTrip_TransactionBoundaries()
    {
        var beginFrame = MuxProtocol.CreateRecoveryBeginFrame(
            "session1",
            generation: 42,
            resetTerminal: true,
            TerminalReplayReason.IpcSequenceGap,
            sequenceStart: 100,
            sourceSequenceEndExclusive: 150,
            alternateScreenMode: 1049,
            inputModes: 0x8194);
        Assert.True(MuxProtocol.TryParseFrame(beginFrame, out var beginType, out var sessionId, out var beginPayload));
        Assert.Equal(MuxProtocol.TypeRecoveryBegin, beginType);
        Assert.Equal("session1", sessionId);
        Assert.Equal(
            new MuxRecoveryBegin(42, true, TerminalReplayReason.IpcSequenceGap, 100, 150, 1049, 0x8194),
            MuxProtocol.ParseRecoveryBeginPayload(beginPayload));
        Assert.Equal(
            new MuxRecoveryBegin(42, true, TerminalReplayReason.IpcSequenceGap, 100, 150, 1049),
            MuxProtocol.ParseRecoveryBeginPayload(beginPayload[..24]));
        Assert.Equal(
            new MuxRecoveryBegin(42, true, TerminalReplayReason.IpcSequenceGap, 100, 150, 0),
            MuxProtocol.ParseRecoveryBeginPayload(beginPayload[..22]));

        var endFrame = MuxProtocol.CreateRecoveryEndFrame("session1", 42, 150, 50);
        Assert.True(MuxProtocol.TryParseFrame(endFrame, out var endType, out _, out var endPayload));
        Assert.Equal(MuxProtocol.TypeRecoveryEnd, endType);
        Assert.Equal(new MuxRecoveryEnd(42, 150, 50), MuxProtocol.ParseRecoveryEndPayload(endPayload));
    }

    [Fact]
    public void CreateBufferRequestFrame_RoundTrips_QuickResumeMode()
    {
        var frame = MuxProtocol.CreateBufferRequestFrame(
            "session1",
            quickResume: true,
            replayRows: 42,
            sinceSequence: 123456789UL);

        Assert.True(MuxProtocol.TryParseFrame(frame, out var type, out var sessionId, out var payload));
        Assert.Equal(MuxProtocol.TypeBufferRequest, type);
        Assert.Equal("session1", sessionId);
        Assert.True(MuxProtocol.ParseBufferRequestQuickResume(payload));

        var options = MuxProtocol.ParseBufferRequestOptions(payload);
        Assert.True(options.QuickResume);
        Assert.Equal(42, options.ReplayRows);
        Assert.Equal(123456789UL, options.SinceSequence);
    }

    [Fact]
    public void ParseBufferRequestOptions_AcceptsLegacyOneBytePayload()
    {
        Span<byte> payload = [MuxProtocol.BufferRequestModeFullReplay];

        var options = MuxProtocol.ParseBufferRequestOptions(payload);

        Assert.False(options.QuickResume);
        Assert.Null(options.ReplayRows);
        Assert.Null(options.SinceSequence);
    }

    [Fact]
    public void CreateVisibleSessionsHintFrame_RoundTrips_SessionIds()
    {
        var frame = MuxProtocol.CreateVisibleSessionsHintFrame(["sess0001", "sess0002"]);

        Assert.True(MuxProtocol.TryParseFrame(frame, out var type, out _, out var payload));
        Assert.Equal(MuxProtocol.TypeVisibleSessionsHint, type);

        var sessionIds = MuxProtocol.ParseVisibleSessionsHintPayload(payload);
        Assert.Equal(2, sessionIds.Count);
        Assert.Contains("sess0001", sessionIds);
        Assert.Contains("sess0002", sessionIds);
    }

    [Fact]
    public void CreateBackgroundSessionsHintFrame_RoundTrips_SessionIds()
    {
        var frame = MuxProtocol.CreateBackgroundSessionsHintFrame(["sess0003", "sess0004"]);

        Assert.True(MuxProtocol.TryParseFrame(frame, out var type, out _, out var payload));
        Assert.Equal(MuxProtocol.TypeBackgroundSessionsHint, type);

        var sessionIds = MuxProtocol.ParseBackgroundSessionsHintPayload(payload);
        Assert.Equal(2, sessionIds.Count);
        Assert.Contains("sess0003", sessionIds);
        Assert.Contains("sess0004", sessionIds);
    }

    [Fact]
    public void InputTraceMarker_RoundTrips_TraceId()
    {
        Span<byte> payload = stackalloc byte[MuxProtocol.InputTraceMarkerPayloadSize];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, 42);

        Assert.True(MuxProtocol.TryParseInputTraceMarker(payload, out var traceId));
        Assert.Equal(42U, traceId);
    }

    [Fact]
    public void CreateInputTraceResultFrame_RoundTrips_FixedPayload()
    {
        var result = new MuxInputTraceResult(
            7,
            123UL,
            1,
            2,
            3,
            4,
            5,
            6,
            7,
            8,
            9,
            10,
            11,
            12,
            13,
            14);

        var frame = MuxProtocol.CreateInputTraceResultFrame("session1", result);

        Assert.True(MuxProtocol.TryParseFrame(frame, out var type, out var sessionId, out var payload));
        Assert.Equal(MuxProtocol.TypeInputTraceResult, type);
        Assert.Equal("session1", sessionId);
        Assert.Equal(MuxProtocol.InputTraceResultPayloadSize, payload.Length);
        Assert.Equal(7U, BinaryPrimitives.ReadUInt32LittleEndian(payload[..4]));
        Assert.Equal(123UL, BinaryPrimitives.ReadUInt64LittleEndian(payload.Slice(4, 8)));
        Assert.Equal(14, BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(64, 4)));
    }

}
