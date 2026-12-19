using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

internal sealed partial class LinuxComputerUseBackend
{
    // Use the system AT-SPI bindings in isolation. No executable files are generated,
    // no user Python startup code, pyc caches or shell, and no clipboard text in argv.
    private const string AccessibilityProbe = """
        import gi, json, sys, time
        gi.require_version('Atspi', '2.0')
        from gi.repository import Atspi as A, GLib
        A.init()
        A.set_timeout(300, 500)
        wanted, title, limit = int(sys.argv[1]), sys.argv[2], int(sys.argv[3])
        deadline = time.monotonic() + 2.0
        out = []
        def children(node, cap):
            for i in range(min(node.get_child_count(), cap)):
                if time.monotonic() > deadline:
                    raise TimeoutError()
                try:
                    child = node.get_child_at_index(i)
                    if child is not None: yield child
                except GLib.Error:
                    pass
        def bounds(node):
            r = node.get_component_iface().get_extents(A.CoordType.SCREEN)
            if r.width > 0 and r.height > 0 and min(r.x,r.y) > -100000:
                return [r.x,r.y,r.width,r.height]
        def visit(node, depth):
            if depth > 16 or len(out) >= limit or time.monotonic() > deadline: return
            try:
                role = node.get_role()
                if role == A.Role.PASSWORD_TEXT: return
                state = node.get_state_set()
                if state.contains(A.StateType.SHOWING) and state.contains(A.StateType.VISIBLE):
                    label = node.get_name()
                    if label and node.get_component_iface():
                        r = bounds(node)
                        if r: out.append([label[:256],node.get_role_name(),state.contains(A.StateType.ENABLED),*r])
                for child in children(node, 256):
                    if len(out) >= limit: break
                    visit(child, depth + 1)
            except Exception:
                pass
        try:
            for app in children(A.get_desktop(0), 256):
                try:
                    pid = app.get_process_id()
                    if wanted and wanted != pid: continue
                    for top in children(app, 128):
                        name = top.get_name() or ''
                        if not limit:
                            r = bounds(top)
                            if r: out.append([name,pid,*r])
                        elif name == title:
                            visit(top, 0)
                            print(json.dumps(out))
                            sys.exit()
                except TimeoutError:
                    break
                except Exception:
                    pass
        except TimeoutError:
            pass
        print(json.dumps(out))
        """;

