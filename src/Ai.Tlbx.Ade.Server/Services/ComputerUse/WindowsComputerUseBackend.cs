#if WINDOWS
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

[SupportedOSPlatform("windows")]
internal sealed class WindowsComputerUseBackend : IComputerUseBackend, IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly SemaphoreSlim _pipeLock = new(1, 1);
    private readonly WindowsComputerUseNative.GlobalHotkeyMonitor? _userModeHotkey;

    private NamedPipeServerStream? _cmdPipe;
    private StreamReader? _cmdReader;
    private StreamWriter? _cmdWriter;
    private NamedPipeServerStream? _evtPipe;
    private CancellationTokenSource? _workerCts;
    private bool _disposed;

    public string PlatformName => "windows";

    public event Action? OnGlobalKillHotkey;

    public WindowsComputerUseBackend(SettingsService settingsService)
    {
        _settingsService = settingsService;
        if (!_settingsService.IsRunningAsService)
        {
            _userModeHotkey = new WindowsComputerUseNative.GlobalHotkeyMonitor(() =>
            {
                WindowsComputerUseNative.ReleaseAllInput();
                OnGlobalKillHotkey?.Invoke();
            });
        }
    }

    public async Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.GetMonitors();
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest { Command = "monitors" }, ct).ConfigureAwait(false);
        return res.Monitors ?? [];
    }

    public async Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.ListWindows(titleContains, processName, includeMinimized);
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "windows",
            TitleContains = titleContains,
            ProcessName = processName,
            IncludeMinimized = includeMinimized
        }, ct).ConfigureAwait(false);

        return new ComputerWindowsResponse
        {
            Platform = "windows",
            FocusedWindowId = res.FocusedWindowId,
            Windows = res.Windows ?? []
        };
    }

    public async Task<ComputerWindowInfo?> ActivateWindowAsync(string windowId, bool restore, bool maximize, ComputerRect? bounds, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.ActivateWindow(windowId, restore, maximize, bounds);
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "activate",
            WindowId = windowId,
            Restore = restore,
            Maximize = maximize,
            Bounds = bounds
        }, ct).ConfigureAwait(false);
        return res.Windows?.FirstOrDefault();
    }

    public async Task LaunchAppAsync(string command, string? arguments, string? workingDirectory, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.LaunchApp(command, arguments, workingDirectory);
            return;
        }

        await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "launch",
            CommandToLaunch = command,
            CommandArguments = arguments,
            WorkingDirectory = workingDirectory
        }, ct).ConfigureAwait(false);
    }

    public async Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.Capture(monitorIndex, windowId, activateFirst, region);
        }

        var ipcDir = EnsureHelperIpcDirectory(_settingsService);
        var tempPng = Path.Combine(ipcDir, $"tlbx-cu-cap-{Guid.NewGuid():N}.png");
        try
        {
            var res = await SendServiceCommandAsync(new ComputerHelperRequest
            {
                Command = "capture",
                MonitorIndex = monitorIndex,
                WindowId = windowId,
                ActivateWindow = activateFirst,
                Region = region,
                OutputPngPath = tempPng
            }, ct).ConfigureAwait(false);

            var pngBytes = await File.ReadAllBytesAsync(tempPng, ct).ConfigureAwait(false);
            var (rgba, w, h) = ComputerUseImageProcessor.DecodeImageToRgba(pngBytes);
            return new RawScreenCapture(rgba, w, h, res.CaptureBounds ?? new ComputerRect { Width = w, Height = h }, res.WindowId, res.WindowTitle);
        }
        finally
        {
            try { File.Delete(tempPng); } catch { }
        }
    }

    public async Task ExecuteInputStepAsync(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.ExecuteInputStep(step, screenX, screenY, toScreenX, toScreenY, ct);
            return;
        }

        await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "input",
            Step = step,
            ScreenX = screenX,
            ScreenY = screenY,
            ToScreenX = toScreenX,
            ToScreenY = toScreenY
        }, ct).ConfigureAwait(false);
    }

    public async Task<(int X, int Y)> GetCursorPositionAsync(CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.GetCursorPosition();
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest { Command = "cursor_get" }, ct).ConfigureAwait(false);
        return (res.CursorX ?? 0, res.CursorY ?? 0);
    }

    public async Task SetCursorPositionAsync(int x, int y, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.SetCursorPosition(x, y);
            return;
        }

        await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "cursor_set",
            ScreenX = x,
            ScreenY = y
        }, ct).ConfigureAwait(false);
    }

    public async Task<string?> GetFocusedWindowIdAsync(CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.GetFocusedWindowId();
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest { Command = "focused_window" }, ct).ConfigureAwait(false);
        return res.FocusedWindowId;
    }

    public async Task<string> ReadClipboardTextAsync(CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.ReadClipboardText();
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest { Command = "clipboard_read" }, ct).ConfigureAwait(false);
        return res.ClipboardText ?? string.Empty;
    }

    public async Task WriteClipboardTextAsync(string text, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.WriteClipboardText(text);
            return;
        }

        await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "clipboard_write",
            ClipboardText = text
        }, ct).ConfigureAwait(false);
    }

    public async Task<List<ComputerUiNode>> GetUiTreeAsync(string? windowId, int maxNodes, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsUiAutomation.GetUiTree(windowId, maxNodes);
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "ui_tree",
            WindowId = windowId,
            MaxNodes = maxNodes
        }, ct).ConfigureAwait(false);
        return res.UiNodes ?? [];
    }

    public async Task<bool> InvokeUiNodeAsync(string? windowId, ComputerUiNode node, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsUiAutomation.TryInvokeAtPoint(node.CenterX, node.CenterY);
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "ui_invoke",
            WindowId = windowId,
            ScreenX = node.CenterX,
            ScreenY = node.CenterY
        }, ct).ConfigureAwait(false);
        return res.Invoked;
    }

    public async Task<bool> SetUiNodeValueAsync(string? windowId, ComputerUiNode node, string value, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsUiAutomation.TrySetValueAtPoint(node.CenterX, node.CenterY, value);
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "ui_set_value",
            WindowId = windowId,
            ScreenX = node.CenterX,
            ScreenY = node.CenterY,
            Value = value
        }, ct).ConfigureAwait(false);
        return res.ValueSet;
    }

    public async Task<bool> WindowActionAsync(string windowId, string windowOp, CancellationToken ct)
    {
        if (!_settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.WindowAction(windowId, windowOp);
        }

        var res = await SendServiceCommandAsync(new ComputerHelperRequest
        {
            Command = "window_action",
            WindowId = windowId,
            WindowOp = windowOp
        }, ct).ConfigureAwait(false);
        return res.Invoked;
    }

    public void ReleaseAllInput()
    {
        if (!_settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.ReleaseAllInput();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await SendServiceCommandAsync(new ComputerHelperRequest { Command = "release" }, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _userModeHotkey?.Dispose();
        DisposeWorkerPipeNoLock();
        _pipeLock.Dispose();
    }

    private async Task<ComputerHelperResponse> SendServiceCommandAsync(ComputerHelperRequest req, CancellationToken ct)
    {
        // Fast path: persistent interactive-session Named-Pipe worker
        try
        {
            var pipeRes = await TrySendViaPersistentWorkerAsync(req, ct).ConfigureAwait(false);
            if (pipeRes is not null)
            {
                if (!pipeRes.Success)
                {
                    throw new InvalidOperationException(pipeRes.Error ?? "Interactive desktop worker reported failure.");
                }
                return pipeRes;
            }
        }
        catch (InvalidOperationException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Fall through to one-shot helper fallback
        }

        return await InvokeOneShotHelperAsync(req, ct).ConfigureAwait(false);
    }

    private async Task<ComputerHelperResponse?> TrySendViaPersistentWorkerAsync(ComputerHelperRequest req, CancellationToken ct)
    {
        await _pipeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_cmdPipe is null || !_cmdPipe.IsConnected || _cmdWriter is null || _cmdReader is null)
            {
                if (!await StartPersistentWorkerNoLockAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }
            }

            var reqJson = JsonSerializer.Serialize(req, AppJsonContext.Default.ComputerHelperRequest);
            await _cmdWriter!.WriteLineAsync(reqJson.AsMemory(), ct).ConfigureAwait(false);
            await _cmdWriter.FlushAsync(ct).ConfigureAwait(false);

            var resLine = await _cmdReader!.ReadLineAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resLine))
            {
                DisposeWorkerPipeNoLock();
                return null;
            }

            return JsonSerializer.Deserialize(resLine, AppJsonContext.Default.ComputerHelperResponse);
        }
        catch
        {
            DisposeWorkerPipeNoLock();
            return null;
        }
        finally
        {
            _pipeLock.Release();
        }
    }

    private async Task<bool> StartPersistentWorkerNoLockAsync(CancellationToken ct)
    {
        DisposeWorkerPipeNoLock();

        var serverExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(serverExe) || !File.Exists(serverExe))
        {
            return false;
        }

        var id = Guid.NewGuid().ToString("N");
        var cmdPipeName = $"tlbx-cu-cmd-{id}";
        var evtPipeName = $"tlbx-cu-evt-{id}";
        var pipeSecurity = BuildProtectedPipeSecurity(_settingsService);

        var cmdPipe = NamedPipeServerStreamAcl.Create(
            cmdPipeName,
            PipeDirection.InOut,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            65536,
            65536,
            pipeSecurity);

        var evtPipe = NamedPipeServerStreamAcl.Create(
            evtPipeName,
            PipeDirection.In,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            4096,
            4096,
            pipeSecurity);

        var workerCts = new CancellationTokenSource();
        var ipcDir = EnsureHelperIpcDirectory(_settingsService);
        var runAsUser = _settingsService.Load().RunAsUser;

        // Launch persistent interactive worker in user session in background
        _ = Task.Run(async () =>
        {
            try
            {
                await TtyHostSpawner.RunCommandAsUserAsync(
                    serverExe,
                    ["computer-use-worker", cmdPipeName, evtPipeName],
                    ipcDir,
                    runAsUser,
                    workerCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Worker exited
            }
        }, CancellationToken.None);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connectCts.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await cmdPipe.WaitForConnectionAsync(connectCts.Token).ConfigureAwait(false);
        }
        catch
        {
            workerCts.Cancel();
#pragma warning disable IDISP016 // Background tasks are cancelled and will exit on pipe close
            workerCts.Dispose();
            cmdPipe.Dispose();
            evtPipe.Dispose();
#pragma warning restore IDISP016
            return false;
        }

