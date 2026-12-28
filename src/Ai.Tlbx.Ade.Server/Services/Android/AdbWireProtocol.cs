using System.Globalization;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Ai.Tlbx.Ade.Server.Services.Android;

public sealed class AdbProtocolException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Pure cross-platform TCP client for the ADB server wire protocol (default 127.0.0.1:5037).
/// Works identically on Windows, macOS, and Linux without spawning adb subprocesses.
/// </summary>
public sealed partial class AdbWireClient
{
    public const string DefaultHost = "127.0.0.1";
    public const int DefaultPort = 5037;

    private readonly string _host;
    private readonly int _port;

    public AdbWireClient(string? host = null, int? port = null)
    {
        var (resolvedHost, resolvedPort) = ResolveEndpoint();
        _host = string.IsNullOrWhiteSpace(host) ? resolvedHost : host;
        _port = port is > 0 and <= 65535 ? port.Value : resolvedPort;
    }

    public string EndpointDisplay => string.Create(CultureInfo.InvariantCulture, $"{_host}:{_port}");

    public static (string Host, int Port) ResolveEndpoint()
    {
        var socketEnv = Environment.GetEnvironmentVariable("ADB_SERVER_SOCKET");
        if (!string.IsNullOrWhiteSpace(socketEnv) && socketEnv.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase))
        {
            var spec = socketEnv[4..].Trim();
            var lastColon = spec.LastIndexOf(":", StringComparison.Ordinal);
            if (lastColon > 0 && int.TryParse(spec[(lastColon + 1)..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPort)
                && parsedPort is > 0 and <= 65535)
            {
                var parsedHost = spec[..lastColon].Trim('[', ']');
                if (!string.IsNullOrWhiteSpace(parsedHost))
                {
                    return (parsedHost, parsedPort);
                }
            }
        }

        var portEnv = Environment.GetEnvironmentVariable("ANDROID_ADB_SERVER_PORT");
        if (!string.IsNullOrWhiteSpace(portEnv)
            && int.TryParse(portEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var envPort)
            && envPort is > 0 and <= 65535)
        {
            return (DefaultHost, envPort);
        }

        return (DefaultHost, DefaultPort);
    }

    public async Task<IReadOnlyList<AndroidDeviceInfo>> ListDevicesAsync(CancellationToken ct)
    {
        using var tcp = await ConnectAsync(ct).ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        await SendCommandAsync(stream, "host:devices-l", ct).ConfigureAwait(false);
        var payload = await ReadLengthPrefixedStringAsync(stream, ct).ConfigureAwait(false);
        return ParseDeviceList(payload);
    }

