using System.Buffers;
using System.Globalization;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>
/// Incremental H.264 Annex-B NAL unit parser that extracts SPS/PPS parameter sets,
/// derives the WebCodecs avc1 codec string, assembles single- and multi-slice access units,
/// detects mid-NAL truncation after optimistic idle flushes, and emits complete keyframe
/// (SPS+PPS+IDR) and delta-frame packets for low-latency WebSocket streaming.
/// </summary>
public sealed class AnnexBNalParser
{
    private const int MaxBufferedBytes = 2 * 1024 * 1024;
    private byte[] _buffer = [];
    private byte[]? _sps;
    private byte[]? _pps;
    private bool _emittedKeyframe;
    private bool _flushedSliceTail;
    private readonly ArrayBufferWriter<byte> _pendingPicture = new();
    private bool _hasPendingPicture;
    private bool _pendingIsKeyFrame;

    public string? CodecString { get; private set; }

    /// <summary>
    /// Set to true when an optimistic <see cref="Flush"/> emitted a slice that turned out to be
    /// truncated mid-NAL (the next chunk arrived without a start code). Delta frames are suppressed
    /// until a clean IDR keyframe restores decoder state, and callers should restart the stream
    /// to force an immediate IDR.
    /// </summary>
    public bool NeedsKeyframeResync { get; private set; }

    public readonly record struct FramePacket(bool IsKeyFrame, byte[] Payload);

    public IReadOnlyList<FramePacket> Push(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty) return [];

        if (_flushedSliceTail)
        {
            _flushedSliceTail = false;
            // If the previous idle Flush() cut a NAL unit in half, the continuation bytes arrive
            // without an Annex-B start code. Flag resync immediately so the caller forces a fresh
            // IDR instead of letting corrupted P-frames linger on top of a broken reference frame.
            if (GetStartCodeLength(chunk) == 0)
            {
                NeedsKeyframeResync = true;
                _emittedKeyframe = false;
                DiscardPendingPicture();
            }
        }

        var combined = new byte[_buffer.Length + chunk.Length];
        if (_buffer.Length > 0)
        {
            Buffer.BlockCopy(_buffer, 0, combined, 0, _buffer.Length);
        }
        chunk.CopyTo(combined.AsSpan(_buffer.Length));

        var startPositions = FindStartCodes(combined);
        if (startPositions.Count == 0)
        {
            // No start code anywhere yet: only keep bytes if the buffer already began with a
            // valid start code (continuation of an in-flight NAL); otherwise discard orphan bytes.
            _buffer = GetStartCodeLength(combined) > 0 && combined.Length <= MaxBufferedBytes
                ? combined
                : [];
            return [];
        }

        if (startPositions.Count == 1)
        {
            // Trim any leading orphan bytes before the single start code so Flush() always sees a
            // clean NAL boundary at offset 0.
            var singleStart = startPositions[0];
            var remaining = combined.Length - singleStart;
            _buffer = remaining > MaxBufferedBytes ? [] : combined.AsSpan(singleStart).ToArray();

            var earlyPackets = new List<FramePacket>();
            TryEmitPendingPictureFromTailHeader(_buffer, earlyPackets);
            return earlyPackets;
        }

        var packets = new List<FramePacket>();
        for (var i = 0; i < startPositions.Count - 1; i++)
        {
            var start = startPositions[i];
            var end = startPositions[i + 1];
            var nalWithStart = combined.AsSpan(start, end - start);
            ProcessNal(nalWithStart, packets);
        }

