using System.Buffers.Text;
using System.Runtime.InteropServices;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

/// <summary>
/// Prevents stale, replayed, duplicate, or ConPTY-corrupted browser replies to
/// terminal queries (CPR, DECRQM/DECRPM, Kitty keyboard protocol) from leaking
/// into running TUIs as bogus keystrokes (e.g. F3 on CPR or "[2004;1$y[9001;0$y"
/// on Windows ConPTY DECRPM).
/// Only terminal-generated responses (userInput == false) enter this filter;
/// real keyboard and paste input bypasses it completely.
/// </summary>
internal sealed class TerminalCursorQueryGuard(TimeProvider? timeProvider = null, bool? suppressConPtyBrokenReplies = null)
{
    private const int MaximumCsiBytes = 32;
    private const int MaximumTrackedDecrpmQueries = 64;
    private static readonly TimeSpan MaximumResponseAge = TimeSpan.FromSeconds(1);

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    private readonly bool _suppressConPtyBrokenReplies = suppressConPtyBrokenReplies ?? OperatingSystem.IsWindows();
    private readonly Lock _gate = new();
    private readonly List<byte> _csi = new(16);
    private readonly Dictionary<(bool Private, int Mode), long> _pendingDecrpm = [];
    private long? _pendingCursor;
    private bool _privateCursorQuery;
    private long? _pendingKittyKeyboard;

