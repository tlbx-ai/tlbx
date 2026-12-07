using System.Globalization;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>
/// Incremental H.264 Annex-B NAL unit parser that extracts SPS/PPS parameter sets,
/// derives the WebCodecs avc1 codec string, and emits complete keyframe (SPS+PPS+IDR)
/// and delta-frame access units for low-latency WebSocket streaming.
/// </summary>
public sealed class AnnexBNalParser
{
    private byte[] _buffer = [];
    private byte[]? _sps;
    private byte[]? _pps;
    private bool _emittedKeyframe;

    public string? CodecString { get; private set; }

    public readonly record struct FramePacket(bool IsKeyFrame, byte[] Payload);

    public IReadOnlyList<FramePacket> Push(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty) return [];

        var combined = new byte[_buffer.Length + chunk.Length];
        Buffer.BlockCopy(_buffer, 0, combined, 0, _buffer.Length);
        chunk.CopyTo(combined.AsSpan(_buffer.Length));

        var startPositions = FindStartCodes(combined);
        if (startPositions.Count < 2)
        {
            // Keep at most 2 MB buffered if no start codes arrive.
            _buffer = combined.Length > 2 * 1024 * 1024 ? [] : combined;
            return [];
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
        if (_buffer.Length < 5)
        {
            return [];
        }

        var packets = new List<FramePacket>(1);
        ProcessNal(_buffer, packets);
        if (packets.Count > 0 || CodecString is not null)
        {
            _buffer = [];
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
                _pps = nalWithStart.ToArray();
                break;

            case 5: // IDR Keyframe
                if (_sps is not null && _pps is not null)
                {
                    var frame = new byte[_sps.Length + _pps.Length + nalWithStart.Length];
                    Buffer.BlockCopy(_sps, 0, frame, 0, _sps.Length);
                    Buffer.BlockCopy(_pps, 0, frame, _sps.Length, _pps.Length);
                    nalWithStart.CopyTo(frame.AsSpan(_sps.Length + _pps.Length));
                    _emittedKeyframe = true;
                    output.Add(new FramePacket(true, frame));
                }
                break;

            case 1: // Non-IDR Delta frame
                if (_emittedKeyframe)
                {
                    output.Add(new FramePacket(false, nalWithStart.ToArray()));
                }
                break;
        }
    }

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
