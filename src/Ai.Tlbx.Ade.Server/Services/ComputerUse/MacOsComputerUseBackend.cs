using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed class MacOsComputerUseBackend : IComputerUseBackend
{
    public string PlatformName => "macos";

#pragma warning disable CS0067
    public event Action? OnGlobalKillHotkey;
#pragma warning restore CS0067

    public async Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct)
    {
        const string jxa = """
            ObjC.import('AppKit');
            const screens = $.NSScreen.screens;
            const primaryHeight = screens.objectAtIndex(0).frame.size.height;
            const out = [];
            for (let i = 0; i < screens.count; i++) {
              const s = screens.objectAtIndex(i);
              const f = s.frame;
              const v = s.visibleFrame;
              out.push({
                index: i,
                name: ObjC.unwrap(s.localizedName) || ('Display ' + (i + 1)),
                isPrimary: i === 0,
                bounds: { x: Math.round(f.origin.x), y: Math.round(primaryHeight - f.origin.y - f.size.height), width: Math.round(f.size.width), height: Math.round(f.size.height) },
                workArea: { x: Math.round(v.origin.x), y: Math.round(primaryHeight - v.origin.y - v.size.height), width: Math.round(v.size.width), height: Math.round(v.size.height) },
                scaleFactor: Number(s.backingScaleFactor || 1)
              });
            }
            JSON.stringify(out);
            """;

        var json = await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", jxa], ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json.Trim(), AppJsonContext.Default.ListComputerMonitorInfo) ?? [];
    }

    public async Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
    {
        const string jxa = """
            ObjC.import('CoreGraphics');
            ObjC.import('AppKit');
            const frontApp = $.NSWorkspace.sharedWorkspace.frontmostApplication;
            const frontPid = frontApp ? Number(frontApp.processIdentifier) : -1;
            const raw = $.CGWindowListCopyWindowInfo($.kCGWindowListOptionOnScreenOnly | $.kCGWindowListExcludeDesktopElements, 0);
            const list = ObjC.deepUnwrap(raw) || [];
            const windows = [];
            let z = 0;
            for (const w of list) {
              const layer = Number(w.kCGWindowLayer || 0);
              if (layer !== 0) continue;
              const b = w.kCGWindowBounds || {};
              const width = Math.round(Number(b.Width || 0));
              const height = Math.round(Number(b.Height || 0));
              if (width <= 1 || height <= 1) continue;
              const owner = String(w.kCGWindowOwnerName || '');
              const title = String(w.kCGWindowName || owner || '');
              const pid = Number(w.kCGWindowOwnerPID || 0);
              const id = String(w.kCGWindowNumber || '');
              windows.push({
                id: id,
                title: title,
                processName: owner,
                pid: pid,
                bounds: { x: Math.round(Number(b.X || 0)), y: Math.round(Number(b.Y || 0)), width, height },
                isVisible: true,
                isMinimized: false,
                isMaximized: false,
                isFocused: pid === frontPid && z === 0,
                monitorIndex: 0,
                zOrder: z++
              });
            }
            JSON.stringify({ platform: 'macos', focusedWindowId: windows.find(x => x.isFocused)?.id || null, windows });
            """;

        var json = await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", jxa], ct).ConfigureAwait(false);
        var response = JsonSerializer.Deserialize(json.Trim(), AppJsonContext.Default.ComputerWindowsResponse)
            ?? new ComputerWindowsResponse { Platform = "macos" };

        if (!string.IsNullOrWhiteSpace(titleContains))
        {
            response.Windows = response.Windows
                .Where(w => w.Title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        if (!string.IsNullOrWhiteSpace(processName))
        {
            response.Windows = response.Windows
                .Where(w => w.ProcessName.Contains(processName, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
        return response;
    }

    public async Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
    {
        var list = await ListWindowsAsync(null, null, includeMinimized: true, ct).ConfigureAwait(false);
        var target = list.Windows.FirstOrDefault(w => string.Equals(w.Id, windowId.Trim(), StringComparison.Ordinal))
            ?? throw new ArgumentException($"Window '{windowId}' was not found on macOS.");

        var jxa = string.Create(CultureInfo.InvariantCulture, $$"""
            ObjC.import('AppKit');
            const app = $.NSRunningApplication.runningApplicationWithProcessIdentifier({{target.Pid}});
            if (app) { app.activateWithOptions($.NSApplicationActivateIgnoringOtherApps); }
            'ok';
            """);
        await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", jxa], ct).ConfigureAwait(false);
        await Task.Delay(80, ct).ConfigureAwait(false);
        target.IsFocused = true;
        return target;
    }

    public async Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("launch_app requires command.");
        }

        var args = new List<string> { "-a", command.Trim() };
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            args.Add("--args");
            args.AddRange(arguments.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }
        await RunProcessAsync("open", args, ct).ConfigureAwait(false);
    }

    public async Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
    {
        ComputerRect bounds;
        ComputerWindowInfo? window = null;
        if (!string.IsNullOrWhiteSpace(windowId))
        {
            if (activateFirst)
                await ActivateWindowAsync(windowId, restore: true, maximize: false, bounds: null, ct).ConfigureAwait(false);
            var list = await ListWindowsAsync(null, null, includeMinimized: false, ct).ConfigureAwait(false);
            window = list.Windows.FirstOrDefault(w => string.Equals(w.Id, windowId.Trim(), StringComparison.Ordinal))
                ?? throw new ArgumentException($"Window '{windowId}' was not found on macOS.");
            bounds = window.Bounds;
            if (region is { Width: > 0, Height: > 0 })
            {
                if (region.X < 0 || region.Y < 0 || region.X >= bounds.Width || region.Y >= bounds.Height)
                    throw new ArgumentException("Capture origin is outside the window.");
                bounds = new ComputerRect
                {
                    X = bounds.X + region.X,
                    Y = bounds.Y + region.Y,
                    Width = Math.Min(region.Width, bounds.Width - region.X),
                    Height = Math.Min(region.Height, bounds.Height - region.Y)
                };
            }
        }
        else if (region is { Width: > 0, Height: > 0 })
        {
            bounds = region;
        }
        else
        {
            var monitors = await GetMonitorsAsync(ct).ConfigureAwait(false);
            var index = monitorIndex ?? 0;
            bounds = monitors.FirstOrDefault(m => m.Index == index)?.Bounds
                ?? throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"Monitor index {index} not found."));
        }

        // Capture at nominal resolution so Retina image pixels match global input coordinates.
        // Write the encoded bytes directly to the pipe; never use the pasteboard or a screenshot file.
        var id = window is null ? 0u : uint.Parse(window.Id, CultureInfo.InvariantCulture);
        var script = string.Create(CultureInfo.InvariantCulture, $$"""
            ObjC.import('AppKit');
            ObjC.import('CoreGraphics');
            const rect = $.CGRectMake({{bounds.X}}, {{bounds.Y}}, {{bounds.Width}}, {{bounds.Height}});
            const id = {{id}};
            const mode = id ? $.kCGWindowListOptionIncludingWindow : $.kCGWindowListOptionOnScreenOnly;
            const image = $.CGWindowListCreateImage(rect, mode, id, $.kCGWindowImageNominalResolution | $.kCGWindowImageBoundsIgnoreFraming);
            if (!image) throw Error('Screen capture failed. Check macOS Screen Recording permission.');
            const rep = $.NSBitmapImageRep.alloc.initWithCGImage(image);
            const png = rep.representationUsingTypeProperties($.NSPNGFileType, $.NSDictionary.dictionary);
            $.NSFileHandle.fileHandleWithStandardOutput.writeData(png);
            """);
        var pngBytes = await UnixCaptureProcess.ReadPngAsync("osascript", ["-l", "JavaScript", "-e", script], ct).ConfigureAwait(false);
        var (rgba, w, h) = ComputerUseImageProcessor.DecodeImageToRgba(pngBytes);
        if (w != bounds.Width || h != bounds.Height)
            throw new InvalidOperationException("Screen capture size does not match the requested logical bounds.");
        return new RawScreenCapture(rgba, w, h, bounds, window?.Id, window?.Title);
    }

    public async Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
        var action = (step.Action ?? string.Empty).Trim().ToLowerInvariant();
        var script = action switch
        {
            "move" => BuildMouseJxa("move", screenX ?? 0, screenY ?? 0, 0, 0, "left", 1, 0, 0),
            "click" or "double_click" or "right_click" or "middle_click" => BuildMouseJxa(
                "click",
                screenX ?? 0,
                screenY ?? 0,
                0,
                0,
                action == "right_click" ? "right" : action == "middle_click" ? "middle" : (step.Button ?? "left"),
                action == "double_click" ? 2 : Math.Clamp(step.Clicks ?? 1, 1, 3),
                0,
                0),
            "drag" => BuildMouseJxa(
                "drag",
                screenX ?? throw new ArgumentException("drag requires fromX/fromY."),
                screenY ?? throw new ArgumentException("drag requires fromX/fromY."),
                toScreenX ?? throw new ArgumentException("drag requires toX/toY."),
                toScreenY ?? throw new ArgumentException("drag requires toX/toY."),
                step.Button ?? "left",
                1,
                Math.Clamp(step.DurationMs ?? 220, 20, 5000),
                Math.Clamp(step.Steps ?? 12, 2, 100)),
            "mousewheel" => BuildWheelJxa(screenX, screenY, step.DeltaY ?? 0, step.DeltaX ?? 0),
            "text_input" => BuildTextJxa(step.Text ?? string.Empty, step.PressEnter),
            "hotkey" => BuildHotkeyJxa(step.Keys ?? throw new ArgumentException("hotkey requires keys.")),
            _ => throw new ArgumentException($"Unsupported input action '{step.Action}'.")
        };

        await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", script], ct).ConfigureAwait(false);
    }

    public void ReleaseAllInput()
    {
        // macOS CGEvents are posted atomically per step.
    }

    public async Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct)
    {
        const string jxa = """
            ObjC.import('CoreGraphics');
            const ev = $.CGEventCreate(null);
            const pt = $.CGEventGetLocation(ev);
            Math.round(pt.x) + ',' + Math.round(pt.y);
            """;
        var output = (await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", jxa], ct).ConfigureAwait(false)).Trim();
        var parts = output.Split(',');
        if (parts.Length == 2 &&
            int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) &&
            int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
        {
            return (x, y);
        }
        return (0, 0);
    }

    public async Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
    {
        var jxa = string.Create(CultureInfo.InvariantCulture, $$"""
            ObjC.import('CoreGraphics');
            $.CGWarpMouseCursorPosition($.CGPointMake({{x}}, {{y}}));
            """);
        await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", jxa], ct).ConfigureAwait(false);
    }

    public async Task<string?> GetFocusedWindowIdAsync(CancellationToken ct)
    {
        var list = await ListWindowsAsync(null, null, includeMinimized: false, ct).ConfigureAwait(false);
        return list.FocusedWindowId;
    }

    public Task<string> ReadClipboardTextAsync(CancellationToken ct) =>
        RunProcessAsync("pbpaste", [], ct);

    public async Task WriteClipboardTextAsync(string text, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "pbcopy",
            RedirectStandardInput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start pbcopy.");
        await proc.StandardInput.WriteAsync((text ?? string.Empty).AsMemory(), ct).ConfigureAwait(false);
        proc.StandardInput.Close();
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
    }

    public async Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct)
    {
        var limit = Math.Clamp(maxNodes, 1, 120);
        var jxa = string.Create(CultureInfo.InvariantCulture, $$"""
            const se = Application('System Events');
            const front = se.processes.whose({ frontmost: true })[0];
            if (!front) { '[]'; } else {
              const win = front.windows[0];
              const items = win ? win.entireContents() : [];
              const out = [];
              for (let i = 0; i < items.length && out.length < {{limit}}; i++) {
                try {
                  const el = items[i];
                  const role = String(el.role() || '');
                  if (!/Button|TextField|CheckBox|RadioButton|PopUpButton|Link|Tab|MenuItem/i.test(role)) continue;
                  const pos = el.position();
                  const sz = el.size();
                  if (!pos || !sz || sz[0] < 6 || sz[1] < 6) continue;
                  const name = String(el.title() || el.description() || el.value() || '').trim();
                  if (!name) continue;
                  out.push({
                    mark: out.length + 1,
                    name: name.slice(0, 120),
                    controlType: role.replace(/^AX/, ''),
                    bounds: { x: Math.round(pos[0]), y: Math.round(pos[1]), width: Math.round(sz[0]), height: Math.round(sz[1]) },
                    centerX: Math.round(pos[0] + sz[0] / 2),
                    centerY: Math.round(pos[1] + sz[1] / 2),
                    isEnabled: true,
                    canInvoke: false
                  });
                } catch (e) {}
              }
              JSON.stringify(out);
            }
            """);
        try
        {
            var json = await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", jxa], ct).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json.Trim(), AppJsonContext.Default.ListComputerUiNode) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct) =>
        Task.FromResult(false);

    public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct) =>
        Task.FromResult(false);

    public async Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
    {
        var op = (windowOp ?? string.Empty).Trim().ToLowerInvariant();
        if (op == "close")
        {
            await ActivateWindowAsync(windowId, restore: false, maximize: false, bounds: null, ct).ConfigureAwait(false);
            await ExecuteInputStepAsync(new ComputerActionStep { Action = "hotkey", Keys = "Cmd+W" }, null, null, null, null, ct).ConfigureAwait(false);
            return true;
        }
        return false;
    }

    private static string BuildMouseJxa(string kind, int x1, int y1, int x2, int y2, string button, int clicks, int durationMs, int steps)
    {
        var btn = button.Trim().ToLowerInvariant();
        var (downType, upType, dragType, cgBtn) = btn switch
        {
            "right" => ("$.kCGEventRightMouseDown", "$.kCGEventRightMouseUp", "$.kCGEventRightMouseDragged", "$.kCGMouseButtonRight"),
            "middle" => ("$.kCGEventOtherMouseDown", "$.kCGEventOtherMouseUp", "$.kCGEventOtherMouseDragged", "$.kCGMouseButtonCenter"),
            _ => ("$.kCGEventLeftMouseDown", "$.kCGEventLeftMouseUp", "$.kCGEventLeftMouseDragged", "$.kCGMouseButtonLeft")
        };

        if (kind == "move")
        {
            return string.Create(CultureInfo.InvariantCulture, $$"""
                ObjC.import('CoreGraphics');
                const pt = $.CGPointMake({{x1}}, {{y1}});
                const ev = $.CGEventCreateMouseEvent(null, $.kCGEventMouseMoved, pt, $.kCGMouseButtonLeft);
                $.CGEventPost($.kCGHIDEventTap, ev);
                """);
        }

        if (kind == "drag")
        {
            var delaySec = Math.Max(0.005, (durationMs / 1000.0) / Math.Max(1, steps)).ToString("0.###", CultureInfo.InvariantCulture);
            return string.Create(CultureInfo.InvariantCulture, $$"""
                ObjC.import('CoreGraphics');
                const p0 = $.CGPointMake({{x1}}, {{y1}});
                $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventMouseMoved, p0, {{cgBtn}}));
                delay(0.02);
                $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, {{downType}}, p0, {{cgBtn}}));
                for (let i = 1; i <= {{steps}}; i++) {
                  const t = i / {{steps}};
                  const pt = $.CGPointMake({{x1}} + ({{x2}} - {{x1}}) * t, {{y1}} + ({{y2}} - {{y1}}) * t);
                  $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, {{dragType}}, pt, {{cgBtn}}));
                  delay({{delaySec}});
                }
                $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, {{upType}}, $.CGPointMake({{x2}}, {{y2}}), {{cgBtn}}));
                """);
        }

        return string.Create(CultureInfo.InvariantCulture, $$"""
            ObjC.import('CoreGraphics');
            const pt = $.CGPointMake({{x1}}, {{y1}});
            $.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventMouseMoved, pt, {{cgBtn}}));
            for (let c = 1; c <= {{clicks}}; c++) {
              const down = $.CGEventCreateMouseEvent(null, {{downType}}, pt, {{cgBtn}});
              $.CGEventSetIntegerValueField(down, $.kCGMouseEventClickState, c);
              $.CGEventPost($.kCGHIDEventTap, down);
              delay(0.02);
              const up = $.CGEventCreateMouseEvent(null, {{upType}}, pt, {{cgBtn}});
              $.CGEventSetIntegerValueField(up, $.kCGMouseEventClickState, c);
              $.CGEventPost($.kCGHIDEventTap, up);
              if (c < {{clicks}}) delay(0.04);
            }
            """);
    }

    private static string BuildWheelJxa(int? x, int? y, int deltaY, int deltaX)
    {
        var move = x.HasValue && y.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"$.CGEventPost($.kCGHIDEventTap, $.CGEventCreateMouseEvent(null, $.kCGEventMouseMoved, $.CGPointMake({x.Value}, {y.Value}), $.kCGMouseButtonLeft)); delay(0.015);")
            : string.Empty;
        return string.Create(CultureInfo.InvariantCulture, $$"""
            ObjC.import('CoreGraphics');
            {{move}}
            const ev = $.CGEventCreateScrollWheelEvent(null, $.kCGScrollEventUnitLine, 2, {{deltaY * 3}}, {{deltaX * 3}});
            $.CGEventPost($.kCGHIDEventTap, ev);
            """);
    }

    private static string BuildTextJxa(string text, bool pressEnter)
    {
        var escaped = JsonSerializer.Serialize(text, AppJsonContext.Default.String);
        var enter = pressEnter ? "se.keyCode(36);" : string.Empty;
        return $$"""
            const se = Application('System Events');
            se.keystroke({{escaped}});
            {{enter}}
            """;
    }

    private static string BuildHotkeyJxa(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var mods = new List<string>();
        string? mainKey = null;
        foreach (var raw in parts)
        {
            var token = raw.ToLowerInvariant();
            switch (token)
            {
                case "ctrl" or "control": mods.Add("control down"); break;
                case "alt" or "option": mods.Add("option down"); break;
                case "shift": mods.Add("shift down"); break;
                case "cmd" or "command" or "meta" or "win" or "super": mods.Add("command down"); break;
                default: mainKey = raw; break;
            }
        }

        var usingClause = mods.Count > 0 ? $"{{ using: [{string.Join(", ", mods.Select(m => $"'{m}'"))}] }}" : "{}";
        if (string.IsNullOrWhiteSpace(mainKey))
        {
            throw new ArgumentException($"Hotkey '{combo}' is missing a main key.");
        }

        var specialCode = MapMacKeyCode(mainKey);
        if (specialCode is { } code)
        {
            return string.Create(CultureInfo.InvariantCulture, $"Application('System Events').keyCode({code}, {usingClause});");
        }

        var keyStr = JsonSerializer.Serialize(mainKey.ToLowerInvariant(), AppJsonContext.Default.String);
        return $"Application('System Events').keystroke({keyStr}, {usingClause});";
    }

    private static int? MapMacKeyCode(string token) => token.Trim().ToUpperInvariant() switch
    {
        "ENTER" or "RETURN" => 36,
        "TAB" => 48,
        "SPACE" or "SPACEBAR" => 49,
        "BACKSPACE" or "BS" => 51,
        "ESC" or "ESCAPE" => 53,
        "DELETE" or "DEL" => 117,
        "HOME" => 115,
        "END" => 119,
        "PAGEUP" or "PGUP" => 116,
        "PAGEDOWN" or "PGDN" => 121,
        "LEFT" or "ARROWLEFT" => 123,
        "RIGHT" or "ARROWRIGHT" => 124,
        "DOWN" or "ARROWDOWN" => 125,
        "UP" or "ARROWUP" => 126,
        "F1" => 122,
        "F2" => 120,
        "F3" => 99,
        "F4" => 118,
        "F5" => 96,
        "F6" => 97,
        "F7" => 98,
        "F8" => 100,
        "F9" => 101,
        "F10" => 109,
        "F11" => 103,
        "F12" => 111,
        _ => null
    };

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
}