    public void ObservePtyOutput(ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            foreach (var value in data)
            {
                if (value == 0x1b)
                {
                    _csi.Clear();
                    _csi.Add(value);
                    continue;
                }

                if (_csi.Count == 0) continue;

                if (_csi.Count == 1)
                {
                    if (value == (byte)'[')
                    {
                        _csi.Add(value);
                    }
                    else
                    {
                        _csi.Clear();
                    }

                    continue;
                }

                _csi.Add(value);
                if (value is >= 0x40 and <= 0x7e)
                {
                    RecordCsiQuery(CollectionsMarshal.AsSpan(_csi));
                    _csi.Clear();
                    continue;
                }

                if (_csi.Count >= MaximumCsiBytes || value < 0x20 || value > 0x3f)
                {
                    _csi.Clear();
                }
            }
        }
    }

    public byte[]? FilterResponse(ReadOnlySpan<byte> data)
    {
        List<byte>? filtered = null;
        var copied = 0;
        lock (_gate)
        {
            for (var offset = 0; offset < data.Length; offset++)
            {
                if (!TryMatchGuardedResponse(data[offset..], out var length, out var allow))
                {
                    continue;
                }

                if (!allow)
                {
                    filtered ??= new List<byte>(data.Length);
                    filtered.AddRange(data[copied..offset].ToArray());
                    copied = offset + length;
                }

                offset += length - 1;
            }
        }

        if (filtered is null) return null;
        filtered.AddRange(data[copied..].ToArray());
        return filtered.ToArray();
    }

    private void RecordCsiQuery(ReadOnlySpan<byte> csi)
    {
        if (csi.SequenceEqual("\u001b[6n"u8) || csi.SequenceEqual("\u001b[?6n"u8))
        {
            _pendingCursor = _time.GetTimestamp();
            _privateCursorQuery = csi.Length == 5;
            return;
        }

        if (csi.SequenceEqual("\u001b[?u"u8))
        {
            _pendingKittyKeyboard = _time.GetTimestamp();
            return;
        }

        if (TryParseDecrqmQuery(csi, out var privateMode, out var mode))
        {
            if (_pendingDecrpm.Count >= MaximumTrackedDecrpmQueries)
            {
                _pendingDecrpm.Clear();
            }

            _pendingDecrpm[(privateMode, mode)] = _time.GetTimestamp();
        }
    }

    private bool TryMatchGuardedResponse(ReadOnlySpan<byte> data, out int length, out bool allow)
    {
        length = CursorReportLength(data, out var privateReport);
        if (length > 0)
        {
            allow = _pendingCursor is { } timestamp &&
                    privateReport == _privateCursorQuery &&
                    _time.GetElapsedTime(timestamp) <= MaximumResponseAge;
            if (privateReport == _privateCursorQuery) _pendingCursor = null;
            return true;
        }

        length = DecrpmReportLength(data, out var privateMode, out var mode);
        if (length > 0)
        {
            if (_suppressConPtyBrokenReplies)
            {
                _pendingDecrpm.Remove((privateMode, mode));
                allow = false;
                return true;
            }

            allow = _pendingDecrpm.Remove((privateMode, mode), out var timestamp) &&
                    _time.GetElapsedTime(timestamp) <= MaximumResponseAge;
            return true;
        }

        length = KittyKeyboardReportLength(data);
        if (length > 0)
        {
            if (_suppressConPtyBrokenReplies)
            {
                _pendingKittyKeyboard = null;
                allow = false;
                return true;
            }

            allow = _pendingKittyKeyboard is { } timestamp &&
                    _time.GetElapsedTime(timestamp) <= MaximumResponseAge;
            _pendingKittyKeyboard = null;
            return true;
        }

        allow = true;
        return false;
    }

    private static bool TryParseDecrqmQuery(ReadOnlySpan<byte> csi, out bool privateMode, out int mode)
    {
        privateMode = false;
        mode = 0;
        // Format: ESC [ [?] Pm $ p
        if (csi.Length < 5 || csi[0] != 0x1b || csi[1] != (byte)'[' || csi[^2] != (byte)'$' || csi[^1] != (byte)'p')
        {
            return false;
        }

        var offset = 2;
        if (csi[offset] == (byte)'?')
        {
            privateMode = true;
            offset++;
        }

        var digits = csi[offset..^2];
        return digits.Length > 0 &&
               Utf8Parser.TryParse(digits, out mode, out var consumed) &&
               consumed == digits.Length &&
               mode >= 0;
    }

    private static int CursorReportLength(ReadOnlySpan<byte> data, out bool privateReport)
    {
        privateReport = false;
        if (!data.StartsWith("\u001b["u8)) return 0;
        var offset = 2;
        if (offset < data.Length && data[offset] == '?')
        {
            privateReport = true;
            offset++;
        }

        var row = offset;
        while (offset < data.Length && data[offset] is >= (byte)'0' and <= (byte)'9') offset++;
        if (offset == row || offset >= data.Length || data[offset++] != ';') return 0;
        var col = offset;
        while (offset < data.Length && data[offset] is >= (byte)'0' and <= (byte)'9') offset++;
        return offset > col && offset < data.Length && data[offset] == 'R' ? offset + 1 : 0;
    }

    private static int DecrpmReportLength(ReadOnlySpan<byte> data, out bool privateMode, out int mode)
    {
        privateMode = false;
        mode = 0;
        // Format: ESC [ [?] Pm ; Ps $ y
        if (!data.StartsWith("\u001b["u8)) return 0;
        var offset = 2;
        if (offset < data.Length && data[offset] == (byte)'?')
        {
            privateMode = true;
            offset++;
        }

        var modeStart = offset;
        while (offset < data.Length && data[offset] is >= (byte)'0' and <= (byte)'9') offset++;
        if (offset == modeStart || offset >= data.Length || data[offset] != (byte)';') return 0;
        if (!Utf8Parser.TryParse(data[modeStart..offset], out mode, out var consumed) || consumed != offset - modeStart)
        {
            return 0;
        }

        offset++; // skip ';'
        var statusStart = offset;
        while (offset < data.Length && data[offset] is >= (byte)'0' and <= (byte)'9') offset++;
        if (offset == statusStart || offset + 1 >= data.Length) return 0;
        return data[offset] == (byte)'$' && data[offset + 1] == (byte)'y' ? offset + 2 : 0;
    }

    private static int KittyKeyboardReportLength(ReadOnlySpan<byte> data)
    {
        // Format: ESC [ ? flags u
        if (!data.StartsWith("\u001b[?"u8)) return 0;
        var offset = 3;
        var start = offset;
        while (offset < data.Length && data[offset] is >= (byte)'0' and <= (byte)'9') offset++;
        return offset > start && offset < data.Length && data[offset] == (byte)'u' ? offset + 1 : 0;
    }
}
