using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed partial class LinuxComputerUseBackend : IComputerUseBackend, IDisposable
{
    public string PlatformName => IsWayland() ? "linux-wayland" : "linux-x11";

    public void AddSetupHints(List<string> hints)
    {
        var wayland = IsWayland();
        if (!wayland && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")))
            hints.Add("No graphical display available to this process.");
        string[] required = wayland ? ["wlrctl", "wlr-randr", "wtype", "grim"] : ["xdotool", "wmctrl", "xrandr"];
        var missing = required.Where(static command => !CommandExists(command)).ToArray();
        if (missing.Length > 0) hints.Add("Missing desktop tools: " + string.Join(", ", missing));
        if (!wayland && !CommandExists("maim") && !CommandExists("scrot") && !CommandExists("import"))
            hints.Add("Install maim, scrot or ImageMagick for X11 screen capture.");
        if (wayland)
        {
            if (Environment.GetEnvironmentVariable("TLBX_COMPUTER_USE_WAYLAND_SHORTCUT") != "1")
                hints.Add("Use STOP or opt in to the desktop shortcut portal with TLBX_COMPUTER_USE_WAYLAND_SHORTCUT=1.");
            else if (!KillHotkeyArmed)
                hints.Add("Shortcut not confirmed. Use STOP. Requires python3-gi and the GlobalShortcuts portal.");
        }
        if (!CommandExists("python3")) hints.Add("Install Python 3 and AT-SPI bindings for desktop controls.");
    }

    private static bool IsWayland() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    public async Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct)
    {
        if (IsWayland()) return await WaylandMonitorsAsync(ct).ConfigureAwait(false);
        var monitors = new List<ComputerMonitorInfo>();
        if (CommandExists("xrandr"))
        {
            var output = await RunProcessAsync("xrandr", ["--query"], ct).ConfigureAwait(false);
            var idx = 0;
            foreach (var line in output.Split('\n'))
            {
                var match = XrandrMonitorRegex().Match(line);
                if (!match.Success) continue;
                var name = match.Groups["name"].Value;
                var isPrimary = match.Groups["primary"].Success;
                var w = int.Parse(match.Groups["w"].Value, CultureInfo.InvariantCulture);
                var h = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
                var x = int.Parse(match.Groups["x"].Value, CultureInfo.InvariantCulture);
                var y = int.Parse(match.Groups["y"].Value, CultureInfo.InvariantCulture);
                var rect = new ComputerRect { X = x, Y = y, Width = w, Height = h };
                monitors.Add(new ComputerMonitorInfo
                {
                    Index = idx++,
                    Name = name,
                    IsPrimary = isPrimary,
                    Bounds = rect,
                    WorkArea = rect,
                    ScaleFactor = 1.0
                });
            }
        }

        if (monitors.Count == 0)
            throw new InvalidOperationException("X11 monitor discovery requires xrandr and an active display.");
        if (!monitors.Any(m => m.IsPrimary)) monitors[0].IsPrimary = true;
        return monitors;
    }

    public async Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
    {
        if (IsWayland()) return await WaylandWindowsAsync(titleContains, processName, includeMinimized, ct).ConfigureAwait(false);
        var windows = new List<ComputerWindowInfo>();
        var focusedId = await GetFocusedWindowIdAsync(ct).ConfigureAwait(false);

        if (CommandExists("wmctrl"))
        {
            var output = await RunProcessAsync("wmctrl", ["-lpG"], ct).ConfigureAwait(false);
            var z = 0;
            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // Format: 0x03200003  0 12345  100  200  800  600  hostname Window Title
                var parts = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 8) continue;
                var id = NormalizeHexId(parts[0]);
                if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) continue;
                if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ||
                    !int.TryParse(parts[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y) ||
                    !int.TryParse(parts[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out var w) ||
                    !int.TryParse(parts[6], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h))
                {
                    continue;
                }

                var title = string.Join(' ', parts.Skip(8)).Trim();
                var procName = ResolveLinuxProcessName(pid);
                if (!string.IsNullOrWhiteSpace(titleContains) && !title.Contains(titleContains, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(processName) && !procName.Contains(processName, StringComparison.OrdinalIgnoreCase)) continue;

                windows.Add(new ComputerWindowInfo
                {
                    Id = id,
                    Title = title,
                    ProcessName = procName,
                    Pid = pid,
                    Bounds = new ComputerRect { X = x, Y = y, Width = w, Height = h },
                    IsVisible = true,
                    IsFocused = focusedId is not null && SameWindow(id, focusedId),
                    ZOrder = z++
                });
            }
        }
        else if (CommandExists("xdotool"))
        {
            // xdotool alone can enumerate X11 windows when wmctrl is absent.
            var result = await RunProcessAsync("xdotool", includeMinimized ? ["search", "--name", "."] : ["search", "--onlyvisible", "--name", "."], ct).ConfigureAwait(false);
            var ids = result.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (ids.Length > 512) throw new InvalidOperationException("Large X11 window inventory requires wmctrl.");
            foreach (var id in ids)
            {
                if (!uint.TryParse(id, CultureInfo.InvariantCulture, out _)) continue;
                try
                {
                    var info = await RunProcessAsync("xdotool", ["getwindowgeometry", "--shell", id, "getwindowname", id], ct).ConfigureAwait(false);
                    var lines = info.Split('\n', 7);
                    if (lines.Length < 7) continue;
                    var title = lines[6].Trim();
                    if (!string.IsNullOrWhiteSpace(titleContains) && !title.Contains(titleContains, StringComparison.OrdinalIgnoreCase)) continue;
                    int pid = 0;
                    try
                    {
                        var value = await RunProcessAsync("xdotool", ["getwindowpid", id], ct).ConfigureAwait(false);
                        _ = int.TryParse(value, CultureInfo.InvariantCulture, out pid);
                    }
                    catch (InvalidOperationException) { }
                    var proc = ResolveLinuxProcessName(pid);
                    if (!string.IsNullOrWhiteSpace(processName) && !proc.Contains(processName, StringComparison.OrdinalIgnoreCase)) continue;
                    int Read(string field) => int.Parse(lines.First(l => l.StartsWith(field, StringComparison.Ordinal)).AsSpan(field.Length), CultureInfo.InvariantCulture);
                    windows.Add(new ComputerWindowInfo
                    {
                        Id = NormalizeHexId(id), Title = title, ProcessName = proc, Pid = pid, IsVisible = true,
                        IsFocused = focusedId is not null && SameWindow(id, focusedId), ZOrder = windows.Count,
                        Bounds = new ComputerRect { X = Read("X="), Y = Read("Y="), Width = Read("WIDTH="), Height = Read("HEIGHT=") }
                    });
                }
                catch (InvalidOperationException) { }
            }
        }
        else throw new InvalidOperationException("Linux window inventory requires wmctrl or xdotool.");

        return new ComputerWindowsResponse
        {
            Platform = PlatformName,
            FocusedWindowId = focusedId,
            Windows = windows
        };
    }

    public async Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
    {
        if (IsWayland())
        {
            if (bounds is not null) throw new InvalidOperationException("Wayland does not allow arbitrary window positioning.");
            if (maximize) await WaylandWindowAsync(windowId, "maximize", ct).ConfigureAwait(false);
            return await WaylandWindowAsync(windowId, "focus", ct).ConfigureAwait(false);
        }
        windowId = NormalizeHexId(windowId);
        if (CommandExists("wmctrl"))
        {
            await RunProcessAsync("wmctrl", ["-ia", windowId], ct).ConfigureAwait(false);
            if (maximize)
            {
                await RunProcessAsync("wmctrl", ["-ir", windowId, "-b", "add,maximized_vert,maximized_horz"], ct).ConfigureAwait(false);
            }
            if (bounds is not null && bounds.Width > 0 && bounds.Height > 0)
            {
                var spec = string.Create(CultureInfo.InvariantCulture, $"0,{bounds.X},{bounds.Y},{bounds.Width},{bounds.Height}");
                await RunProcessAsync("wmctrl", ["-ir", windowId, "-e", spec], ct).ConfigureAwait(false);
            }
        }
        else if (CommandExists("xdotool"))
        {
            await RunProcessAsync("xdotool", ["windowactivate", "--sync", windowId], ct).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException("Linux window activation requires 'wmctrl' or 'xdotool'.");
        }

        await Task.Delay(60, ct).ConfigureAwait(false);
        var list = await ListWindowsAsync(null, null, includeMinimized: true, ct).ConfigureAwait(false);
        var target = list.Windows.FirstOrDefault(w => SameWindow(w.Id, windowId));
        if (target is null || !target.IsFocused)
            throw new InvalidOperationException("X11 focus could not be verified. Check xdotool or xprop and refresh the window list.");
        return target;
    }

    public Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("launch_app requires command.");
        }

        var resolvedExe = ResolveLinuxExecutable(command.Trim())
            ?? throw new ArgumentException($"Executable '{command}' was not found on PATH.");

        var psi = new ProcessStartInfo
        {
            FileName = resolvedExe,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi);
        return Task.CompletedTask;
    }

    private static string? ResolveLinuxExecutable(string command)
    {
        var baseName = Path.GetFileName(command);
        if (string.IsNullOrWhiteSpace(baseName) ||
            baseName.IndexOfAny(['\0', '\r', '\n', ';', '|', '&', '`', '$', '/', '\\']) >= 0)
        {
            throw new ArgumentException("Command must be an executable name on PATH without shell characters.");
        }

        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var entry in Directory.EnumerateFiles(dir))
            {
                if (string.Equals(Path.GetFileName(entry), baseName, StringComparison.Ordinal))
                {
                    return entry;
                }
            }
        }
        return null;
    }

    public async Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
    {
        ComputerRect? targetRect = region;
        string? resolvedWinId = null;
        string? resolvedWinTitle = null;

        if (!string.IsNullOrWhiteSpace(windowId))
        {
            if (activateFirst)
            {
                await ActivateWindowAsync(windowId, restore: true, maximize: false, bounds: null, ct).ConfigureAwait(false);
            }
            var list = await ListWindowsAsync(null, null, includeMinimized: true, ct).ConfigureAwait(false);
            var win = list.Windows.FirstOrDefault(w => SameWindow(w.Id, windowId))
                ?? throw new ArgumentException($"Window '{windowId}' was not found on Linux.");
            if (win.Bounds.Width <= 0 || win.Bounds.Height <= 0 || win.IsMinimized)
                throw new InvalidOperationException("Window geometry unavailable. Use a visible window, AT-SPI or a monitor capture.");
            if (region is not null && (region.X < 0 || region.Y < 0 || region.Width <= 0 || region.Height <= 0 ||
                (long)region.X + region.Width > win.Bounds.Width || (long)region.Y + region.Height > win.Bounds.Height))
                throw new ArgumentException("Capture area must fit inside the target window.");
            resolvedWinId = win.Id;
            resolvedWinTitle = win.Title;
            targetRect = region is not null && region.Width > 0 && region.Height > 0
                ? new ComputerRect { X = win.Bounds.X + region.X, Y = win.Bounds.Y + region.Y, Width = region.Width, Height = region.Height }
                : win.Bounds;
        }
        else if (targetRect is null && monitorIndex is { } mIdx)
        {
            var monitors = await GetMonitorsAsync(ct).ConfigureAwait(false);
            var mon = monitors.FirstOrDefault(m => m.Index == mIdx)
                ?? throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"Monitor index {mIdx} not found."));
            targetRect = mon.Bounds;
        }

        var capturedFull = true;
        int desktopX = 0, desktopY = 0;
        byte[] pngBytes;
        if (IsWayland())
        {
            if (!CommandExists("grim")) throw new InvalidOperationException("Wayland capture requires grim with screencopy support.");
            // Keep output pixels in the same logical coordinates as the requested geometry.
            if (targetRect is { Width: > 0, Height: > 0 })
            {
                var geom = string.Create(CultureInfo.InvariantCulture, $"{targetRect.X},{targetRect.Y} {targetRect.Width}x{targetRect.Height}");
                pngBytes = await UnixCaptureProcess.ReadPngAsync("grim", ["-s", "1", "-g", geom, "-"], ct).ConfigureAwait(false);
                capturedFull = false;
            }
            else
            {
                if (CommandExists("wlr-randr"))
                {
                    var monitors = await WaylandMonitorsAsync(ct).ConfigureAwait(false);
                    desktopX = monitors.Min(static m => m.Bounds.X);
                    desktopY = monitors.Min(static m => m.Bounds.Y);
                }
                pngBytes = await UnixCaptureProcess.ReadPngAsync("grim", ["-s", "1", "-"], ct).ConfigureAwait(false);
            }
        }
        else if (CommandExists("maim"))
        {
            pngBytes = await UnixCaptureProcess.ReadPngAsync("maim", ["-f", "png"], ct).ConfigureAwait(false);
        }
        else if (CommandExists("scrot"))
        {
            pngBytes = await UnixCaptureProcess.ReadPngAsync("scrot", ["--format", "png", "-"], ct).ConfigureAwait(false);
        }
        else if (CommandExists("import"))
        {
            pngBytes = await UnixCaptureProcess.ReadPngAsync("import", ["-limit", "disk", "0", "-window", "root", "png:-"], ct).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidOperationException("Linux screen capture requires 'grim' (Wayland) or 'scrot'/'maim'/'import' (X11) with stdout support.");
        }

        var (rgba, w, h) = ComputerUseImageProcessor.DecodeImageToRgba(pngBytes);
        var bounds = new ComputerRect { X = targetRect?.X ?? desktopX, Y = targetRect?.Y ?? desktopY, Width = w, Height = h };
        if (capturedFull && targetRect is { Width: > 0, Height: > 0 })
        {
            var left = Math.Max(0, targetRect.X);
            var top = Math.Max(0, targetRect.Y);
            var right = Math.Min(w, (long)targetRect.X + targetRect.Width);
            var bottom = Math.Min(h, (long)targetRect.Y + targetRect.Height);
            if (right <= left || bottom <= top)
                throw new ArgumentException("Capture region is outside the desktop.");
            bounds = new ComputerRect { X = left, Y = top, Width = (int)right - left, Height = (int)bottom - top };
            rgba = ComputerUseImageProcessor.CropRgba(rgba, w, h, bounds);
        }

        return new RawScreenCapture(rgba, bounds.Width, bounds.Height, bounds, resolvedWinId, resolvedWinTitle);
    }

    public async Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
        if (IsWayland())
        {
            await WaylandInputAsync(step, screenX, screenY, ct).ConfigureAwait(false);
            return;
        }
        if (!CommandExists("xdotool"))
        {
            throw new InvalidOperationException("Linux desktop input requires 'xdotool' to be installed.");
        }

        var action = (step.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "move":
                await RunProcessAsync("xdotool", ["mousemove", (screenX ?? 0).ToString(CultureInfo.InvariantCulture), (screenY ?? 0).ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
                break;

            case "click":
            case "double_click":
            case "right_click":
            case "middle_click":
            {
                var btn = action switch
                {
                    "right_click" => "3",
                    "middle_click" => "2",
                    _ => (step.Button ?? "left").Trim().ToLowerInvariant() switch { "right" => "3", "middle" => "2", _ => "1" }
                };
                var clicks = action == "double_click" ? 2 : Math.Clamp(step.Clicks ?? 1, 1, 3);
                if (screenX.HasValue && screenY.HasValue)
                {
                    await RunProcessAsync("xdotool", ["mousemove", screenX.Value.ToString(CultureInfo.InvariantCulture), screenY.Value.ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
                }
                await RunProcessAsync("xdotool", ["click", "--repeat", clicks.ToString(CultureInfo.InvariantCulture), "--delay", "45", btn], ct).ConfigureAwait(false);
                break;
            }

            case "drag":
            {
                var x1 = screenX ?? throw new ArgumentException("drag requires fromX/fromY.");
                var y1 = screenY ?? throw new ArgumentException("drag requires fromX/fromY.");
                var x2 = toScreenX ?? throw new ArgumentException("drag requires toX/toY.");
                var y2 = toScreenY ?? throw new ArgumentException("drag requires toX/toY.");
                var btn = (step.Button ?? "left").Trim().ToLowerInvariant() switch { "right" => "3", "middle" => "2", _ => "1" };
                await RunProcessAsync("xdotool", ["mousemove", x1.ToString(CultureInfo.InvariantCulture), y1.ToString(CultureInfo.InvariantCulture), "mousedown", btn, "mousemove", "--sync", x2.ToString(CultureInfo.InvariantCulture), y2.ToString(CultureInfo.InvariantCulture), "mouseup", btn], ct).ConfigureAwait(false);
                break;
            }

            case "mousewheel":
            {
                if (screenX.HasValue && screenY.HasValue)
                {
                    await RunProcessAsync("xdotool", ["mousemove", screenX.Value.ToString(CultureInfo.InvariantCulture), screenY.Value.ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
                }
                if (step.DeltaY is { } dy && dy != 0)
                {
                    var btn = dy > 0 ? "4" : "5";
                    await RunProcessAsync("xdotool", ["click", "--repeat", Math.Abs(WheelSteps(dy)).ToString(CultureInfo.InvariantCulture), btn], ct).ConfigureAwait(false);
                }
                if (step.DeltaX is { } dx && dx != 0)
                {
                    var btn = dx > 0 ? "7" : "6";
                    await RunProcessAsync("xdotool", ["click", "--repeat", Math.Abs(WheelSteps(dx)).ToString(CultureInfo.InvariantCulture), btn], ct).ConfigureAwait(false);
                }
                break;
            }

            case "text_input":
            {
                await RunProcessAsync("xdotool", ["type", "--clearmodifiers", "--delay", "12", "--", step.Text ?? string.Empty], ct).ConfigureAwait(false);
                if (step.PressEnter)
                {
                    await RunProcessAsync("xdotool", ["key", "Return"], ct).ConfigureAwait(false);
                }
                break;
            }

            case "hotkey":
            {
                if (string.IsNullOrWhiteSpace(step.Keys)) throw new ArgumentException("hotkey requires keys.");
                var mapped = string.Join('+', step.Keys.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(MapX11Key));
                await RunProcessAsync("xdotool", ["key", "--clearmodifiers", mapped], ct).ConfigureAwait(false);
                break;
            }

            default:
                throw new ArgumentException($"Unsupported input action '{step.Action}'.");
        }
    }

    public void ReleaseAllInput()
    {
        if (!IsWayland() && CommandExists("xdotool"))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RunProcessAsync("xdotool", ["mouseup", "1", "mouseup", "2", "mouseup", "3", "keyup", "ctrl", "keyup", "alt", "keyup", "shift", "keyup", "super"], CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            });
        }
    }

    public async Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct)
    {
        if (IsWayland() || !CommandExists("xdotool")) throw new NotSupportedException("Global cursor coordinates are unavailable.");
        try
        {
            var output = await RunProcessAsync("xdotool", ["getmouselocation", "--shell"], ct).ConfigureAwait(false);
            int x = 0, y = 0;
            foreach (var line in output.Split('\n'))
            {
                if (line.StartsWith("X=", StringComparison.Ordinal))
                    _ = int.TryParse(line[2..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out x);
                else if (line.StartsWith("Y=", StringComparison.Ordinal))
                    _ = int.TryParse(line[2..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
            }
            return (x, y);
        }
        catch (InvalidOperationException ex)
        {
            throw new NotSupportedException("Global cursor coordinates are unavailable.", ex);
        }
    }

    public async Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
    {
        if (IsWayland())
        {
            await WaylandInputAsync(new ComputerActionStep { Action = "move" }, x, y, ct).ConfigureAwait(false);
            return;
        }
        if (!CommandExists("xdotool")) return;
        await RunProcessAsync("xdotool", ["mousemove", x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
    }

    public async Task<string?> GetFocusedWindowIdAsync(CancellationToken ct)
    {
        if (IsWayland()) return (await WaylandWindowsAsync(null, null, false, ct).ConfigureAwait(false)).FocusedWindowId;
        try
        {
            if (CommandExists("xdotool"))
                return NormalizeHexId(await RunProcessAsync("xdotool", ["getactivewindow"], ct).ConfigureAwait(false));
            if (CommandExists("xprop"))
            {
                var value = await RunProcessAsync("xprop", ["-root", "_NET_ACTIVE_WINDOW"], ct).ConfigureAwait(false);
                var index = value.LastIndexOf("0x", StringComparison.OrdinalIgnoreCase);
                if (index >= 0) return NormalizeHexId(value[index..]);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { }
        return null;
    }

    public async Task<string> ReadClipboardTextAsync(CancellationToken ct)
    {
        if (IsWayland() && CommandExists("wl-paste"))
        {
            return await RunProcessAsync("wl-paste", ["--no-newline"], ct).ConfigureAwait(false);
        }
        if (CommandExists("xclip"))
        {
            return await RunProcessAsync("xclip", ["-selection", "clipboard", "-o"], ct).ConfigureAwait(false);
        }
        if (CommandExists("xsel"))
        {
            return await RunProcessAsync("xsel", ["--clipboard", "--output"], ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException("Linux clipboard read requires 'wl-paste', 'xclip', or 'xsel'.");
    }

    public async Task WriteClipboardTextAsync(string text, CancellationToken ct)
    {
        string tool;
        string[] args;
        if (IsWayland() && CommandExists("wl-copy"))
        {
            tool = "wl-copy";
            args = [];
        }
        else if (CommandExists("xclip"))
        {
            tool = "xclip";
            args = ["-selection", "clipboard", "-i"];
        }
        else if (CommandExists("xsel"))
        {
            tool = "xsel";
            args = ["--clipboard", "--input"];
        }
        else
        {
            throw new InvalidOperationException("Linux clipboard write requires 'wl-copy', 'xclip', or 'xsel'.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = tool,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start {tool}.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var stop = timeout.Token.Register(static state => TryKill((Process)state!), proc);
        await proc.StandardInput.WriteAsync((text ?? string.Empty).AsMemory(), timeout.Token).ConfigureAwait(false);
        proc.StandardInput.Close();
        await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        if (proc.ExitCode != 0) throw new InvalidOperationException($"Clipboard command {tool} failed.");
    }

    public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct) =>
        Task.FromResult(false);

    public async Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
    {
        var op = (windowOp ?? string.Empty).Trim().ToLowerInvariant();
        if (IsWayland())
        {
            var verb = op switch { "restore" => "focus", "minimize" or "maximize" or "close" => op, _ => null };
            if (verb is null) return false;
            await WaylandWindowAsync(windowId, verb, ct).ConfigureAwait(false);
            return true;
        }
        windowId = NormalizeHexId(windowId);
        if (op == "minimize" && CommandExists("xdotool"))
        {
            await RunProcessAsync("xdotool", ["windowminimize", windowId], ct).ConfigureAwait(false);
            return true;
        }
        if (op is "maximize" or "restore" && CommandExists("wmctrl"))
        {
            var change = op == "maximize" ? "add" : "remove";
            await RunProcessAsync("wmctrl", ["-ir", windowId, "-b", change + ",maximized_vert,maximized_horz"], ct).ConfigureAwait(false);
            if (op == "restore") await RunProcessAsync("wmctrl", ["-ia", windowId], ct).ConfigureAwait(false);
            return true;
        }
        if (op == "close" && CommandExists("wmctrl"))
        {
            await RunProcessAsync("wmctrl", ["-ic", windowId], ct).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    private static string MapX11Key(string token) => token.Trim().ToUpperInvariant() switch
    {
        "CTRL" or "CONTROL" => "ctrl",
        "ALT" or "OPTION" => "alt",
        "SHIFT" => "shift",
        "WIN" or "SUPER" or "META" or "CMD" or "COMMAND" => "super",
        "ENTER" or "RETURN" => "Return",
        "ESC" or "ESCAPE" => "Escape",
        "TAB" => "Tab",
        "SPACE" or "SPACEBAR" => "space",
        "BACKSPACE" or "BS" => "BackSpace",
        "DELETE" or "DEL" => "Delete",
        "HOME" => "Home",
        "END" => "End",
        "PAGEUP" or "PGUP" => "Page_Up",
        "PAGEDOWN" or "PGDN" => "Page_Down",
        "LEFT" or "ARROWLEFT" => "Left",
        "RIGHT" or "ARROWRIGHT" => "Right",
        "UP" or "ARROWUP" => "Up",
        "DOWN" or "ARROWDOWN" => "Down",
        var key when key.Length > 1 && key[0] == 'F' && int.TryParse(key.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 35 => key,
        _ => token.Trim().ToLowerInvariant()
    };

    private static string ResolveLinuxProcessName(int pid)
    {
        try
        {
            var commPath = string.Create(CultureInfo.InvariantCulture, $"/proc/{pid}/comm");
            if (File.Exists(commPath)) return File.ReadAllText(commPath).Trim();
        }
        catch { }
        return string.Empty;
    }

    private static bool SameWindow(string left, string right) => IsWayland()
        ? string.Equals(left, right, StringComparison.OrdinalIgnoreCase)
        : string.Equals(NormalizeHexId(left), NormalizeHexId(right), StringComparison.Ordinal);

    private static string NormalizeHexId(string id)
    {
        var trimmed = id.Trim();
        var hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        if (!uint.TryParse(hex ? trimmed[2..] : trimmed, hex ? NumberStyles.HexNumber : NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value == 0)
            throw new ArgumentException("Expected a nonzero X11 window ID.");
        return string.Create(CultureInfo.InvariantCulture, $"0x{value:X}");
    }

    private static bool CommandExists(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (File.Exists(Path.Combine(dir, name))) return true;
        }
        return false;
    }

    private static async Task<string> RunProcessAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct, string? input = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
        using var stop = timeout.Token.Register(static state => TryKill((Process)state!), proc);
        if (input is not null) await proc.StandardInput.WriteAsync(input.AsMemory(), timeout.Token).ConfigureAwait(false);
        proc.StandardInput.Close();
        await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{fileName} exited with code {proc.ExitCode}: {stderr.Trim()}"));
        }
        return stdout;
    }

    [GeneratedRegex(@"^(?<name>\S+)\s+connected\s+(?<primary>primary\s+)?(?<w>\d+)x(?<h>\d+)(?<x>[+-]\d+)(?<y>[+-]\d+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex XrandrMonitorRegex();
}
