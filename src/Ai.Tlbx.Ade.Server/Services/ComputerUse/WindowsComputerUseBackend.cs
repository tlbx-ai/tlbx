#if WINDOWS
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

[SupportedOSPlatform("windows")]
internal sealed class WindowsComputerUseBackend(SettingsService settingsService) : IComputerUseBackend
{
    public string PlatformName => "windows";

    public async Task<List<ComputerMonitorInfo>> GetMonitorsAsync(CancellationToken ct)
    {
        if (!settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.GetMonitors();
        }

        var res = await InvokeHelperAsync(new ComputerHelperRequest { Command = "monitors" }, ct).ConfigureAwait(false);
        return res.Monitors ?? [];
    }

    public async Task<ComputerWindowsResponse> ListWindowsAsync(string? titleContains, string? processName, bool includeMinimized, CancellationToken ct)
    {
        if (!settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.ListWindows(titleContains, processName, includeMinimized);
        }

        var res = await InvokeHelperAsync(new ComputerHelperRequest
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
        if (!settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.ActivateWindow(windowId, restore, maximize, bounds);
        }

        var res = await InvokeHelperAsync(new ComputerHelperRequest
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
        if (!settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.LaunchApp(command, arguments, workingDirectory);
            return;
        }

        await InvokeHelperAsync(new ComputerHelperRequest
        {
            Command = "launch",
            CommandToLaunch = command,
            CommandArguments = arguments,
            WorkingDirectory = workingDirectory
        }, ct).ConfigureAwait(false);
    }

    public async Task<RawScreenCapture> CaptureAsync(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region, CancellationToken ct)
    {
        if (!settingsService.IsRunningAsService)
        {
            return WindowsComputerUseNative.Capture(monitorIndex, windowId, activateFirst, region);
        }

        var ipcDir = EnsureHelperIpcDirectory(settingsService);
        var tempPng = Path.Combine(ipcDir, $"tlbx-cu-cap-{Guid.NewGuid():N}.png");
        try
        {
            var res = await InvokeHelperAsync(new ComputerHelperRequest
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
        if (!settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.ExecuteInputStep(step, screenX, screenY, toScreenX, toScreenY, ct);
            return;
        }

        await InvokeHelperAsync(new ComputerHelperRequest
        {
            Command = "input",
            Step = step,
            ScreenX = screenX,
            ScreenY = screenY,
            ToScreenX = toScreenX,
            ToScreenY = toScreenY
        }, ct).ConfigureAwait(false);
    }

    public void ReleaseAllInput()
    {
        if (!settingsService.IsRunningAsService)
        {
            WindowsComputerUseNative.ReleaseAllInput();
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await InvokeHelperAsync(new ComputerHelperRequest { Command = "release" }, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        });
    }

    private async Task<ComputerHelperResponse> InvokeHelperAsync(ComputerHelperRequest req, CancellationToken ct)
    {
        var serverExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(serverExe) || !File.Exists(serverExe))
        {
            throw new InvalidOperationException("Cannot locate tlbx-server executable for Windows interactive session helper.");
        }

        var ipcDir = EnsureHelperIpcDirectory(settingsService);
        var id = Guid.NewGuid().ToString("N");
        var reqPath = Path.Combine(ipcDir, $"tlbx-cu-req-{id}.json");
        var resPath = Path.Combine(ipcDir, $"tlbx-cu-res-{id}.json");
        try
        {
            var reqJson = JsonSerializer.Serialize(req, AppJsonContext.Default.ComputerHelperRequest);
            await File.WriteAllTextAsync(reqPath, reqJson, ct).ConfigureAwait(false);

            var runAsUser = settingsService.Load().RunAsUser;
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

            var info = new DirectoryInfo(baseDir);
            if (info.LinkTarget is not null)
            {
                throw new UnauthorizedAccessException("Computer Use IPC directory cannot be a reparse point.");
            }

            var acl = info.GetAccessControl();
            acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var grants = new List<SecurityIdentifier>
            {
                new(WellKnownSidType.LocalSystemSid, null),
                new(WellKnownSidType.BuiltinAdministratorsSid, null),
                userSid ?? new SecurityIdentifier(WellKnownSidType.InteractiveSid, null)
            };
            foreach (var sid in grants)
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

    /// <summary>Invoked in the interactive user desktop session via `tlbx-server computer-use-helper req.json res.json`.</summary>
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

            response = req.Command switch
            {
                "monitors" => new ComputerHelperResponse { Success = true, Monitors = WindowsComputerUseNative.GetMonitors() },
                "windows" => ExecuteWindowsHelper(req),
                "activate" => ExecuteActivateHelper(req),
                "launch" => ExecuteLaunchHelper(req),
                "capture" => ExecuteCaptureHelper(req),
                "input" => ExecuteInputHelper(req),
                "release" => ExecuteReleaseHelper(),
                _ => new ComputerHelperResponse { Success = false, Error = $"Unknown helper command '{req.Command}'." }
            };
        }
        catch (Exception ex)
        {
            response = new ComputerHelperResponse { Success = false, Error = ex.Message };
        }

        File.WriteAllText(resPath, JsonSerializer.Serialize(response, AppJsonContext.Default.ComputerHelperResponse));
        return response.Success ? 0 : 1;
    }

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
}
#endif