    public async Task<string> ShellAsync(string serial, string command, CancellationToken ct)
    {
        using var tcp = await ConnectToTransportAsync(serial, ct).ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        await SendCommandAsync(stream, "shell:" + command, ct).ConfigureAwait(false);
        var bytes = await ReadToEndAsync(stream, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    public async Task<byte[]> ExecBytesAsync(string serial, string command, CancellationToken ct)
    {
        using var tcp = await ConnectToTransportAsync(serial, ct).ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        await SendCommandAsync(stream, "exec:" + command, ct).ConfigureAwait(false);
        return await ReadToEndAsync(stream, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams raw stdout bytes from an ADB <c>exec:</c> command in chunks without buffering the entire stream.
    /// Invokes <paramref name="onIdle"/> when a short read pause occurs so damage-driven H.264 encoders
    /// (like Android <c>screenrecord</c>) flush their completed tail NAL unit with zero 1-frame stall.
    /// </summary>
    internal const int DefaultIdleFlushDelayMs = 65;

    public async Task StreamExecAsync(
        string serial,
        string command,
        Func<ReadOnlyMemory<byte>, ValueTask> onChunk,
        CancellationToken ct,
        Func<ValueTask>? onIdle = null,
        int idleFlushDelayMs = DefaultIdleFlushDelayMs)
    {
        using var tcp = await ConnectToTransportAsync(serial, ct).ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        await SendCommandAsync(stream, "exec:" + command, ct).ConfigureAwait(false);

        var buffer = new byte[64 * 1024];
        var pendingIdleFlush = false;
        var flushDelayMs = Math.Max(1, idleFlushDelayMs);

        while (!ct.IsCancellationRequested)
        {
            Task<int> readTask = stream.ReadAsync(buffer, 0, buffer.Length, ct);
            if (pendingIdleFlush && onIdle is not null && !readTask.IsCompleted)
            {
                using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delayTask = Task.Delay(flushDelayMs, delayCts.Token);
                var completed = await Task.WhenAny(readTask, delayTask).ConfigureAwait(false);
                if (completed == delayTask)
                {
                    await onIdle().ConfigureAwait(false);
                    pendingIdleFlush = false;
                }
                else
                {
                    await delayCts.CancelAsync().ConfigureAwait(false);
                }
            }

            var read = await readTask.ConfigureAwait(false);
            if (read <= 0)
            {
                if (pendingIdleFlush && onIdle is not null)
                {
                    await onIdle().ConfigureAwait(false);
                }
                break;
            }

            await onChunk(buffer.AsMemory(0, read)).ConfigureAwait(false);
            pendingIdleFlush = true;
        }
    }

    private async Task<TcpClient> ConnectAsync(CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var connectTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectTimeout.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(_host, _port, connectTimeout.Token).ConfigureAwait(false);
            return tcp;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new AdbProtocolException(
                $"Cannot reach ADB server at {EndpointDisplay}. Start it with 'adb start-server' (or open Android Studio / emulator) and try again.",
                ex);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("IDisposableAnalyzers.Correctness", "IDISP001:Dispose created", Justification = "TcpClient ownership transfers to caller; disposed on failure path.")]
    private async Task<TcpClient> ConnectToTransportAsync(string serial, CancellationToken ct)
    {
        var tcp = await ConnectAsync(ct).ConfigureAwait(false);
        try
        {
            var stream = tcp.GetStream();
            await SendCommandAsync(stream, "host:transport:" + serial, ct).ConfigureAwait(false);
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    internal static async Task SendCommandAsync(Stream stream, string command, CancellationToken ct)
    {
        var payload = Encoding.UTF8.GetBytes(command);
        if (payload.Length > 0xFFFF)
        {
            throw new AdbProtocolException("ADB command exceeds 65535-byte wire limit.");
        }
        var header = Encoding.ASCII.GetBytes(payload.Length.ToString("x4", CultureInfo.InvariantCulture));
        var frame = new byte[4 + payload.Length];
        Buffer.BlockCopy(header, 0, frame, 0, 4);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        var statusBytes = await ReadExactAsync(stream, 4, ct).ConfigureAwait(false);
        var status = Encoding.ASCII.GetString(statusBytes);
        if (status == "OKAY")
        {
            return;
        }
        if (status == "FAIL")
        {
            var reason = await ReadLengthPrefixedStringAsync(stream, ct).ConfigureAwait(false);
            throw new AdbProtocolException("ADB server rejected command: " + reason);
        }
        throw new AdbProtocolException("Unexpected ADB protocol status: " + status);
    }

    private static async Task<string> ReadLengthPrefixedStringAsync(Stream stream, CancellationToken ct)
    {
        var lenBytes = await ReadExactAsync(stream, 4, ct).ConfigureAwait(false);
        var lenHex = Encoding.ASCII.GetString(lenBytes);
        if (!int.TryParse(lenHex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var length) || length < 0)
        {
            throw new AdbProtocolException("Invalid ADB payload length prefix: " + lenHex);
        }
        if (length == 0)
        {
            return string.Empty;
        }
        var data = await ReadExactAsync(stream, length, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(data);
    }

    private static async Task<byte[]> ReadExactAsync(Stream stream, int count, CancellationToken ct)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new AdbProtocolException("Unexpected EOF while reading from ADB server.");
            }
            offset += read;
        }
        return buffer;
    }

    private static async Task<byte[]> ReadToEndAsync(Stream stream, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, 65536, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    public static IReadOnlyList<AndroidDeviceInfo> ParseDeviceList(string payload)
    {
        var devices = new List<AndroidDeviceInfo>();
        if (string.IsNullOrWhiteSpace(payload))
        {
            return devices;
        }

        foreach (var rawLine in payload.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var tokens = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 2) continue;

            var serial = tokens[0];
            var state = tokens[1];
            string? product = null;
            string? model = null;
            string? device = null;
            string? transportId = null;

            for (var i = 2; i < tokens.Length; i++)
            {
                var sep = tokens[i].IndexOf(":", StringComparison.Ordinal);
                if (sep <= 0) continue;
                var key = tokens[i][..sep];
                var val = tokens[i][(sep + 1)..];
                switch (key)
                {
                    case "product": product = val; break;
                    case "model": model = val.Replace('_', ' '); break;
                    case "device": device = val; break;
                    case "transport_id": transportId = val; break;
                }
            }

            devices.Add(new AndroidDeviceInfo
            {
                Serial = serial,
                State = state,
                Product = product,
                Model = model ?? device ?? serial,
                Device = device,
                TransportId = transportId,
                IsEmulator = serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase)
            });
        }

        return devices;
    }

    public static string EscapeAndroidInputText(string text)
    {
        var sb = new StringBuilder(text.Length + 16);
        foreach (var ch in text)
        {
            if (ch == ' ')
            {
                sb.Append("%s");
            }
            else if (ch is '\\' or '"' or '\'' or '`' or '$' or '&' or '|' or ';' or '<' or '>' or '(' or ')' or '*' or '?' or '[' or ']' or '~' or '#' or '!')
            {
                sb.Append('\\').Append(ch);
            }
            else if (ch is not ('\r' or '\n'))
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    public static string ResolveKeyEvent(string key)
    {
        var normalized = key.Trim().ToUpperInvariant();
        if (int.TryParse(normalized, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
        {
            return normalized;
        }
        if (normalized.StartsWith("KEYCODE_", StringComparison.Ordinal))
        {
            return normalized;
        }
        return normalized switch
        {
            "HOME" => "KEYCODE_HOME",
            "BACK" => "KEYCODE_BACK",
            "ENTER" or "RETURN" => "KEYCODE_ENTER",
            "TAB" => "KEYCODE_TAB",
            "SPACE" => "KEYCODE_SPACE",
            "DEL" or "DELETE" or "BACKSPACE" => "KEYCODE_DEL",
            "FORWARD_DEL" => "KEYCODE_FORWARD_DEL",
            "ESC" or "ESCAPE" => "KEYCODE_ESCAPE",
            "RECENTS" or "APP_SWITCH" or "OVERVIEW" => "KEYCODE_APP_SWITCH",
            "MENU" => "KEYCODE_MENU",
            "POWER" => "KEYCODE_POWER",
            "VOLUME_UP" => "KEYCODE_VOLUME_UP",
            "VOLUME_DOWN" => "KEYCODE_VOLUME_DOWN",
            "UP" or "DPAD_UP" => "KEYCODE_DPAD_UP",
            "DOWN" or "DPAD_DOWN" => "KEYCODE_DPAD_DOWN",
            "LEFT" or "DPAD_LEFT" => "KEYCODE_DPAD_LEFT",
            "RIGHT" or "DPAD_RIGHT" => "KEYCODE_DPAD_RIGHT",
            "CENTER" or "DPAD_CENTER" => "KEYCODE_DPAD_CENTER",
            "CROWN" or "STEM_PRIMARY" => "KEYCODE_STEM_PRIMARY",
            "SIDE" or "SIDE_BUTTON" or "STEM_1" => "KEYCODE_STEM_1",
            "STEM_2" => "KEYCODE_STEM_2",
            "STEM_3" => "KEYCODE_STEM_3",
            "WAKE" or "WAKEUP" => "KEYCODE_WAKEUP",
            "AMBIENT" or "PALM" or "SLEEP" => "KEYCODE_SLEEP",
            _ => "KEYCODE_" + normalized
        };
    }

    public static (int Width, int Height) TryReadPngDimensions(byte[] png)
    {
        // PNG IHDR header: 8-byte signature + 4-byte length + "IHDR" + 4-byte BE width + 4-byte BE height
        if (png.Length < 24 || png[0] != 0x89 || png[1] != 0x50 || png[2] != 0x4E || png[3] != 0x47)
        {
            return (0, 0);
        }
        var width = (png[16] << 24) | (png[17] << 16) | (png[18] << 8) | png[19];
        var height = (png[20] << 24) | (png[21] << 16) | (png[22] << 8) | png[23];
        return (width, height);
    }

    public static IReadOnlyList<AndroidUiNode> ParseUiHierarchy(string rawOutput)
    {
        var nodes = new List<AndroidUiNode>();
        if (string.IsNullOrWhiteSpace(rawOutput)) return nodes;

        var xmlStart = rawOutput.IndexOf("<?xml", StringComparison.Ordinal);
        if (xmlStart < 0) xmlStart = rawOutput.IndexOf("<hierarchy", StringComparison.Ordinal);
        if (xmlStart < 0) return nodes;

        var xmlEnd = rawOutput.LastIndexOf("</hierarchy>", StringComparison.Ordinal);
        var xml = xmlEnd > xmlStart
            ? rawOutput[xmlStart..(xmlEnd + "</hierarchy>".Length)]
            : rawOutput[xmlStart..];

        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml);
        }
        catch
        {
            return nodes;
        }

        var index = 0;
        foreach (var el in doc.Descendants("node"))
        {
            var text = (string?)el.Attribute("text") ?? string.Empty;
            var contentDesc = (string?)el.Attribute("content-desc") ?? string.Empty;
            var resourceId = (string?)el.Attribute("resource-id") ?? string.Empty;
            var className = (string?)el.Attribute("class") ?? string.Empty;
            var clickable = string.Equals((string?)el.Attribute("clickable"), "true", StringComparison.OrdinalIgnoreCase);
            var enabled = !string.Equals((string?)el.Attribute("enabled"), "false", StringComparison.OrdinalIgnoreCase);
            var focused = string.Equals((string?)el.Attribute("focused"), "true", StringComparison.OrdinalIgnoreCase);
            var boundsStr = (string?)el.Attribute("bounds") ?? string.Empty;

            if (!clickable && !focused && string.IsNullOrWhiteSpace(text) && string.IsNullOrWhiteSpace(contentDesc))
            {
                continue;
            }

            var match = BoundsRegex().Match(boundsStr);
            if (!match.Success) continue;

            var left = int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
            var top = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
            var right = int.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            var bottom = int.Parse(match.Groups[4].Value, CultureInfo.InvariantCulture);
            if (right <= left || bottom <= top) continue;

            var lastDot = className.LastIndexOf(".", StringComparison.Ordinal);
            var shortClass = lastDot >= 0 ? className[(lastDot + 1)..] : className;
            var shortId = resourceId.Contains(":id/", StringComparison.Ordinal)
                ? resourceId[(resourceId.IndexOf(":id/", StringComparison.Ordinal) + 4)..]
                : resourceId;

            nodes.Add(new AndroidUiNode
            {
                Index = index++,
                Text = string.IsNullOrWhiteSpace(text) ? null : text,
                ContentDesc = string.IsNullOrWhiteSpace(contentDesc) ? null : contentDesc,
                ResourceId = string.IsNullOrWhiteSpace(shortId) ? null : shortId,
                ClassName = string.IsNullOrWhiteSpace(shortClass) ? null : shortClass,
                Clickable = clickable,
                Enabled = enabled,
                Focused = focused,
                Left = left,
                Top = top,
                Right = right,
                Bottom = bottom,
                CenterX = (left + right) / 2,
                CenterY = (top + bottom) / 2
            });

            if (nodes.Count >= 160) break;
        }

        return nodes;
    }

    public static (int Width, int Height) TryParseWmSize(string output)
    {
        if (string.IsNullOrWhiteSpace(output)) return (0, 0);
        // Prefer "Override size: WxH" if present, otherwise "Physical size: WxH".
        var matches = WmSizeRegex().Matches(output);
        if (matches.Count == 0) return (0, 0);
        var last = matches[^1];
        if (int.TryParse(last.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) &&
            int.TryParse(last.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) &&
            w > 0 && h > 0)
        {
            return (w, h);
        }
        return (0, 0);
    }

    public static bool IsWatchCharacteristics(string? characteristics)
    {
        if (string.IsNullOrWhiteSpace(characteristics)) return false;
        foreach (var part in characteristics.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (string.Equals(part, "watch", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static bool IsRoundDisplayOutput(string? dumpsysOutput, int width = 0, int height = 0)
    {
        if (!string.IsNullOrWhiteSpace(dumpsysOutput))
        {
            if (ContainsWord(dumpsysOutput, "round"))
            {
                return true;
            }
            if (dumpsysOutput.Contains("notround", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        return width > 0 && width == height;
    }

    private static bool ContainsWord(string text, string word)
    {
        var start = 0;
        while ((start = text.IndexOf(word, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var beforeOk = start == 0 || (!char.IsAsciiLetterOrDigit(text[start - 1]) && text[start - 1] != '_');
            var afterIndex = start + word.Length;
            var afterOk = afterIndex >= text.Length || (!char.IsAsciiLetterOrDigit(text[afterIndex]) && text[afterIndex] != '_');
            if (beforeOk && afterOk)
            {
                return true;
            }
            start = afterIndex;
        }
        return false;
    }

    public static string BuildRotaryScrollCommand(double delta)
    {
        if (!double.IsFinite(delta) || delta == 0)
        {
            throw new ArgumentException("rotary requires a non-zero finite delta.");
        }
        var clamped = Math.Clamp(delta, -50.0, 50.0);
        var formatted = clamped.ToString("0.##", CultureInfo.InvariantCulture);
        return $"input rotaryencoder scroll --axis SCROLL,{formatted}";
    }

    [GeneratedRegex(@"\[(\d+),(\d+)\]\[(\d+),(\d+)\]", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex BoundsRegex();

    [GeneratedRegex(@"(\d+)x(\d+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex WmSizeRegex();
}