#pragma warning disable IDISP003, IDISP016 // Previous instances were disposed via DisposeWorkerPipeNoLock above; catch block returned early
        _cmdPipe = cmdPipe;
        _cmdReader = new StreamReader(cmdPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
        _cmdWriter = new StreamWriter(cmdPipe, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = false };
        _evtPipe = evtPipe;
        _workerCts = workerCts;
#pragma warning restore IDISP003, IDISP016

        // Start background listener for hotkey kill push events
        _ = Task.Run(async () =>
        {
            try
            {
                await evtPipe.WaitForConnectionAsync(workerCts.Token).ConfigureAwait(false);
                using var evtReader = new StreamReader(evtPipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
                while (!workerCts.IsCancellationRequested && evtPipe.IsConnected)
                {
                    var line = await evtReader.ReadLineAsync(workerCts.Token).ConfigureAwait(false);
                    if (line is null) break;
                    var msg = JsonSerializer.Deserialize(line, AppJsonContext.Default.ComputerHelperResponse);
                    if (string.Equals(msg?.PipeEvent, "hotkey_kill", StringComparison.Ordinal))
                    {
                        OnGlobalKillHotkey?.Invoke();
                    }
                }
            }
            catch
            {
                // Event pipe closed
            }
        }, CancellationToken.None);

        return true;
    }

    private void DisposeWorkerPipeNoLock()
    {
        try { _workerCts?.Cancel(); } catch { }
        try { _workerCts?.Dispose(); } catch { }
        try { _cmdWriter?.Dispose(); } catch { }
        try { _cmdReader?.Dispose(); } catch { }
        try { _cmdPipe?.Dispose(); } catch { }
        try { _evtPipe?.Dispose(); } catch { }
        _workerCts = null;
        _cmdWriter = null;
        _cmdReader = null;
        _cmdPipe = null;
        _evtPipe = null;
    }

    private async Task<ComputerHelperResponse> InvokeOneShotHelperAsync(ComputerHelperRequest req, CancellationToken ct)
    {
        var serverExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(serverExe) || !File.Exists(serverExe))
        {
            throw new InvalidOperationException("Cannot locate tlbx-server executable for Windows interactive session helper.");
        }

        var ipcDir = EnsureHelperIpcDirectory(_settingsService);
        var id = Guid.NewGuid().ToString("N");
        var reqPath = Path.Combine(ipcDir, $"tlbx-cu-req-{id}.json");
        var resPath = Path.Combine(ipcDir, $"tlbx-cu-res-{id}.json");
        try
        {
            var reqJson = JsonSerializer.Serialize(req, AppJsonContext.Default.ComputerHelperRequest);
            await File.WriteAllTextAsync(reqPath, reqJson, ct).ConfigureAwait(false);

            var runAsUser = _settingsService.Load().RunAsUser;
            var result = await TtyHostSpawner.RunCommandAsUserAsync(
                serverExe,
                ["computer-use-helper", reqPath, resPath],
                ipcDir,
                runAsUser,
                ct).ConfigureAwait(false);

            if (!File.Exists(resPath))
            {
                var detail = string.IsNullOrWhiteSpace(result.Stderr) ? result.Stdout.Trim() : result.Stderr.Trim();
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Interactive desktop helper failed (exit {result.ExitCode}): {detail}"));
            }

            var resJson = await File.ReadAllTextAsync(resPath, ct).ConfigureAwait(false);
            var response = JsonSerializer.Deserialize(resJson, AppJsonContext.Default.ComputerHelperResponse)
                ?? throw new InvalidOperationException("Interactive desktop helper returned empty response.");

            if (!response.Success)
            {
                throw new InvalidOperationException(response.Error ?? "Interactive desktop helper reported failure.");
            }

            return response;
        }
        finally
        {
            try { File.Delete(reqPath); } catch { }
            try { File.Delete(resPath); } catch { }
        }
    }

    private static PipeSecurity BuildProtectedPipeSecurity(SettingsService settingsService)
    {
        var ps = new PipeSecurity();
        foreach (var sid in ResolveAllowedSids(settingsService))
        {
            ps.AddAccessRule(new PipeAccessRule(sid, PipeAccessRights.FullControl, AccessControlType.Allow));
        }
        return ps;
    }

    private static List<SecurityIdentifier> ResolveAllowedSids(SettingsService settingsService)
    {
        var settings = settingsService.Load();
        SecurityIdentifier? userSid = null;
        if (!string.IsNullOrWhiteSpace(settings.RunAsUserSid))
        {
            try { userSid = new SecurityIdentifier(settings.RunAsUserSid); } catch { }
        }
        if (userSid is null && !string.IsNullOrWhiteSpace(settings.RunAsUser))
        {
            try { userSid = (SecurityIdentifier)new NTAccount(settings.RunAsUser).Translate(typeof(SecurityIdentifier)); } catch { }
        }

        return
        [
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            userSid ?? new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)
        ];
    }

    internal static string EnsureHelperIpcDirectory(SettingsService settingsService, string subFolder = "computer-use-ipc")
    {
        var baseDir = settingsService.IsRunningAsService
            ? Path.Combine(settingsService.SettingsDirectory, subFolder)
            : Path.Combine(Path.GetTempPath(), subFolder);

        Directory.CreateDirectory(baseDir);
        if (!settingsService.IsRunningAsService)
        {
            return baseDir;
        }

        try
        {
            var info = new DirectoryInfo(baseDir);
            if (info.LinkTarget is not null)
            {
                throw new UnauthorizedAccessException("Computer Use IPC directory cannot be a reparse point.");
            }

            var acl = info.GetAccessControl();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            foreach (var sid in ResolveAllowedSids(settingsService))
            {
                acl.SetAccessRule(new FileSystemAccessRule(
                    sid,
                    FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
            }
            info.SetAccessControl(acl);
        }
        catch
        {
            // Best-effort ACL tightening; directory remains usable if ACL call is restricted.
        }

        return baseDir;
    }

    /// <summary>Persistent interactive-session worker invoked via `tlbx-server computer-use-worker <cmdPipe> <evtPipe>`.</summary>
    internal static int RunWorkerCli(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: computer-use-worker <cmdPipeName> <evtPipeName>");
            return 1;
        }

        var cmdPipeName = args[0];
        var evtPipeName = args[1];

        try
        {
            using var cmdClient = new NamedPipeClientStream(".", cmdPipeName, PipeDirection.InOut, PipeOptions.None);
            cmdClient.Connect(5000);

            using var evtClient = new NamedPipeClientStream(".", evtPipeName, PipeDirection.Out, PipeOptions.None);
            StreamWriter? evtWriter = null;
            var evtLock = new object();
            try
            {
                evtClient.Connect(3000);
                evtWriter = new StreamWriter(evtClient, new UTF8Encoding(false), bufferSize: 1024, leaveOpen: true) { AutoFlush = true };
            }
            catch
            {
                // Event channel is optional
            }

            using var hotkey = new WindowsComputerUseNative.GlobalHotkeyMonitor(() =>
            {
                WindowsComputerUseNative.ReleaseAllInput();
                if (evtWriter is null) return;
                lock (evtLock)
                {
                    try
                    {
                        var evtJson = JsonSerializer.Serialize(
                            new ComputerHelperResponse { Success = true, PipeEvent = "hotkey_kill" },
                            AppJsonContext.Default.ComputerHelperResponse);
                        evtWriter.WriteLine(evtJson);
                    }
                    catch { }
                }
            });

            using var reader = new StreamReader(cmdClient, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 8192, leaveOpen: true);
            using var writer = new StreamWriter(cmdClient, new UTF8Encoding(false), bufferSize: 8192, leaveOpen: true) { AutoFlush = true };

            while (cmdClient.IsConnected)
            {
                var line = reader.ReadLine();
                if (line is null)
                {
                    break;
                }
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                ComputerHelperResponse response;
                try
                {
                    var req = JsonSerializer.Deserialize(line, AppJsonContext.Default.ComputerHelperRequest)
                        ?? throw new InvalidOperationException("Invalid worker request JSON.");
                    if (string.Equals(req.Command, "shutdown", StringComparison.Ordinal))
                    {
                        writer.WriteLine(JsonSerializer.Serialize(new ComputerHelperResponse { Success = true }, AppJsonContext.Default.ComputerHelperResponse));
                        break;
                    }
                    response = ExecuteHelperRequest(req);
                }
                catch (Exception ex)
                {
                    response = new ComputerHelperResponse { Success = false, Error = ex.Message };
                }

                writer.WriteLine(JsonSerializer.Serialize(response, AppJsonContext.Default.ComputerHelperResponse));
            }

            evtWriter?.Dispose();
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"computer-use-worker error: {ex.Message}");
            return 1;
        }
    }

    /// <summary>One-shot fallback helper invoked via `tlbx-server computer-use-helper req.json res.json`.</summary>
    internal static int RunHelperCli(string[] args)
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: computer-use-helper <requestJsonPath> <responseJsonPath>");
            return 1;
        }

        var reqPath = args[0];
        var resPath = args[1];
        ComputerHelperResponse response;
        try
        {
            var reqJson = File.ReadAllText(reqPath);
            var req = JsonSerializer.Deserialize(reqJson, AppJsonContext.Default.ComputerHelperRequest)
                ?? throw new InvalidOperationException("Invalid helper request JSON.");

            response = ExecuteHelperRequest(req);
        }
        catch (Exception ex)
        {
            response = new ComputerHelperResponse { Success = false, Error = ex.Message };
        }

        File.WriteAllText(resPath, JsonSerializer.Serialize(response, AppJsonContext.Default.ComputerHelperResponse));
        return response.Success ? 0 : 1;
    }

    private static ComputerHelperResponse ExecuteHelperRequest(ComputerHelperRequest req) => req.Command switch
    {
        "monitors" => new ComputerHelperResponse { Success = true, Monitors = WindowsComputerUseNative.GetMonitors() },
        "windows" => ExecuteWindowsHelper(req),
        "activate" => ExecuteActivateHelper(req),
        "launch" => ExecuteLaunchHelper(req),
        "capture" => ExecuteCaptureHelper(req),
        "input" => ExecuteInputHelper(req),
        "release" => ExecuteReleaseHelper(),
        "cursor_get" => ExecuteCursorGetHelper(),
        "cursor_set" => ExecuteCursorSetHelper(req),
        "focused_window" => new ComputerHelperResponse { Success = true, FocusedWindowId = WindowsComputerUseNative.GetFocusedWindowId() },
        "clipboard_read" => new ComputerHelperResponse { Success = true, ClipboardText = WindowsComputerUseNative.ReadClipboardText() },
        "clipboard_write" => ExecuteClipboardWriteHelper(req),
        "ui_tree" => new ComputerHelperResponse { Success = true, UiNodes = WindowsUiAutomation.GetUiTree(req.WindowId, req.MaxNodes ?? 60) },
        "ui_invoke" => new ComputerHelperResponse { Success = true, Invoked = WindowsUiAutomation.TryInvokeAtPoint(req.ScreenX ?? 0, req.ScreenY ?? 0) },
        "ui_set_value" => new ComputerHelperResponse { Success = true, ValueSet = WindowsUiAutomation.TrySetValueAtPoint(req.ScreenX ?? 0, req.ScreenY ?? 0, req.Value ?? string.Empty) },
        "window_action" => new ComputerHelperResponse { Success = true, Invoked = WindowsComputerUseNative.WindowAction(req.WindowId ?? string.Empty, req.WindowOp ?? string.Empty) },
        _ => new ComputerHelperResponse { Success = false, Error = $"Unknown helper command '{req.Command}'." }
    };

    private static ComputerHelperResponse ExecuteWindowsHelper(ComputerHelperRequest req)
    {
        var w = WindowsComputerUseNative.ListWindows(req.TitleContains, req.ProcessName, req.IncludeMinimized);
        return new ComputerHelperResponse { Success = true, FocusedWindowId = w.FocusedWindowId, Windows = w.Windows };
    }

    private static ComputerHelperResponse ExecuteActivateHelper(ComputerHelperRequest req)
    {
        var win = WindowsComputerUseNative.ActivateWindow(req.WindowId ?? string.Empty, req.Restore, req.Maximize, req.Bounds);
        return new ComputerHelperResponse { Success = true, Windows = win is not null ? [win] : [] };
    }

    private static ComputerHelperResponse ExecuteLaunchHelper(ComputerHelperRequest req)
    {
        WindowsComputerUseNative.LaunchApp(req.CommandToLaunch ?? string.Empty, req.CommandArguments, req.WorkingDirectory);
        return new ComputerHelperResponse { Success = true };
    }

    private static ComputerHelperResponse ExecuteCaptureHelper(ComputerHelperRequest req)
    {
        var cap = WindowsComputerUseNative.Capture(req.MonitorIndex, req.WindowId, req.ActivateWindow, req.Region);
        var png = ComputerUseImageProcessor.EncodePng(cap.Rgba, cap.Width, cap.Height);
        File.WriteAllBytes(req.OutputPngPath!, png);
        return new ComputerHelperResponse
        {
            Success = true,
            Width = cap.Width,
            Height = cap.Height,
            CaptureBounds = cap.ScreenBounds,
            WindowId = cap.WindowId,
            WindowTitle = cap.WindowTitle
        };
    }

    private static ComputerHelperResponse ExecuteInputHelper(ComputerHelperRequest req)
    {
        WindowsComputerUseNative.ExecuteInputStep(req.Step!, req.ScreenX, req.ScreenY, req.ToScreenX, req.ToScreenY, CancellationToken.None);
        return new ComputerHelperResponse { Success = true };
    }

    private static ComputerHelperResponse ExecuteReleaseHelper()
    {
        WindowsComputerUseNative.ReleaseAllInput();
        return new ComputerHelperResponse { Success = true };
    }

    private static ComputerHelperResponse ExecuteCursorGetHelper()
    {
        var (x, y) = WindowsComputerUseNative.GetCursorPosition();
        return new ComputerHelperResponse { Success = true, CursorX = x, CursorY = y };
    }

    private static ComputerHelperResponse ExecuteCursorSetHelper(ComputerHelperRequest req)
    {
        WindowsComputerUseNative.SetCursorPosition(req.ScreenX ?? 0, req.ScreenY ?? 0);
        return new ComputerHelperResponse { Success = true };
    }

    private static ComputerHelperResponse ExecuteClipboardWriteHelper(ComputerHelperRequest req)
    {
        WindowsComputerUseNative.WriteClipboardText(req.ClipboardText ?? string.Empty);
        return new ComputerHelperResponse { Success = true };
    }
}
#endif
