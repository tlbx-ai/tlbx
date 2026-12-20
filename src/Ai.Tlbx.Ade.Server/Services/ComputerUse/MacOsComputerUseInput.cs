using System.Runtime.InteropServices;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed partial class MacOsComputerUseBackend
{
    private const string CoreGraphics = "/System/Library/Frameworks/CoreGraphics.framework/CoreGraphics";
    private readonly Lock _hotkeyGate = new();
    private Timer? _killTimer;
    private bool _killPressed;

    [LibraryImport(CoreGraphics)]
    private static partial byte CGPreflightScreenCaptureAccess();

    public void AddSetupHints(List<string> hints)
    {
        if (CGPreflightScreenCaptureAccess() == 0) hints.Add("macOS: allow Screen Recording for tlbx.");
        if (CGPreflightPostEventAccess() == 0) hints.Add("macOS: allow Accessibility for tlbx.");
        if (CGPreflightListenEventAccess() == 0) hints.Add("macOS: allow Input Monitoring for the keyboard stop shortcut.");
    }

    internal bool KillHotkeyArmed
    {
        get
        {
            lock (_hotkeyGate)
                return _killTimer is not null && CGPreflightListenEventAccess() != 0;
        }
    }

    [LibraryImport(CoreGraphics)]
    private static partial byte CGPreflightListenEventAccess();

    public void SetKillHotkeyEnabled(bool enabled)
    {
        lock (_hotkeyGate)
        {
            if (!enabled)
            {
                _killTimer?.Dispose();
                _killTimer = null;
                _killPressed = false;
                return;
            }
            _killTimer ??= new Timer(PollKillHotkey, null, 0, 40);
        }
    }

    private void PollKillHotkey(object? state)
    {
        lock (_hotkeyGate)
        {
            if (_killTimer is null) return;
            // Physical HID state only. Don't let a posted Escape trigger the kill switch.
            var pressed = CGEventSourceKeyState(1, 53) != 0 &&
                (CGEventSourceKeyState(1, 59) != 0 || CGEventSourceKeyState(1, 62) != 0) &&
                (CGEventSourceKeyState(1, 58) != 0 || CGEventSourceKeyState(1, 61) != 0);
            if (pressed == _killPressed) return;
            _killPressed = pressed;
            if (!pressed) return;
        }
        OnGlobalKillHotkey?.Invoke();
    }

    public void Dispose() => SetKillHotkeyEnabled(false);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct Point(double X, double Y);

    [LibraryImport(CoreGraphics)]
    private static partial byte CGEventSourceKeyState(int state, ushort key);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGEventCreate(nint source);

    [LibraryImport(CoreGraphics)]
    private static partial Point CGEventGetLocation(nint ev);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGEventCreateMouseEvent(nint source, uint type, Point position, uint button);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGEventCreateScrollWheelEvent2(nint source, uint unit, uint wheelCount, int y, int x, int z);

    [LibraryImport(CoreGraphics)]
    private static partial nint CGEventCreateKeyboardEvent(nint source, ushort key, byte down);

    [LibraryImport(CoreGraphics)]
    private static unsafe partial void CGEventKeyboardSetUnicodeString(nint ev, nuint count, char* characters);

    [LibraryImport(CoreGraphics)]
    private static partial void CGEventSetIntegerValueField(nint ev, uint field, long value);

    [LibraryImport(CoreGraphics)]
    private static partial void CGEventSetFlags(nint ev, ulong flags);

    [LibraryImport(CoreGraphics)]
    private static partial void CGEventPost(uint tap, nint ev);

    [LibraryImport("/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation")]
    private static partial void CFRelease(nint value);

    [LibraryImport(CoreGraphics)]
    private static partial byte CGPreflightPostEventAccess();

    private static void EnsureInputPermission()
    {
        if (CGPreflightPostEventAccess() == 0)
            throw new InvalidOperationException("macOS denied input. Grant Accessibility access to tlbx in Privacy & Security.");
    }

    private static unsafe void Post(nint ev, ulong modifiers = 0, int clicks = 0, ReadOnlySpan<char> text = default)
    {
        if (ev == 0) throw new InvalidOperationException("Failed to create a Core Graphics input event.");
        try
        {
            CGEventSetFlags(ev, modifiers);
            if (clicks > 0) CGEventSetIntegerValueField(ev, 1, clicks);
            if (!text.IsEmpty)
            {
                fixed (char* ptr = text) CGEventKeyboardSetUnicodeString(ev, (nuint)text.Length, ptr);
            }
            CGEventPost(0, ev);
        }
        finally { CFRelease(ev); }
    }

    private static void SendText(string text, bool enter, CancellationToken ct)
    {
        for (var start = 0; start < text.Length;)
        {
            ct.ThrowIfCancellationRequested();
            var length = Math.Min(20, text.Length - start);
            if (char.IsHighSurrogate(text[start + length - 1]) && start + length < text.Length) length--;
            var chunk = text.AsSpan(start, length);
            Post(CGEventCreateKeyboardEvent(0, 0, 1), text: chunk);
            Post(CGEventCreateKeyboardEvent(0, 0, 0), text: chunk);
            start += length;
        }
        if (!enter) return;
        ct.ThrowIfCancellationRequested();
        Post(CGEventCreateKeyboardEvent(0, 36, 1));
        Post(CGEventCreateKeyboardEvent(0, 36, 0));
    }

    private static async Task SendPointerAsync(string action, ComputerActionStep step, int? x, int? y, int? tx, int? ty, CancellationToken ct)
    {
        ulong flags = 0;
        foreach (var modifier in step.Modifiers ?? [])
            flags |= modifier.ToLowerInvariant() switch
            {
                "shift" => 1UL << 17, "ctrl" or "control" => 1UL << 18,
                "alt" or "option" => 1UL << 19, "cmd" or "command" or "meta" or "super" or "win" => 1UL << 20,
                _ => throw new ArgumentException("Unsupported pointer modifier.")
            };

        var button = action switch { "right_click" => "right", "middle_click" => "middle", _ => step.Button?.ToLowerInvariant() ?? "left" };
        var (down, up, drag, btn) = button switch
        {
            "left" => (1u, 2u, 6u, 0u),
            "right" => (3u, 4u, 7u, 1u),
            "middle" => (25u, 26u, 27u, 2u),
            _ => throw new ArgumentException("Unsupported mouse button.")
        };

        if (action == "draw_path" && step.Points is not { Count: >= 2 })
            throw new ArgumentException("draw_path requires at least two points.");
        if (action == "drag" && (tx is null || ty is null))
            throw new ArgumentException("drag requires toX/toY.");
        if (action is not ("mousewheel" or "draw_path") && (x is null || y is null))
            throw new ArgumentException("Pointer action requires x and y.");
        Point PathPoint(int[] p) => new((x ?? 0) + p[0], (y ?? 0) + p[1]);
        var at = action == "draw_path" ? PathPoint(step.Points![0]) : new Point(x ?? 0, y ?? 0);
        if (action != "mousewheel" || (x.HasValue && y.HasValue))
            Post(CGEventCreateMouseEvent(0, 5, at, 0), flags);
        if (action == "move") return;
        if (action == "mousewheel")
        {
            Post(CGEventCreateScrollWheelEvent2(0, 1, 2, checked((step.DeltaY ?? 0) * 3), checked((step.DeltaX ?? 0) * 3), 0), flags);
            return;
        }

        var drawing = action is "drag" or "draw_path";
        var clicks = drawing ? 1 : action == "double_click" ? 2 : Math.Clamp(step.Clicks ?? 1, 1, 3);
        for (var i = 1; i <= clicks; i++)
        {
            ct.ThrowIfCancellationRequested();
            Post(CGEventCreateMouseEvent(0, down, at, btn), flags, i);
            try
            {
                await Task.Delay(20, ct).ConfigureAwait(false);
                if (drawing)
                {
                    var from = at;
                    var count = action == "drag" ? Math.Clamp(step.Steps ?? 12, 2, 100) : step.Points!.Count - 1;
                    var delay = Math.Max(1, Math.Clamp(step.DurationMs ?? 220, 20, 5000) / count);
                    for (var j = 1; j <= count; j++)
                    {
                        ct.ThrowIfCancellationRequested();
                        at = action == "drag"
                            ? new Point(from.X + (tx!.Value - from.X) * j / count, from.Y + (ty!.Value - from.Y) * j / count)
                            : PathPoint(step.Points![j]);
                        Post(CGEventCreateMouseEvent(0, drag, at, btn), flags);
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                    }
                }
            }
            finally { Post(CGEventCreateMouseEvent(0, up, at, btn), flags, i); }
            if (i < clicks) await Task.Delay(40, ct).ConfigureAwait(false);
        }
    }

    public Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ev = CGEventCreate(0);
        if (ev == 0) throw new InvalidOperationException("Failed to read the macOS cursor position.");
        try
        {
            var point = CGEventGetLocation(ev);
            return Task.FromResult(((int)Math.Round(point.X), (int)Math.Round(point.Y)));
        }
        finally { CFRelease(ev); }
    }

    public Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureInputPermission();
        Post(CGEventCreateMouseEvent(0, 5, new Point(x, y), 0));
        return Task.CompletedTask;
    }
}
