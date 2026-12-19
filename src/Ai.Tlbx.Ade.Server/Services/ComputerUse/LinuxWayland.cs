using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed partial class LinuxComputerUseBackend
{
    private static async Task<List<ComputerMonitorInfo>> WaylandMonitorsAsync(CancellationToken ct)
    {
        if (!CommandExists("wlr-randr"))
            throw new InvalidOperationException("Wayland monitor discovery requires wlr-randr and output-management support.");
        var output = await RunProcessAsync("wlr-randr", [], ct).ConfigureAwait(false);
        var monitors = new List<ComputerMonitorInfo>();
        string? name = null;
        int x = 0, y = 0, width = 0, height = 0;
        var rotated = false;
        var scale = 1.0;
        foreach (var raw in output.Split('\n').Append("end"))
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var line = raw.Trim();
            if (!char.IsWhiteSpace(raw[0]))
            {
                if (name is not null && width > 0 && height > 0 && scale > 0)
                {
                    var rect = new ComputerRect
                    {
                        X = x, Y = y,
                        Width = (int)Math.Round((rotated ? height : width) / scale),
                        Height = (int)Math.Round((rotated ? width : height) / scale)
                    };
                    monitors.Add(new ComputerMonitorInfo
                    {
                        Index = monitors.Count, IsPrimary = monitors.Count == 0, Name = name,
                        Bounds = rect, WorkArea = rect, ScaleFactor = scale
                    });
                }
                name = line.Split(' ', 2)[0];
                x = y = width = height = 0;
                rotated = false;
                scale = 1.0;
            }
            else if (line.StartsWith("Position:", StringComparison.Ordinal) && line[9..].Split(',') is [var sx, var sy])
            {
                x = int.Parse(sx, CultureInfo.InvariantCulture);
                y = int.Parse(sy, CultureInfo.InvariantCulture);
            }
            else if (line.StartsWith("Scale:", StringComparison.Ordinal))
                scale = double.Parse(line.AsSpan(6), CultureInfo.InvariantCulture);
            else if (line.StartsWith("Transform:", StringComparison.Ordinal))
                rotated = line.EndsWith("90", StringComparison.Ordinal) || line.EndsWith("270", StringComparison.Ordinal);
            else if (line.Contains("current", StringComparison.Ordinal) && line.Split(' ', 2)[0].Split('x') is [var sw, var sh])
            {
                width = int.Parse(sw, CultureInfo.InvariantCulture);
                height = int.Parse(sh, CultureInfo.InvariantCulture);
            }
        }
        if (monitors.Count == 0) throw new InvalidOperationException("No enabled Wayland outputs were reported.");
        return monitors;
    }

    private static async Task<string[]> ToplevelsAsync(string? state, CancellationToken ct)
    {
        if (!CommandExists("wlrctl"))
            throw new InvalidOperationException("Wayland window discovery requires wlrctl and foreign-toplevel support.");
        var result = await RunProcessAsync("wlrctl", state is null ? ["toplevel", "list"] : ["toplevel", "list", state], ct).ConfigureAwait(false);
        return result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
    }

    // The foreign-toplevel protocol exposes app_id/title but neither stable handles
    // across invocations nor global geometry. Only use matching, unambiguous AT-SPI rectangles.
    private static async Task<ComputerWindowsResponse> WaylandWindowsAsync(string? title, string? process, bool includeMinimized, CancellationToken ct)
    {
        var all = await ToplevelsAsync(null, ct).ConfigureAwait(false);
        var focused = await ToplevelsAsync("state:active", ct).ConfigureAwait(false);
        var minimized = await ToplevelsAsync("state:minimized", ct).ConfigureAwait(false);
        var top = await ProbeAsync(0, string.Empty, 0, ct).ConfigureAwait(false);
        var result = new ComputerWindowsResponse { Platform = "linux-wayland" };
        foreach (var line in all)
        {
            var sep = line.IndexOf(": ", StringComparison.Ordinal);
            if (sep < 0) throw new InvalidOperationException("Unrecognized wlrctl window inventory.");
            var app = line[..sep];
            var name = line[(sep + 2)..];
            var hidden = minimized.Contains(line, StringComparer.Ordinal);
            if (hidden && !includeMinimized) continue;
            var item = new ComputerWindowInfo
            {
                Id = "wl:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(line)).AsSpan(0, 12)),
                Title = name, ProcessName = app, ClassName = app, ZOrder = result.Windows.Count,
                IsFocused = !hidden && focused.Length == 1 && focused[0] == line && all.Count(l => l == line) == 1, IsMinimized = hidden, IsVisible = !hidden
            };
            if (top.ValueKind == JsonValueKind.Array && !string.IsNullOrWhiteSpace(name) && all.Count(l => l.EndsWith(": " + name, StringComparison.Ordinal)) == 1)
            {
                using var windows = top.EnumerateArray();
                var matches = windows.Where(a => a[0].GetString() == name).Take(2).ToArray();
                if (matches.Length == 1)
                {
                    item.Pid = matches[0][1].GetInt32();
                    item.Bounds = ReadBounds(matches[0], 2);
                }
            }
            if (item.IsFocused) result.FocusedWindowId = item.Id;
            if (!string.IsNullOrWhiteSpace(title) && !name.Contains(title, StringComparison.OrdinalIgnoreCase)) continue;
            if (!string.IsNullOrWhiteSpace(process) && !app.Contains(process, StringComparison.OrdinalIgnoreCase)) continue;
            result.Windows.Add(item);
        }
        return result;
    }

    private static async Task<ComputerWindowInfo> WaylandWindowAsync(string id, string operation, CancellationToken ct)
    {
        var list = await WaylandWindowsAsync(null, null, true, ct).ConfigureAwait(false);
        var matches = list.Windows.Where(w => SameWindow(w.Id, id)).ToList();
        if (matches.Count != 1 || string.IsNullOrWhiteSpace(matches[0].Title) || string.IsNullOrWhiteSpace(matches[0].ClassName))
            throw new InvalidOperationException("Wayland target is missing or ambiguous. Refresh computer_windows.");
        var target = matches[0];
        await RunProcessAsync("wlrctl", ["toplevel", operation, "app_id:" + target.ClassName, "title:" + target.Title], ct).ConfigureAwait(false);
        if (operation == "focus")
        {
            await Task.Delay(80, ct).ConfigureAwait(false);
            if (!(await ToplevelsAsync("state:active", ct).ConfigureAwait(false)).Contains(target.ClassName + ": " + target.Title, StringComparer.Ordinal))
                throw new InvalidOperationException("Wayland did not confirm the requested window focus.");
            var refreshed = await WaylandWindowsAsync(null, null, false, ct).ConfigureAwait(false);
            return refreshed.Windows.FirstOrDefault(w => SameWindow(w.Id, id) && w.IsFocused)
                ?? throw new InvalidOperationException("Wayland target changed during activation.");
        }
        return target;
    }

    private static async Task WaylandInputAsync(ComputerActionStep step, int? x, int? y, CancellationToken ct)
    {
        var action = step.Action.Trim().ToLowerInvariant();
        if (action is "hotkey" or "text_input")
        {
            if (!CommandExists("wtype")) throw new InvalidOperationException("Wayland keyboard input requires wtype.");
            if (action == "text_input")
            {
                await RunProcessAsync("wtype", ["-"], ct, step.Text ?? string.Empty).ConfigureAwait(false);
                if (step.PressEnter) await RunProcessAsync("wtype", ["-k", "Return"], ct).ConfigureAwait(false);
                return;
            }

            var keys = (step.Keys ?? "").Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(MapX11Key).ToArray();
            if (keys.Length == 0) throw new ArgumentException("Expected a key combination.");
            var args = new List<string>();
            foreach (var mod in keys.SkipLast(1))
            {
                if (mod is not ("ctrl" or "alt" or "shift" or "super")) throw new ArgumentException("Invalid Wayland key modifier.");
                args.AddRange(["-M", mod == "super" ? "logo" : mod]);
            }
            args.AddRange(["-k", keys[^1]]);
            await RunProcessAsync("wtype", args, ct).ConfigureAwait(false);
            return;
        }

        if (action is not ("move" or "click" or "double_click" or "right_click" or "middle_click" or "mousewheel"))
            throw new ArgumentException($"Unsupported Wayland input action '{action}'.");
        ComputerRect? output = null;
        if (x.HasValue && y.HasValue)
        {
            var monitors = await WaylandMonitorsAsync(ct).ConfigureAwait(false);
            if (monitors.Count != 1 || monitors[0].ScaleFactor != 1.0)
                throw new InvalidOperationException("Absolute Wayland pointer input requires one unscaled output.");
            output = monitors[0].Bounds;
            int localX = x.Value - output.X, localY = y.Value - output.Y;
            if (localX < 0 || localY < 0 || localX >= output.Width || localY >= output.Height)
                throw new ArgumentException("Point outside the current Wayland output.");
        }
        else if (action == "move" || x.HasValue || y.HasValue)
            throw new ArgumentException("Expected both pointer coordinates.");
        var button = action switch
        {
            "right_click" => 0x111, "middle_click" => 0x112,
            _ => step.Button switch { "right" => 0x111, "middle" => 0x112, _ => 0x110 }
        };
        var clicks = action is "move" or "mousewheel" ? 0 : action == "double_click" ? 2 : Math.Clamp(step.Clicks ?? 1, 1, 3);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await WaylandPointerAsync(output, x.GetValueOrDefault(), y.GetValueOrDefault(), button, clicks,
                action == "mousewheel" ? WheelSteps(step.DeltaX ?? 0) : 0,
                action == "mousewheel" ? -WheelSteps(step.DeltaY ?? 0) : 0, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new InvalidOperationException("Wayland pointer unavailable. Check the user session and compositor virtual-pointer support.", ex);
        }
    }

    // One user-session connection for movement, clicks and scroll. Only use the
    // advertised zwlr_virtual_pointer_manager_v1, no daemon or device permissions.
    private static async Task WaylandPointerAsync(ComputerRect? output, int x, int y, int button,
        int clicks, int dx, int dy, CancellationToken ct)
    {
        var display = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "wayland-0";
        var path = Path.IsPathFullyQualified(display) ? display :
            Path.Combine(Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR") ?? throw new InvalidOperationException("Missing XDG_RUNTIME_DIR."), display);
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), ct).ConfigureAwait(false);
        await using var stream = new NetworkStream(socket);
        const int displayId = 1, registry = 2, manager = 4, pointer = 5;
        const string protocol = "zwlr_virtual_pointer_manager_v1";
        int? global = null;

        // Wayland native-endian wire format. No fd-bearing events on these interfaces.
        async Task SendAsync(int target, int opcode, params int[] args)
        {
            var words = new int[2 + args.Length];
            words[0] = target;
            words[1] = (words.Length * 4 << 16) | opcode;
            args.CopyTo(words, 2);
            await stream.WriteAsync(MemoryMarshal.AsBytes(words.AsSpan()).ToArray(), ct).ConfigureAwait(false);
        }
        async Task RoundTripAsync(int callback)
        {
            await SendAsync(displayId, 0, callback).ConfigureAwait(false); // wl_display.sync
            var header = new byte[8];
            while (true)
            {
                await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
                var id = BitConverter.ToInt32(header);
                var code = BitConverter.ToUInt32(header, 4);
                var size = (int)(code >> 16);
                if (size < 8 || size % 4 != 0) throw new IOException("Malformed Wayland event.");
                var data = new byte[size - 8];
                await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                if ((code & 0xffff) != 0) continue;
                if (id == displayId) throw new IOException("Wayland request rejected.");
                if (id == callback) return;
                if (id == registry && data.Length >= 12 + protocol.Length + 1 &&
                    BitConverter.ToInt32(data, 4) == protocol.Length + 1 &&
                    Encoding.ASCII.GetString(data, 8, protocol.Length) == protocol)
                    global = BitConverter.ToInt32(data);
            }
        }

        await SendAsync(displayId, 1, registry).ConfigureAwait(false); // wl_display.get_registry
        await RoundTripAsync(3).ConfigureAwait(false);
        if (!global.HasValue) throw new InvalidOperationException("Compositor does not expose the wlroots virtual pointer protocol.");
        var name = new byte[(protocol.Length + 4) & ~3];
        Encoding.ASCII.GetBytes(protocol, name);
        await SendAsync(registry, 0, [global.Value, protocol.Length + 1, .. MemoryMarshal.Cast<byte, int>(name.AsSpan()).ToArray(), 1, manager]).ConfigureAwait(false);
        await SendAsync(manager, 0, 0, pointer).ConfigureAwait(false); // create_virtual_pointer, default seat
        const int absolute = 1, key = 2, frame = 4, axisDiscrete = 7;
        if (output is not null)
        {
            await SendAsync(pointer, absolute, Environment.TickCount, x - output.X, y - output.Y, output.Width, output.Height).ConfigureAwait(false);
            await SendAsync(pointer, frame).ConfigureAwait(false);
        }
        if (dy != 0) await SendAsync(pointer, axisDiscrete, Environment.TickCount, 0, dy * 10 * 256, dy).ConfigureAwait(false);
        if (dx != 0) await SendAsync(pointer, axisDiscrete, Environment.TickCount, 1, dx * 10 * 256, dx).ConfigureAwait(false);
        if (dx != 0 || dy != 0) await SendAsync(pointer, frame).ConfigureAwait(false);
        for (var i = 0; i < clicks; i++)
        {
            await SendAsync(pointer, key, Environment.TickCount, button, 1).ConfigureAwait(false);
            await SendAsync(pointer, frame).ConfigureAwait(false);
            await SendAsync(pointer, key, Environment.TickCount, button, 0).ConfigureAwait(false);
            await SendAsync(pointer, frame).ConfigureAwait(false);
        }
        await RoundTripAsync(6).ConfigureAwait(false);
    }

    private static int WheelSteps(int delta) => Math.Clamp(Math.Abs((long)delta) >= 120 ? delta / 120 : delta, -100, 100);
}
