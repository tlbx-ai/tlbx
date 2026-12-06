using System.Globalization;
using System.Text;

namespace Ai.Tlbx.Ade.Server.Services.Sessions;

public sealed record Osc7501ProgramStatus(
    string State,
    string? Kind,
    string? App,
    string? Title,
    string? Message,
    int? Progress,
    DateTimeOffset UpdatedAt);

/// <summary>
/// Stateful byte-stream parser for OSC 7501 (Program Status Protocol, Rev 0.4).
/// Format: ESC ] 7501 ; key=value:key=value (BEL | ESC \)
/// </summary>
public sealed class Osc7501StatusParser
{
    private const int MaxPayloadBytes = 4096;

    private enum ParseState
    {
        Ground,
        Escape,
        OscCode,
        Osc7501Payload,
        Osc7501Escape,
        OscOther,
        OscOtherEscape
    }

    private ParseState _state = ParseState.Ground;
    private readonly byte[] _codeBuffer = new byte[8];
    private int _codeLength;
    private readonly byte[] _payloadBuffer = new byte[MaxPayloadBytes];
    private int _payloadLength;

    public bool QueryReceived { get; private set; }

    public bool Parse(ReadOnlySpan<byte> data, DateTimeOffset now, out Osc7501ProgramStatus? latestStatus, out bool cleared)
    {
        latestStatus = null;
        cleared = false;
        var changed = false;

        foreach (var b in data)
        {
            switch (_state)
            {
                case ParseState.Ground:
                    if (b == 0x1B)
                    {
                        _state = ParseState.Escape;
                    }
                    break;

                case ParseState.Escape:
                    if (b == (byte)']')
                    {
                        _codeLength = 0;
                        _state = ParseState.OscCode;
                    }
                    else if (b != 0x1B)
                    {
                        _state = ParseState.Ground;
                    }
                    break;

                case ParseState.OscCode:
                    if (b == (byte)';')
                    {
                        if (_codeLength == 4 &&
                            _codeBuffer[0] == (byte)'7' &&
                            _codeBuffer[1] == (byte)'5' &&
                            _codeBuffer[2] == (byte)'0' &&
                            _codeBuffer[3] == (byte)'1')
                        {
                            _payloadLength = 0;
                            _state = ParseState.Osc7501Payload;
                        }
                        else
                        {
                            _state = ParseState.OscOther;
                        }
                    }
                    else if (b == 0x07)
                    {
                        _state = ParseState.Ground;
                    }
                    else if (b == 0x1B)
                    {
                        _state = ParseState.Escape;
                    }
                    else if (b is >= (byte)'0' and <= (byte)'9' && _codeLength < _codeBuffer.Length)
                    {
                        _codeBuffer[_codeLength++] = b;
                    }
                    else
                    {
                        _state = ParseState.OscOther;
                    }
                    break;

                case ParseState.Osc7501Payload:
                    if (b == 0x07)
                    {
                        if (TryApplyPayload(now, ref latestStatus, ref cleared))
                        {
                            changed = true;
                        }
                        _state = ParseState.Ground;
                    }
                    else if (b == 0x1B)
                    {
                        _state = ParseState.Osc7501Escape;
                    }
                    else if (_payloadLength < MaxPayloadBytes)
                    {
                        _payloadBuffer[_payloadLength++] = b;
                    }
                    break;

                case ParseState.Osc7501Escape:
                    if (b == (byte)'\\')
                    {
                        if (TryApplyPayload(now, ref latestStatus, ref cleared))
                        {
                            changed = true;
                        }
                        _state = ParseState.Ground;
                    }
                    else
                    {
                        _state = b == 0x1B ? ParseState.Escape : ParseState.Ground;
                    }
                    break;

                case ParseState.OscOther:
                    if (b == 0x07)
                    {
                        _state = ParseState.Ground;
                    }
                    else if (b == 0x1B)
                    {
                        _state = ParseState.OscOtherEscape;
                    }
                    break;

                case ParseState.OscOtherEscape:
                    if (b == (byte)'\\')
                    {
                        _state = ParseState.Ground;
                    }
                    else if (b != 0x1B)
                    {
                        _state = ParseState.OscOther;
                    }
                    break;
            }
        }

        return changed;
    }

    private bool TryApplyPayload(DateTimeOffset now, ref Osc7501ProgramStatus? latestStatus, ref bool cleared)
    {
        if (_payloadLength == 0)
        {
            return false;
        }

        var raw = Encoding.UTF8.GetString(_payloadBuffer, 0, _payloadLength).Trim();
        if (raw == "?")
        {
            QueryReceived = true;
            return false;
        }

        string? state = null;
        string? kind = null;
        string? app = null;
        string? title = null;
        string? message = null;
        int? progress = null;

        var start = 0;
        while (start <= raw.Length)
        {
            var colon = raw.IndexOf(":", start, StringComparison.Ordinal);
            var segment = colon < 0 ? raw.AsSpan(start) : raw.AsSpan(start, colon - start);
            var eq = segment.IndexOf('=');
            if (eq > 0)
            {
                var key = segment[..eq].Trim();
                var val = segment[(eq + 1)..].Trim();
                if (key.Equals("state", StringComparison.OrdinalIgnoreCase))
                {
                    state = val.ToString().ToLowerInvariant();
                }
                else if (key.Equals("kind", StringComparison.OrdinalIgnoreCase))
                {
                    kind = val.Length > 0 ? val.ToString().ToLowerInvariant() : null;
                }
                else if (key.Equals("app", StringComparison.OrdinalIgnoreCase))
                {
                    app = val.Length > 0 ? val.ToString() : null;
                }
                else if (key.Equals("title", StringComparison.OrdinalIgnoreCase))
                {
                    title = val.Length > 0 ? val.ToString() : null;
                }
                else if (key.Equals("progress", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pct))
                {
                    progress = Math.Clamp(pct, 0, 100);
                }
                else if (key.Equals("msg", StringComparison.OrdinalIgnoreCase))
                {
                    message = DecodeBase64BestEffort(val.ToString());
                }
            }

            if (colon < 0)
            {
                break;
            }
            start = colon + 1;
        }

        if (string.IsNullOrEmpty(state))
        {
            return false;
        }

        if (state == "clear")
        {
            latestStatus = null;
            cleared = true;
            return true;
        }

        if (state is not ("idle" or "working" or "blocked" or "done" or "error"))
        {
            return false;
        }

        latestStatus = new Osc7501ProgramStatus(state, kind, app, title, message, progress, now);
        cleared = false;
        return true;
    }

    private static string? DecodeBase64BestEffort(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        try
        {
            var normalized = value.Replace('-', '+').Replace('_', '/');
            var pad = normalized.Length % 4;
            if (pad == 2) normalized += "==";
            else if (pad == 3) normalized += "=";
            var bytes = Convert.FromBase64String(normalized);
            var text = Encoding.UTF8.GetString(bytes).Trim();
            return text.Length > 0 ? text : null;
        }
        catch
        {
            return value;
        }
    }
}
