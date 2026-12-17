using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed partial class LinuxComputerUseBackend : IComputerUseBackend
{
    public string PlatformName => IsWayland() ? "linux-wayland" : "linux-x11";

#pragma warning disable CS0067
    public event Action? OnGlobalKillHotkey;
#pragma warning restore CS0067

    private static bool IsWayland() =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")) ||
        string.Equals(Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"), "wayland", StringComparison.OrdinalIgnoreCase);

    public async Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct)
    {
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
                    IsPrimary = isPrimary || idx == 1,
                    Bounds = rect,
                    WorkArea = rect,
                    ScaleFactor = 1.0
                });
            }
        }

        if (monitors.Count == 0)
        {
            monitors.Add(new ComputerMonitorInfo
            {
                Index = 0,
                Name = "default",
                IsPrimary = true,
                Bounds = new ComputerRect { X = 0, Y = 0, Width = 1920, Height = 1080 },
                WorkArea = new ComputerRect { X = 0, Y = 0, Width = 1920, Height = 1080 },
                ScaleFactor = 1.0
            });
        }
        return monitors;
    }

    public async Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
    {
        var windows = new List<ComputerWindowInfo>();
        string? focusedId = null;

        if (CommandExists("xdotool"))
        {
            try
            {
                var active = (await RunProcessAsync("xdotool", ["getactivewindow"], ct).ConfigureAwait(false)).Trim();
                if (long.TryParse(active, NumberStyles.Integer, CultureInfo.InvariantCulture, out var activeNum))
                {
                    focusedId = $"0x{activeNum:X}";
                }
            }
            catch { }
        }

        if (CommandExists("wmctrl"))
        {
            var output = await RunProcessAsync("wmctrl", ["-lpG"], ct).ConfigureAwait(false);
            var z = 0;
            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                // Format: 0x03200003  0 12345  100  200  800  600  hostname Window Title
                var parts = rawLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 9) continue;
                var id = parts[0];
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
                    IsFocused = focusedId is not null && string.Equals(NormalizeHexId(id), NormalizeHexId(focusedId), StringComparison.OrdinalIgnoreCase),
                    ZOrder = z++
                });
            }
        }
        else if (!CommandExists("xdotool"))
        {
            throw new InvalidOperationException("Linux window inventory requires 'wmctrl' or 'xdotool' to be installed.");
        }

        return new ComputerWindowsResponse
        {
            Platform = PlatformName,
            FocusedWindowId = focusedId,
            Windows = windows
        };
    }

    public async Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
    {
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
        return list.Windows.FirstOrDefault(w => string.Equals(NormalizeHexId(w.Id), NormalizeHexId(windowId), StringComparison.OrdinalIgnoreCase));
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
            var win = list.Windows.FirstOrDefault(w => string.Equals(NormalizeHexId(w.Id), NormalizeHexId(windowId), StringComparison.OrdinalIgnoreCase))
                ?? throw new ArgumentException($"Window '{windowId}' was not found on Linux.");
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

        var tempPng = Path.Combine(Path.GetTempPath(), $"tlbx-cu-linux-{Guid.NewGuid():N}.png");
        try
        {
            var capturedFull = false;
            if (IsWayland() && CommandExists("grim"))
            {
                if (targetRect is not null && targetRect.Width > 0 && targetRect.Height > 0)
                {
                    var geom = string.Create(CultureInfo.InvariantCulture, $"{targetRect.X},{targetRect.Y} {targetRect.Width}x{targetRect.Height}");
                    await RunProcessAsync("grim", ["-g", geom, tempPng], ct).ConfigureAwait(false);
                }
                else
                {
                    await RunProcessAsync("grim", [tempPng], ct).ConfigureAwait(false);
                    capturedFull = true;
                }
            }
            else if (CommandExists("scrot"))
            {
                await RunProcessAsync("scrot", ["-o", tempPng], ct).ConfigureAwait(false);
                capturedFull = true;
            }
            else if (CommandExists("maim"))
            {
                await RunProcessAsync("maim", [tempPng], ct).ConfigureAwait(false);
                capturedFull = true;
            }
            else if (CommandExists("import"))
            {
                await RunProcessAsync("import", ["-window", "root", tempPng], ct).ConfigureAwait(false);
                capturedFull = true;
            }
            else
            {
                throw new InvalidOperationException("Linux screen capture requires 'grim' (Wayland) or 'scrot'/'maim'/'import' (X11).");
            }

            var pngBytes = await File.ReadAllBytesAsync(tempPng, ct).ConfigureAwait(false);
            var (rgba, w, h) = ComputerUseImageProcessor.DecodeImageToRgba(pngBytes);
            var bounds = new ComputerRect { X = targetRect?.X ?? 0, Y = targetRect?.Y ?? 0, Width = w, Height = h };

            if (capturedFull && targetRect is not null && targetRect.Width > 0 && targetRect.Height > 0)
            {
                rgba = ComputerUseImageProcessor.CropRgba(rgba, w, h, targetRect);
                w = Math.Min(targetRect.Width, Math.Max(1, w - Math.Max(0, targetRect.X)));
                h = Math.Min(targetRect.Height, Math.Max(1, h - Math.Max(0, targetRect.Y)));
                bounds = new ComputerRect { X = targetRect.X, Y = targetRect.Y, Width = w, Height = h };
            }

            return new RawScreenCapture(rgba, w, h, bounds, resolvedWinId, resolvedWinTitle);
        }
        finally
        {
            try { File.Delete(tempPng); } catch { }
        }
    }

    public async Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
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
                    await RunProcessAsync("xdotool", ["click", "--repeat", Math.Abs(dy).ToString(CultureInfo.InvariantCulture), btn], ct).ConfigureAwait(false);
                }
                if (step.DeltaX is { } dx && dx != 0)
                {
                    var btn = dx > 0 ? "7" : "6";
                    await RunProcessAsync("xdotool", ["click", "--repeat", Math.Abs(dx).ToString(CultureInfo.InvariantCulture), btn], ct).ConfigureAwait(false);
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
        if (CommandExists("xdotool"))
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
        if (!CommandExists("xdotool")) return (0, 0);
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
        catch
        {
            return (0, 0);
        }
    }

    public async Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
    {
        if (!CommandExists("xdotool")) return;
        await RunProcessAsync("xdotool", ["mousemove", x.ToString(CultureInfo.InvariantCulture), y.ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
    }

    public async Task<string?> GetFocusedWindowIdAsync(CancellationToken ct)
    {
        if (!CommandExists("xdotool")) return null;
        try
        {
            var active = (await RunProcessAsync("xdotool", ["getactivewindow"], ct).ConfigureAwait(false)).Trim();
            if (long.TryParse(active, NumberStyles.Integer, CultureInfo.InvariantCulture, out var activeNum))
            {
                return string.Create(CultureInfo.InvariantCulture, $"0x{activeNum:X}");
            }
        }
        catch { }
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
        await proc.StandardInput.WriteAsync((text ?? string.Empty).AsMemory(), ct).ConfigureAwait(false);
        proc.StandardInput.Close();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
    }

    public Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct) =>
        Task.FromResult<List<ComputerUiNode>>([]);

    public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct) =>
        Task.FromResult(false);

    public async Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
    {
        var op = (windowOp ?? string.Empty).Trim().ToLowerInvariant();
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

    private static string NormalizeHexId(string id) =>
        id.Trim().StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            ? long.TryParse(id.Trim()[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) ? string.Create(CultureInfo.InvariantCulture, $"0x{v:X}") : id.Trim()
            : id.Trim();

    private static bool CommandExists(string name)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (File.Exists(Path.Combine(dir, name))) return true;
        }
        return false;
    }

    private static async Task<string> RunProcessAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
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
        await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        if (proc.ExitCode != 0)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"{fileName} exited with code {proc.ExitCode}: {stderr.Trim()}"));
        }
        return stdout;
    }

    [GeneratedRegex(@"^(?<name>\S+)\s+connected\s+(?<primary>primary\s+)?(?<w>\d+)x(?<h>\d+)\+(?<x>-?\d+)\+(?<y>-?\d+)", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex XrandrMonitorRegex();
}
