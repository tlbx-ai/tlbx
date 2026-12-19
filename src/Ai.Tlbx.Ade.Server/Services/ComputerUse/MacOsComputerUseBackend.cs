using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed partial class MacOsComputerUseBackend : IComputerUseBackend, IDisposable
{
    public string PlatformName => "macos";

    public event Action? OnGlobalKillHotkey;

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

        var json = await RunProcessAsync("osascript", ["-l", "JavaScript", "-"], ct, jxa).ConfigureAwait(false);
        return JsonSerializer.Deserialize(json.Trim(), AppJsonContext.Default.ListComputerMonitorInfo) ?? [];
    }

    public async Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
    {
        const string jxa = """
            ObjC.import('CoreGraphics');
            ObjC.import('AppKit');
            const frontApp = $.NSWorkspace.sharedWorkspace.frontmostApplication;
            const frontPid = frontApp ? Number(frontApp.processIdentifier) : -1;
            const raw = $.CGWindowListCopyWindowInfo((includeHidden ? $.kCGWindowListOptionAll : $.kCGWindowListOptionOnScreenOnly) | $.kCGWindowListExcludeDesktopElements, 0);
            const screens = $.NSScreen.screens, frames = [];
            const mainHeight = screens.objectAtIndex(0).frame.size.height;
            for (let i = 0; i < screens.count; i++) {
              const f = screens.objectAtIndex(i).frame;
              frames.push({ x:f.origin.x, y:mainHeight-f.origin.y-f.size.height, w:f.size.width, h:f.size.height });
            }
            let focused = false;
            const list = raw ? ObjC.deepUnwrap(ObjC.castRefToObject(raw)) : [];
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
              const visible = Boolean(w.kCGWindowIsOnscreen);
              const active = !focused && pid === frontPid && visible;
              if (active) focused = true;
              let monitor = 0, area = 0;
              for (let i = 0; i < frames.length; i++) {
                const f = frames[i];
                const overlap = Math.max(0, Math.min(b.X+width, f.x+f.w)-Math.max(b.X,f.x)) *
                                Math.max(0, Math.min(b.Y+height,f.y+f.h)-Math.max(b.Y,f.y));
                if (overlap > area) { monitor = i; area = overlap; }
              }
              windows.push({
                id: id,
                title: title,
                processName: owner,
                pid: pid,
                bounds: { x: Math.round(Number(b.X || 0)), y: Math.round(Number(b.Y || 0)), width, height },
                isVisible: visible,
                isMinimized: !visible,
                isMaximized: false,
                isFocused: active,
                monitorIndex: monitor,
                zOrder: z++
              });
            }
            JSON.stringify({ platform: 'macos', focusedWindowId: (windows.find(x => x.isFocused) || {}).id || null, windows });
            """;

        var prefix = includeMinimized ? "const includeHidden=true;\n" : "const includeHidden=false;\n";
        var json = await RunProcessAsync("osascript", ["-l", "JavaScript", "-e", prefix + jxa], ct).ConfigureAwait(false);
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

    private async Task<ComputerWindowInfo> ResolveWindowAsync(string? windowId, CancellationToken ct)
    {
        var list = await ListWindowsAsync(null, null, includeMinimized: !string.IsNullOrWhiteSpace(windowId), ct).ConfigureAwait(false);
        var id = string.IsNullOrWhiteSpace(windowId) ? list.FocusedWindowId : windowId.Trim();
        return list.Windows.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.Ordinal))
            ?? throw new ArgumentException($"macOS window '{id}' was not found.");
    }

    // System Events may omit AXWindowNumber. Fall back only to a unique match within the same process.
    private static string SelectWindow(ComputerWindowInfo target) =>
        string.Create(CultureInfo.InvariantCulture, $$"""
            ObjC.import('AppKit');
            const se = Application('System Events');
            const app = se.processes.whose({unixId: {{target.Pid}}})[0];
            const windows = app.windows();
            const wanted = {{uint.Parse(target.Id, CultureInfo.InvariantCulture)}};
            const title = {{JsonSerializer.Serialize(target.Title, AppJsonContext.Default.String)}};
            function attr(el, name) {
              try { return el.attributes.byName(name).value(); } catch (_) { return null; }
            }
            const candidates = [];
            let win = null;
            for (const w of windows) {
              const number = Number(attr(w, 'AXWindowNumber'));
              if (number === wanted) { win = w; break; }
              if (number) continue;
              const p = w.position(), s = w.size();
              if (Math.abs(p[0] - {{target.Bounds.X}}) <= 2 && Math.abs(p[1] - {{target.Bounds.Y}}) <= 2 &&
                  Math.abs(s[0] - {{target.Bounds.Width}}) <= 2 && Math.abs(s[1] - {{target.Bounds.Height}}) <= 2) candidates.push(w);
            }
            if (!win) {
              const named = candidates.filter(w => w.name() === title);
              if (named.length === 1) win = named[0];
              else if (candidates.length === 1) win = candidates[0];
            }
            if (!win) throw Error('Cannot uniquely identify the requested Accessibility window.');

            """);

    public async Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
    {
        var target = await ResolveWindowAsync(windowId, ct).ConfigureAwait(false);
        if (target.IsFocused && !maximize && bounds is null) return target;
        if (maximize)
        {
            var monitors = await GetMonitorsAsync(ct).ConfigureAwait(false);
            bounds = monitors.First(m => m.Index == target.MonitorIndex).WorkArea;
        }
        var resize = bounds is null ? string.Empty : string.Create(CultureInfo.InvariantCulture,
            $"win.position = [{bounds.X},{bounds.Y}]; win.size = [{bounds.Width},{bounds.Height}];");
        var jxa = SelectWindow(target) + $$"""
            if ({{(restore ? "true" : "false")}} && attr(win, 'AXMinimized')) win.attributes.byName('AXMinimized').value = false;
            app.frontmost = true;
            win.actions.byName('AXRaise').perform();
            {{resize}}
            """;
        await RunProcessAsync("osascript", ["-l", "JavaScript", "-"], ct, jxa).ConfigureAwait(false);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            await Task.Delay(80, ct).ConfigureAwait(false);
            var current = await ResolveWindowAsync(windowId, ct).ConfigureAwait(false);
            if (current.IsFocused && current.Pid == target.Pid) return current;
        }
        throw new InvalidOperationException($"Failed to focus macOS window '{windowId}'.");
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

        var id = window is null ? 0u : uint.Parse(window.Id, CultureInfo.InvariantCulture);
        var preamble = string.Create(CultureInfo.InvariantCulture, $$"""
            ObjC.import('AppKit');
            ObjC.import('CoreGraphics');
            const rect = $.CGRectMake({{bounds.X}}, {{bounds.Y}}, {{bounds.Width}}, {{bounds.Height}});
            const id = {{id}};
            function emit(image) {
              if (!image) throw Error('Screen capture failed. Check macOS Screen Recording permission.');
              const rep = $.NSBitmapImageRep.alloc.initWithCGImage(image);
              const png = rep.representationUsingTypeProperties($.NSPNGFileType, $.NSDictionary.dictionary);
              $.NSFileHandle.fileHandleWithStandardOutput.writeData(png);
            }

            """);
        // Run the system bridge in a separate process. Both paths stream directly into stdout.
        var legacy = preamble + """
            const mode = id ? $.kCGWindowListOptionIncludingWindow : $.kCGWindowListOptionOnScreenOnly;
            emit($.CGWindowListCreateImage(rect, mode, id, $.kCGWindowImageNominalResolution | $.kCGWindowImageBoundsIgnoreFraming));
            """;
        byte[] pngBytes;
        if (OperatingSystem.IsMacOSVersionAtLeast(15, 2))
        {
            var script = preamble + string.Create(CultureInfo.InvariantCulture, $$"""
                if (!$.NSBundle.bundleWithPath('/System/Library/Frameworks/ScreenCaptureKit.framework').load)
                  throw Error('ScreenCaptureKit is unavailable.');
                let done = false, failure = '';
                function finish(image, error) {
                  try { emit(image); } catch (e) { failure = String(e); }
                  done = true;
                }
                if (!id) {
                  $.NSClassFromString('SCScreenshotManager').captureImageInRectCompletionHandler(rect, finish);
                } else {
                  $.NSClassFromString('SCShareableContent').getShareableContentExcludingDesktopWindowsOnScreenWindowsOnlyCompletionHandler(true, true, function(content, error) {
                    try {
                      const windows = content.windows;
                      let selected = null;
                      for (let i = 0; i < windows.count; ++i) {
                        const candidate = windows.objectAtIndex(i);
                        if (Number(candidate.windowID) === id) { selected = candidate; break; }
                      }
                      if (!selected) throw Error('Requested window is no longer available.');
                      const filter = $.NSClassFromString('SCContentFilter').alloc.initWithDesktopIndependentWindow(selected);
                      const cfg = $.NSClassFromString('SCStreamConfiguration').alloc.init;
                      cfg.width = {{bounds.Width}};
                      cfg.height = {{bounds.Height}};
                      cfg.sourceRect = $.CGRectMake({{bounds.X - (window?.Bounds.X ?? 0)}}, {{bounds.Y - (window?.Bounds.Y ?? 0)}}, cfg.width, cfg.height);
                      cfg.showsCursor = false;
                      cfg.ignoreShadowsSingleWindow = true;
                      $.NSClassFromString('SCScreenshotManager').captureImageWithFilterConfigurationCompletionHandler(filter, cfg, finish);
                    } catch (e) { failure = String(e); done = true; }
                  });
                }
                const deadline = Date.now() + 4000;
                while (!done && Date.now() < deadline)
                  $.NSRunLoop.currentRunLoop.runUntilDate($.NSDate.dateWithTimeIntervalSinceNow(0.02));
                if (!done || failure) throw Error(failure || 'ScreenCaptureKit timeout.');
                void 0;
                """);
            try
            {
                pngBytes = await UnixCaptureProcess.ReadPngAsync("osascript", ["-l", "JavaScript", "-e", script], ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException) when (!ct.IsCancellationRequested)
            {
                pngBytes = await UnixCaptureProcess.ReadPngAsync("osascript", ["-l", "JavaScript", "-e", legacy], ct).ConfigureAwait(false);
            }
        }
        else
        {
            pngBytes = await UnixCaptureProcess.ReadPngAsync("osascript", ["-l", "JavaScript", "-e", legacy], ct).ConfigureAwait(false);
        }

        var (rgba, w, h) = ComputerUseImageProcessor.DecodeImageToRgba(pngBytes);
        if (w != bounds.Width || h != bounds.Height)
        {
            // ScreenCaptureKit can return native Retina pixels for a rectangle measured in points.
            if (w < bounds.Width || h < bounds.Height || (long)w * bounds.Height != (long)h * bounds.Width)
                throw new InvalidOperationException("Screen capture size does not match the requested logical bounds.");
            rgba = ComputerUseImageProcessor.ResizeRgbaBilinear(rgba, w, h, bounds.Width, bounds.Height);
        }
        return new RawScreenCapture(rgba, bounds.Width, bounds.Height, bounds, window?.Id, window?.Title);
    }

    public async Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureInputPermission();
        var action = step.Action.Trim().ToLowerInvariant();
        switch (action)
        {
            case "move" or "click" or "double_click" or "right_click" or "middle_click" or "drag" or "draw_path" or "mousewheel":
                await SendPointerAsync(action, step, screenX, screenY, toScreenX, toScreenY, ct).ConfigureAwait(false);
                break;
            case "text_input":
                SendText(step.Text ?? string.Empty, step.PressEnter, ct);
                break;
            case "hotkey":
                var script = BuildHotkeyJxa(step.Keys ?? throw new ArgumentException("hotkey requires keys."));
                await RunProcessAsync("osascript", ["-l", "JavaScript", "-"], ct, script).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentException($"Unsupported input action '{step.Action}'.");
        }
    }

    public void ReleaseAllInput()
    {
        // SendPointerAsync releases its own mouse buttons in finally, including on cancellation.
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
        try
        {
            var target = await ResolveWindowAsync(windowId, ct).ConfigureAwait(false);
            var jxa = SelectWindow(target) + ReadNodes(target, maxNodes) + "JSON.stringify(out);";
            var json = await RunProcessAsync("osascript", ["-l", "JavaScript", "-"], ct, jxa).ConfigureAwait(false);
            return JsonSerializer.Deserialize(json.Trim(), AppJsonContext.Default.ListComputerUiNode) ?? [];
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            // Accessibility can be denied independently of screen recording. Never substitute another window.
            return [];
        }
    }

    private static string ReadNodes(ComputerWindowInfo target, int maxNodes) =>
        string.Create(CultureInfo.InvariantCulture, $$"""
                const items = win.entireContents();
                const out = [], elements = [];
                for (let i = 0; i < items.length && out.length < {{Math.Clamp(maxNodes, 1, 120)}}; i++) {
                  try {
                    const el = items[i];
                    const role = String(el.role() || '');
                    if (!/Button|TextField|TextArea|CheckBox|RadioButton|ComboBox|Link|Tab|MenuItem|StaticText|Slider/i.test(role)) continue;
                    const pos = el.position(), sz = el.size();
                    if (!pos || !sz || sz[0] < 6 || sz[1] < 6) continue;
                    const centerX = Math.floor(pos[0] + sz[0] / 2), centerY = Math.floor(pos[1] + sz[1] / 2);
                    if (centerX < {{target.Bounds.X}} || centerY < {{target.Bounds.Y}} ||
                        centerX >= {{target.Bounds.X + target.Bounds.Width}} || centerY >= {{target.Bounds.Y + target.Bounds.Height}}) continue;
                    const secure = /Secure|Password/i.test(role + String(attr(el,'AXSubrole') || ''));
                    const value = secure ? '' : String(attr(el, 'AXValue') || '').trim();
                    const name = String(attr(el,'AXTitle') || attr(el,'AXDescription') || attr(el,'AXPlaceholderValue') || value || '').trim();
                    if (!name) continue;
                    let canInvoke = false, canSetValue = false;
                    try { canInvoke = el.actions.byName('AXPress').exists(); } catch (_) {}
                    try { canSetValue = !secure && /TextField|TextArea|ComboBox/.test(role) &&
                        el.attributes.byName('AXValue').settable(); } catch (_) {}
                    elements.push(el);
                    out.push({
                      canInvoke: canInvoke, canSetValue: canSetValue,
                      mark: out.length + 1,
                      name: name.slice(0, 120),
                      value: value.slice(0, 240),
                      automationId: String(attr(el,'AXIdentifier') || ''),
                      controlType: role.replace(/^AX/, ''),
                      bounds: { x: Math.round(pos[0]), y: Math.round(pos[1]), width: Math.round(sz[0]), height: Math.round(sz[1]) },
                      centerX: centerX, centerY: centerY,
                      isEnabled: attr(el,'AXEnabled') !== false
                    });
                  } catch (_) {}
                }

                """);

    public Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct) =>
        ApplyAccessibilityActionAsync(windowId, node, null, ct);

    public Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct) =>
        ApplyAccessibilityActionAsync(windowId, node, value, ct);

    private async Task<bool> ApplyAccessibilityActionAsync(string? windowId, ComputerUiNode node, string? value, CancellationToken ct)
    {
        var target = await ResolveWindowAsync(windowId, ct).ConfigureAwait(false);
        var operation = value is null
            ? "el.actions.byName('AXPress').perform();"
            : $$"""
                const newValue = {{JsonSerializer.Serialize(value, AppJsonContext.Default.String)}};
                el.attributes.byName('AXValue').value = newValue;
                if (attr(el, 'AXValue') !== newValue) throw Error('AXValue write could not be verified.');
                """;
        var script = SelectWindow(target) + ReadNodes(target, 120) + string.Create(CultureInfo.InvariantCulture, $$"""
            const matches = [];
            for (let i = 0; i < out.length; i++) {
              const item = out[i];
              if (item.centerX === {{node.CenterX}} && item.centerY === {{node.CenterY}} &&
                  item.controlType === {{JsonSerializer.Serialize(node.ControlType, AppJsonContext.Default.String)}} &&
                  item.automationId === {{JsonSerializer.Serialize(node.AutomationId ?? string.Empty, AppJsonContext.Default.String)}} &&
                  item.name === {{JsonSerializer.Serialize(node.Name, AppJsonContext.Default.String)}} &&
                  item.isEnabled && item.{{(value is null ? "canInvoke" : "canSetValue")}}) matches.push(elements[i]);
            }
            if (matches.length !== 1) throw Error('Accessibility target changed or is ambiguous. Refresh the UI tree.');
            const el = matches[0];
            {{operation}}
            'ok';
            """);
        // Do not expose a field's value to process listings, or retry ambiguous outcomes with a click.
        var result = await RunProcessAsync("osascript", ["-l", "JavaScript", "-"], ct, script).ConfigureAwait(false);
        if (!string.Equals(result.Trim(), "ok", StringComparison.Ordinal))
            throw new InvalidOperationException("macOS Accessibility action outcome unknown. Refresh the UI tree.");
        return true;
    }

    public async Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
    {
        var op = windowOp.Trim().ToLowerInvariant();
        if (op is "maximize" or "restore")
        {
            await ActivateWindowAsync(windowId, restore: true, maximize: op == "maximize", bounds: null, ct).ConfigureAwait(false);
            return true;
        }
        if (op is not ("close" or "minimize")) return false;
        var target = await ResolveWindowAsync(windowId, ct).ConfigureAwait(false);
        var script = SelectWindow(target) + (op == "close"
            ? "win.buttons.whose({subrole:'AXCloseButton'})[0].actions.byName('AXPress').perform();"
            : "win.attributes.byName('AXMinimized').value = true;");
        await RunProcessAsync("osascript", ["-l", "JavaScript", "-"], ct, script).ConfigureAwait(false);
        return true;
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

        if (mainKey.Length != 1) throw new ArgumentException("Unsupported macOS hotkey name.");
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

    private static async Task<string> RunProcessAsync(string fileName, IReadOnlyList<string> args, CancellationToken ct, string? script = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardInput = script is not null,
            StandardInputEncoding = script is null ? null : new UTF8Encoding(false),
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
        using var stop = timeout.Token.Register(static state =>
        {
            try { ((Process)state!).Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }, proc);
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = proc.StandardError.ReadToEndAsync(timeout.Token);
        if (script is not null)
        {
            await proc.StandardInput.WriteAsync(script.AsMemory(), timeout.Token).ConfigureAwait(false);
            proc.StandardInput.Close();
        }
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