        var tailStart = startPositions[^1];
        _buffer = combined.AsSpan(tailStart).ToArray();
        TryEmitPendingPictureFromTailHeader(_buffer, packets);
        return packets;
    }

    /// <summary>
    /// Flushes the buffered tail NAL unit once the stream pauses between frames.
    /// Android's damage-driven screenrecord pauses after emitting each frame, so without
    /// flushing the tail NAL the latest frame (including the very first IDR) would stay
    /// trapped until the next screen change.
    /// </summary>
    public IReadOnlyList<FramePacket> Flush()
    {
        var packets = new List<FramePacket>(2);
        var flushedSlice = false;

        if (_buffer.Length >= 5 && GetStartCodeLength(_buffer) > 0)
        {
            var headerOffset = GetStartCodeLength(_buffer);
            var nalType = _buffer[headerOffset] & 0x1F;
            ProcessNal(_buffer, packets);
            if (nalType is 1 or 5)
            {
                flushedSlice = true;
            }
            if (packets.Count > 0 || _hasPendingPicture || CodecString is not null || nalType is 7 or 8 or 9 or 6)
            {
                _buffer = [];
            }
        }

        EmitPendingPicture(packets);
        if (flushedSlice && packets.Count > 0)
        {
            _flushedSliceTail = true;
        }
        return packets;
    }

    private void ProcessNal(ReadOnlySpan<byte> nalWithStart, List<FramePacket> output)
    {
        var headerOffset = GetStartCodeLength(nalWithStart);
        if (headerOffset <= 0 || headerOffset >= nalWithStart.Length) return;

        var nalType = nalWithStart[headerOffset] & 0x1F;
        switch (nalType)
        {
            case 7: // SPS
                EmitPendingPicture(output);
                _sps = nalWithStart.ToArray();
                if (headerOffset + 3 < nalWithStart.Length)
                {
                    var profile = nalWithStart[headerOffset + 1];
                    var compat = nalWithStart[headerOffset + 2];
                    var level = nalWithStart[headerOffset + 3];
                    CodecString = string.Create(CultureInfo.InvariantCulture, $"avc1.{profile:X2}{compat:X2}{level:X2}");
                }
                break;

            case 8: // PPS
                EmitPendingPicture(output);
                _pps = nalWithStart.ToArray();
                break;

            case 9: // AUD (Access Unit Delimiter)
                EmitPendingPicture(output);
                break;

            case 5: // IDR Keyframe slice
                if (_sps is null || _pps is null)
                {
                    break;
                }
                if (_hasPendingPicture && (!_pendingIsKeyFrame || IsFirstSliceOfPicture(nalWithStart, headerOffset)))
                {
                    EmitPendingPicture(output);
                }
                if (!_hasPendingPicture)
                {
                    _pendingPicture.Write(_sps);
                    _pendingPicture.Write(_pps);
                    _hasPendingPicture = true;
                    _pendingIsKeyFrame = true;
                }
                _pendingPicture.Write(nalWithStart);
                NeedsKeyframeResync = false;
                _emittedKeyframe = true;
                break;

            case 1: // Non-IDR Delta slice
                if (!_emittedKeyframe || NeedsKeyframeResync)
                {
                    break;
                }
                if (_hasPendingPicture && (_pendingIsKeyFrame || IsFirstSliceOfPicture(nalWithStart, headerOffset)))
                {
                    EmitPendingPicture(output);
                }
                if (!_hasPendingPicture)
                {
                    _hasPendingPicture = true;
                    _pendingIsKeyFrame = false;
                }
                _pendingPicture.Write(nalWithStart);
                break;
        }
    }

    private void TryEmitPendingPictureFromTailHeader(ReadOnlySpan<byte> tail, List<FramePacket> output)
    {
        if (!_hasPendingPicture) return;
        var headerOffset = GetStartCodeLength(tail);
        if (headerOffset <= 0 || headerOffset >= tail.Length) return;

        var nalType = tail[headerOffset] & 0x1F;
        if (nalType is 6 or 7 or 8 or 9)
        {
            EmitPendingPicture(output);
            return;
        }

        if (nalType is 1 or 5 && headerOffset + 1 < tail.Length)
        {
            var tailIsKey = nalType == 5;
            if (tailIsKey != _pendingIsKeyFrame || IsFirstSliceOfPicture(tail, headerOffset))
            {
                EmitPendingPicture(output);
            }
        }
    }

    private void EmitPendingPicture(List<FramePacket> output)
    {
        if (!_hasPendingPicture) return;
        if (_pendingPicture.WrittenCount > 0)
        {
            output.Add(new FramePacket(_pendingIsKeyFrame, _pendingPicture.WrittenSpan.ToArray()));
        }
        DiscardPendingPicture();
    }

    private void DiscardPendingPicture()
    {
        _pendingPicture.ResetWrittenCount();
        _hasPendingPicture = false;
        _pendingIsKeyFrame = false;
    }

    /// <summary>
    /// In an H.264 slice header, <c>first_mb_in_slice</c> is the first unsigned Exp-Golomb code
    /// immediately following the 1-byte NAL header. <c>ue(v) == 0</c> encodes as a single leading '1' bit.
    /// </summary>
    private static bool IsFirstSliceOfPicture(ReadOnlySpan<byte> nalWithStart, int headerOffset) =>
        headerOffset + 1 >= nalWithStart.Length || (nalWithStart[headerOffset + 1] & 0x80) != 0;

    private static List<int> FindStartCodes(byte[] data)
    {
        var positions = new List<int>();
        var len = data.Length;
        var i = 0;
        while (i <= len - 3)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    positions.Add(i);
                    i += 3;
                    continue;
                }
                if (i <= len - 4 && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    positions.Add(i);
                    i += 4;
                    continue;
                }
            }
            i++;
        }
        return positions;
    }

    private static int GetStartCodeLength(ReadOnlySpan<byte> nal)
    {
        if (nal.Length >= 4 && nal[0] == 0 && nal[1] == 0 && nal[2] == 0 && nal[3] == 1) return 4;
        if (nal.Length >= 3 && nal[0] == 0 && nal[1] == 0 && nal[2] == 1) return 3;
        return 0;
    }
}