    private static async Task<JsonElement> ProbeAsync(int pid, string title, int limit, CancellationToken ct)
    {
        if (!CommandExists("python3")) return default;
        try
        {
            var json = await RunProcessAsync("python3", ["-I", "-B", "-c", AccessibilityProbe,
                pid.ToString(CultureInfo.InvariantCulture), title, limit.ToString(CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
            using var document = JsonDocument.Parse(json);
            return document.RootElement.Clone();
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException or System.ComponentModel.Win32Exception)
        {
            return default; // AT-SPI is optional, screenshot OCR remains available.
        }
    }

    private static ComputerRect ReadBounds(JsonElement row, int i) => new()
    {
        X = row[i].GetInt32(), Y = row[i + 1].GetInt32(), Width = row[i + 2].GetInt32(), Height = row[i + 3].GetInt32()
    };

    public async Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct)
    {
        var list = await ListWindowsAsync(null, null, false, ct).ConfigureAwait(false);
        var win = list.Windows.FirstOrDefault(w => string.IsNullOrWhiteSpace(windowId) ? w.IsFocused : SameWindow(w.Id, windowId));
        if (win is null || win.Pid <= 0 || string.IsNullOrEmpty(win.Title) || ComputerUseService.IsProtectedWindow(win.Title, win.ProcessName))
            return [];
        var items = await ProbeAsync(win.Pid, win.Title, Math.Clamp(maxNodes, 1, 512), ct).ConfigureAwait(false);
        var nodes = new List<ComputerUiNode>();
        if (items.ValueKind != JsonValueKind.Array) return nodes;
        using var elements = items.EnumerateArray();
        foreach (var item in elements)
        {
            var b = ReadBounds(item, 3);
            var x = b.X + b.Width / 2;
            var y = b.Y + b.Height / 2;
            if (x < win.Bounds.X || y < win.Bounds.Y || x >= win.Bounds.X + win.Bounds.Width || y >= win.Bounds.Y + win.Bounds.Height)
                continue;
            nodes.Add(new ComputerUiNode
            {
                Mark = nodes.Count + 1,
                Name = item[0].GetString() ?? string.Empty,
                ControlType = item[1].GetString() ?? string.Empty,
                IsEnabled = item[2].GetBoolean(),
                Bounds = b, CenterX = x, CenterY = y
            });
        }
        return nodes;
    }

    // Only the emergency chord is grabbed, never a global stream of keystrokes.
    private const string X11Hotkey = """
        import select, sys
        from Xlib import display, X, XK, error
        d = display.Display()
        root = d.screen().root
        key = d.keysym_to_keycode(XK.string_to_keysym('Escape'))
        if not key: raise SystemExit(1)
        failure = error.CatchError()
        for mask in (0, X.LockMask, X.Mod2Mask, X.LockMask | X.Mod2Mask):
            root.grab_key(key, X.ControlMask | X.Mod1Mask | mask, False, X.GrabModeAsync, X.GrabModeAsync, onerror=failure)
        d.sync()
        if failure.get_error(): raise SystemExit(1)
        print('ready Ctrl+Alt+Esc', flush=True)
        while True:
            if not d.pending_events():
                readable, _, _ = select.select([d.fileno(), sys.stdin], [], [])
                if sys.stdin in readable: break
            event = d.next_event()
            if event.type == X.KeyPress and event.detail == key: print('stop', flush=True)
        """;

    // Bind only after explicit opt-in. A portal can remember an existing shortcut
    // across sessions. Never ask again after a declined or failed binding this run.
    private const string WaylandHotkey = """
        import sys, uuid
        from gi.repository import Gio, GLib
        bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
        dest = 'org.freedesktop.portal.Desktop'
        path = '/org/freedesktop/portal/desktop'
        iface = 'org.freedesktop.portal.GlobalShortcuts'
        key = 'tlbx-stop-computer-use'
        loop = GLib.MainLoop()
        session, request = None, None
        def quit(*args):
            loop.quit()
            return False
        def call(method, signature, *args):
            global request
            opts = {'handle_token': GLib.Variant('s', 'tlbx' + uuid.uuid4().hex)}
            if method == 'CreateSession':
                opts['session_handle_token'] = GLib.Variant('s', 'tlbx' + uuid.uuid4().hex)
            msg = GLib.Variant(signature, (*args, opts))
            handle = bus.call_sync(dest, path, iface, method, msg, GLib.VariantType.new('(o)'),
                                   Gio.DBusCallFlags.NONE, 5000, None)
            request = handle.unpack()[0]
        def update(shortcuts):
            desc = next((v.get('trigger_description', '') for k, v in shortcuts if k == key), '')
            label = ' '.join(desc.split())[:128]
            print('ready ' + label, flush=True)
        def response(conn, sender, obj, interface, signal, data):
            global session, request
            if obj != request: return
            request = None
            try:
                code, result = data.unpack()
                if code: return quit()
                if not session:
                    session = result['session_handle']
                    call('ListShortcuts', '(oa{sv})', session)
                elif any(k == key for k, v in result['shortcuts']):
                    update(result['shortcuts'])
                elif sys.argv[1] == 'bind':
                    sys.argv[1] = 'reuse'
                    shortcut = {'description': GLib.Variant('s', 'Stop tlbx Computer Use'),
                                'preferred_trigger': GLib.Variant('s', 'CTRL+ALT+Escape')}
                    call('BindShortcuts', '(oa(sa{sv})sa{sv})', session, [(key, shortcut)], '')
                else:
                    quit()
            except Exception:
                quit()
        def changed(conn, sender, obj, interface, signal, data):
            if signal == 'Closed' and obj == session: return quit()
            values = data.unpack()
            if not values or values[0] != session: return
            if signal == 'Activated' and values[1] == key: print('stop', flush=True)
            if signal == 'ShortcutsChanged': update(values[1])
        def watch(interface, signal, handler):
            bus.signal_subscribe(dest, interface, signal, None, None, Gio.DBusSignalFlags.NONE, handler)
        watch('org.freedesktop.portal.Request', 'Response', response)
        watch('org.freedesktop.portal.Session', 'Closed', changed)
        watch(iface, 'Activated', changed)
        watch(iface, 'ShortcutsChanged', changed)
        GLib.io_add_watch(sys.stdin, GLib.IO_HUP | GLib.IO_ERR | GLib.IO_IN, quit)
        call('CreateSession', '(a{sv})')
        Gio.bus_watch_name_on_connection(bus, dest, Gio.BusNameWatcherFlags.NONE, None, quit)
        GLib.timeout_add_seconds(120, lambda: quit() if request else False)
        loop.run()
        """;

    private readonly Lock _killLock = new();
    private volatile Process? _killListener;
    private bool _portalRegistrationAttempted;
    private volatile string _killHotkeyDescription = string.Empty;
    internal bool KillHotkeyArmed => _killHotkeyDescription.Length > 0;
    internal string KillHotkeyDescription => _killHotkeyDescription;

    public event Action? OnGlobalKillHotkey;
    public void SetKillHotkeyEnabled(bool enabled)
    {
        lock (_killLock)
        {
            if (!enabled)
            {
                StopKillListener();
                return;
            }
            if (_killListener is not null || !CommandExists("python3")) return;
            var wayland = IsWayland();
            if (wayland && Environment.GetEnvironmentVariable("TLBX_COMPUTER_USE_WAYLAND_SHORTCUT") != "1") return;
            try
            {
                var info = new ProcessStartInfo("python3")
                {
                    UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                    ArgumentList = { "-I", "-B", "-c", wayland ? WaylandHotkey : X11Hotkey }
                };
                if (wayland)
                {
                    info.ArgumentList.Add(_portalRegistrationAttempted ? "reuse" : "bind");
                    _portalRegistrationAttempted = true;
                }
                var proc = _killListener ??= new Process { StartInfo = info };
                proc.OutputDataReceived += (_, args) =>
                {
                    if (!ReferenceEquals(proc, _killListener)) return;
                    if (args.Data is null) _killHotkeyDescription = string.Empty;
                    else if (args.Data.StartsWith("ready ", StringComparison.Ordinal)) _killHotkeyDescription = args.Data[6..];
                    if (args.Data == "stop") OnGlobalKillHotkey?.Invoke();
                };
                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                StopKillListener();
            }
        }
    }

    public void Dispose()
    {
        lock (_killLock) StopKillListener();
    }

    private void StopKillListener()
    {
        if (_killListener is null) return;
        TryKill(_killListener);
        _killListener.Dispose();
        _killListener = null;
        _killHotkeyDescription = string.Empty;
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }
}
