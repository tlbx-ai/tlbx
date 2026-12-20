#if WINDOWS
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

[SupportedOSPlatform("windows")]
internal static partial class WindowsComputerUseNative
{
    private const int SM_XVIRTUALSCREEN = 76;
    private const int SM_YVIRTUALSCREEN = 77;
    private const int SM_CXVIRTUALSCREEN = 78;
    private const int SM_CYVIRTUALSCREEN = 79;

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;

    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const int DWMWA_CLOAKED = 14;

    private const int SW_RESTORE = 9;
    private const int SW_MAXIMIZE = 3;
    private const int SW_MINIMIZE = 6;
    private const uint WM_CLOSE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_SHOWWINDOW = 0x0040;

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_HWHEEL = 0x1000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int WHEEL_DELTA = 120;

    private delegate bool EnumMonitorsDelegate(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);
    private delegate bool EnumWindowsDelegate(nint hWnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nuint dwExtraInfo;
    }

    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleBitmap(nint hdc, int nWidth, int nHeight);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint hObject);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int width, int height, nint hdcSrc, int xSrc, int ySrc, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFO lpbmi, uint usage);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, EnumMonitorsDelegate lpfnEnum, nint dwData);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfoW(nint hMonitor, ref MONITORINFOEX lpmi);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsDelegate lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hWnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextW(nint hWnd, char[] lpString, int nMaxCount);
    [DllImport("user32.dll")] private static extern int GetWindowTextLengthW(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hWnd, char[] lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint hObject);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, char[] lpExeName, ref uint lpdwSize);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out RECT pvAttribute, int cbAttribute);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern bool SetProcessDpiAwarenessContext(nint value);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint hWndNewOwner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint uFormat);
    [DllImport("user32.dll")] private static extern nint SetClipboardData(uint uFormat, nint hMem);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint hMem);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint hMem);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint hMem);
    [DllImport("user32.dll")] internal static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(nint hWnd, int id);
    [DllImport("user32.dll")] private static extern int GetMessageW(out MSG lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_NOREPEAT = 0x4000;
    private const uint VK_ESCAPE = 0x1B;
    private const uint WM_HOTKEY = 0x0312;
    private const uint WM_QUIT = 0x0012;

    private static int _dpiAwareInitialized;

    private static void EnsureDpiAware()
    {
        if (Interlocked.Exchange(ref _dpiAwareInitialized, 1) == 0)
        {
            try
            {
                // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = -4
                SetProcessDpiAwarenessContext((nint)(-4));
            }
            catch
            {
                // Best-effort
            }
        }
    }

    internal static List<ComputerMonitorInfo> GetMonitors()
    {
        EnsureDpiAware();
        var monitors = new List<ComputerMonitorInfo>();
        var idx = 0;
        EnumDisplayMonitors(nint.Zero, nint.Zero, (nint hMon, nint hdcMon, ref RECT rcMon, nint dwData) =>
        {
            var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfoW(hMon, ref info))
            {
                var scale = 1.0;
                try
                {
                    if (GetDpiForMonitor(hMon, 0, out var dpiX, out _) == 0 && dpiX > 0)
                    {
                        scale = Math.Round(dpiX / 96.0, 2);
                    }
                }
                catch { }

                monitors.Add(new ComputerMonitorInfo
                {
                    Index = idx++,
                    Name = info.szDevice ?? string.Create(CultureInfo.InvariantCulture, $"DISPLAY{idx}"),
                    IsPrimary = (info.dwFlags & 1) != 0,
                    Bounds = ToRect(info.rcMonitor),
                    WorkArea = ToRect(info.rcWork),
                    ScaleFactor = scale
                });
            }
            return true;
        }, nint.Zero);

        if (monitors.Count == 0)
        {
            monitors.Add(new ComputerMonitorInfo
            {
                Index = 0,
                Name = "PRIMARY",
                IsPrimary = true,
                Bounds = GetVirtualScreenRect(),
                WorkArea = GetVirtualScreenRect(),
                ScaleFactor = 1.0
            });
        }

        return monitors;
    }

    internal static ComputerWindowsResponse ListWindows(string? titleContains, string? processName, bool includeMinimized)
    {
        EnsureDpiAware();
        var monitors = GetMonitors();
        var fg = GetForegroundWindow();
        var windows = new List<ComputerWindowInfo>();
        var zOrder = 0;

        EnumWindows((hwnd, lParam) =>
        {
            if (!IsWindowVisible(hwnd)) return true;

            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                return true;
            }

            var isMinimized = IsIconic(hwnd);
            if (isMinimized && !includeMinimized)
            {
                return true;
            }

            var titleLen = GetWindowTextLengthW(hwnd);
            if (titleLen <= 0)
            {
                return true;
            }

            var titleBuf = new char[titleLen + 1];
            var readLen = GetWindowTextW(hwnd, titleBuf, titleBuf.Length);
            var title = readLen > 0 ? new string(titleBuf, 0, readLen).Trim() : string.Empty;
            if (string.IsNullOrEmpty(title))
            {
                return true;
            }

            if (!string.IsNullOrWhiteSpace(titleContains) &&
                !title.Contains(titleContains, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            var procName = ResolveProcessName(pid);
            if (!string.IsNullOrWhiteSpace(processName) &&
                !procName.Contains(processName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var bounds = GetEffectiveWindowRect(hwnd);
            if (!isMinimized && (bounds.Width <= 1 || bounds.Height <= 1))
            {
                return true;
            }

            var classBuf = new char[256];
            var classLen = GetClassNameW(hwnd, classBuf, classBuf.Length);
            var className = classLen > 0 ? new string(classBuf, 0, classLen) : null;

            windows.Add(new ComputerWindowInfo
            {
                Id = FormatWindowId(hwnd),
                Title = title,
                ProcessName = procName,
                Pid = unchecked((int)pid),
                ClassName = className,
                Bounds = bounds,
                IsVisible = true,
                IsMinimized = isMinimized,
                IsMaximized = IsZoomed(hwnd),
                IsFocused = hwnd == fg,
                MonitorIndex = FindMonitorIndex(monitors, bounds),
                ZOrder = zOrder++
            });
            return true;
        }, nint.Zero);

        return new ComputerWindowsResponse
        {
            Platform = "windows",
            FocusedWindowId = fg != nint.Zero ? FormatWindowId(fg) : null,
            Windows = windows
        };
    }

    internal static ComputerWindowInfo? ActivateWindow(string windowId, bool restore, bool maximize, ComputerRect? bounds)
    {
        EnsureDpiAware();
        var hwnd = ParseWindowId(windowId);
        if (hwnd == nint.Zero || !IsWindow(hwnd))
        {
            throw new ArgumentException($"Window '{windowId}' was not found.");
        }

        if (maximize)
        {
            ShowWindow(hwnd, SW_MAXIMIZE);
        }
        else if (restore && IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

        if (bounds is not null && bounds.Width > 0 && bounds.Height > 0)
        {
            SetWindowPos(hwnd, nint.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, SWP_NOZORDER | SWP_SHOWWINDOW);
        }

        var fg = GetForegroundWindow();
        if (fg != hwnd)
        {
            var fgThread = fg != nint.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            var targetThread = GetWindowThreadProcessId(hwnd, out _);
            var currentThread = GetCurrentThreadId();
            var attachedFg = false;
            var attachedTarget = false;
            try
            {
                if (fgThread != 0 && fgThread != currentThread) attachedFg = AttachThreadInput(currentThread, fgThread, true);
                if (targetThread != 0 && targetThread != currentThread) attachedTarget = AttachThreadInput(currentThread, targetThread, true);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attachedTarget) AttachThreadInput(currentThread, targetThread, false);
                if (attachedFg) AttachThreadInput(currentThread, fgThread, false);
            }
        }

        Thread.Sleep(60);
        return DescribeWindow(hwnd);
    }

    internal static void LaunchApp(string command, string? arguments, string? workingDirectory)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new ArgumentException("launch_app requires command.");
        }

        var psi = new ProcessStartInfo
        {
            FileName = command.Trim(),
            Arguments = arguments ?? string.Empty,
            UseShellExecute = true
        };
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            psi.WorkingDirectory = workingDirectory;
        }
        using var proc = Process.Start(psi);
    }

    internal static int CaptureByteCount(int width, int height)
    {
        if (width <= 0 || height <= 0 || (long)width * height > 64L * 1024 * 1024)
            throw new InvalidOperationException("Capture exceeds the 64 megapixel limit or has invalid dimensions. Select a smaller area.");
        return width * height * 4;
    }

    internal static RawScreenCapture Capture(int? monitorIndex, string? windowId, bool activateFirst, ComputerRect? region)
    {
        EnsureDpiAware();
        if (!string.IsNullOrWhiteSpace(windowId))
        {
            var hwnd = ParseWindowId(windowId);
            if (hwnd == nint.Zero || !IsWindow(hwnd))
            {
                throw new ArgumentException($"Window '{windowId}' was not found.");
            }

            if (activateFirst)
            {
                ActivateWindow(windowId, restore: true, maximize: false, bounds: null);
            }

            var winRect = GetEffectiveWindowRect(hwnd);
            if (winRect.Width <= 0 || winRect.Height <= 0)
            {
                throw new InvalidOperationException($"Window '{windowId}' has zero size (it may be minimized; pass activateWindow:true).");
            }

            var winTitle = GetWindowTitle(hwnd);
            _ = CaptureByteCount(winRect.Width, winRect.Height);
            var rgba = CaptureWindowRgba(hwnd, winRect);
            var screenBounds = winRect;

            if (region is not null && region.Width > 0 && region.Height > 0)
            {
                var clamped = new ComputerRect
                {
                    X = Math.Clamp(region.X, 0, Math.Max(0, winRect.Width - 1)),
                    Y = Math.Clamp(region.Y, 0, Math.Max(0, winRect.Height - 1)),
                    Width = Math.Clamp(region.Width, 1, Math.Max(1, winRect.Width - Math.Clamp(region.X, 0, Math.Max(0, winRect.Width - 1)))),
                    Height = Math.Clamp(region.Height, 1, Math.Max(1, winRect.Height - Math.Clamp(region.Y, 0, Math.Max(0, winRect.Height - 1))))
                };
                rgba = ComputerUseImageProcessor.CropRgba(rgba, winRect.Width, winRect.Height, clamped);
                screenBounds = new ComputerRect
                {
                    X = winRect.X + clamped.X,
                    Y = winRect.Y + clamped.Y,
                    Width = clamped.Width,
                    Height = clamped.Height
                };
            }

            return new RawScreenCapture(rgba, screenBounds.Width, screenBounds.Height, screenBounds, FormatWindowId(hwnd), winTitle);
        }

        ComputerRect captureRect;
        if (region is not null && region.Width > 0 && region.Height > 0)
        {
            captureRect = region;
        }
        else if (monitorIndex is { } mIdx)
        {
            var monitors = GetMonitors();
            var mon = monitors.FirstOrDefault(m => m.Index == mIdx)
                ?? throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"Monitor index {mIdx} not found (available: 0..{Math.Max(0, monitors.Count - 1)})."));
            captureRect = mon.Bounds;
        }
        else
        {
            captureRect = GetVirtualScreenRect();
        }

        _ = CaptureByteCount(captureRect.Width, captureRect.Height);
        var screenRgba = CaptureScreenRectRgba(captureRect);
        return new RawScreenCapture(screenRgba, captureRect.Width, captureRect.Height, captureRect, null, null);
    }

    internal static void ExecuteInputStep(ComputerActionStep step, int? screenX, int? screenY, int? toScreenX, int? toScreenY, CancellationToken ct)
    {
        EnsureDpiAware();
        var action = (step.Action ?? string.Empty).Trim().ToLowerInvariant();
        switch (action)
        {
            case "move":
                MoveMouseAbsolute(screenX ?? 0, screenY ?? 0);
                break;

            case "click":
            case "double_click":
            case "right_click":
            case "middle_click":
            {
                var button = action switch
                {
                    "right_click" => "right",
                    "middle_click" => "middle",
                    _ => (step.Button ?? "left").Trim().ToLowerInvariant()
                };
                var clicks = action == "double_click" ? 2 : Math.Clamp(step.Clicks ?? 1, 1, 3);
                var modifiers = ParseModifiers(step.Modifiers);
                PressModifiers(modifiers, keyUp: false);
                try
                {
                    if (screenX.HasValue && screenY.HasValue)
                    {
                        MoveMouseAbsolute(screenX.Value, screenY.Value);
                    }
                    for (var i = 0; i < clicks; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        MouseButton(button, down: true);
                        Thread.Sleep(20);
                        MouseButton(button, down: false);
                        if (i + 1 < clicks) Thread.Sleep(45);
                    }
                }
                finally
                {
                    PressModifiers(modifiers, keyUp: true);
                }
                break;
            }

            case "drag":
            {
                var x1 = screenX ?? throw new ArgumentException("drag requires fromX/fromY.");
                var y1 = screenY ?? throw new ArgumentException("drag requires fromX/fromY.");
                var x2 = toScreenX ?? throw new ArgumentException("drag requires toX/toY.");
                var y2 = toScreenY ?? throw new ArgumentException("drag requires toX/toY.");
                var button = (step.Button ?? "left").Trim().ToLowerInvariant();
                var durationMs = Math.Clamp(step.DurationMs ?? 220, 20, 5000);
                var steps = Math.Clamp(step.Steps ?? 12, 2, 100);
                var modifiers = ParseModifiers(step.Modifiers);
                PressModifiers(modifiers, keyUp: false);
                MoveMouseAbsolute(x1, y1);
                Thread.Sleep(25);
                MouseButton(button, down: true);
                try
                {
                    var delayPerStep = Math.Max(5, durationMs / steps);
                    for (var i = 1; i <= steps; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var t = (double)i / steps;
                        var ix = (int)Math.Round(x1 + ((x2 - x1) * t));
                        var iy = (int)Math.Round(y1 + ((y2 - y1) * t));
                        MoveMouseAbsolute(ix, iy);
                        Thread.Sleep(delayPerStep);
                    }
                }
                finally
                {
                    MouseButton(button, down: false);
                    PressModifiers(modifiers, keyUp: true);
                }
                break;
            }

            case "draw_path":
            {
                var pts = step.Points;
                if (pts is null || pts.Count < 2)
                {
                    throw new ArgumentException("draw_path requires at least 2 points [[x,y], ...].");
                }
                var button = (step.Button ?? "left").Trim().ToLowerInvariant();
                var segSteps = Math.Clamp(step.Steps ?? 6, 1, 40);
                var delayPerStep = Math.Clamp(step.DurationMs ?? 4, 1, 50);
                var offX = screenX ?? 0;
                var offY = screenY ?? 0;
                MoveMouseAbsolute(pts[0][0] + offX, pts[0][1] + offY);
                Thread.Sleep(20);
                MouseButton(button, down: true);
                try
                {
                    for (var p = 1; p < pts.Count; p++)
                    {
                        var x1 = pts[p - 1][0] + offX;
                        var y1 = pts[p - 1][1] + offY;
                        var x2 = pts[p][0] + offX;
                        var y2 = pts[p][1] + offY;
                        for (var s = 1; s <= segSteps; s++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var t = (double)s / segSteps;
                            MoveMouseAbsolute((int)Math.Round(x1 + ((x2 - x1) * t)), (int)Math.Round(y1 + ((y2 - y1) * t)));
                            Thread.Sleep(delayPerStep);
                        }
                    }
                }
                finally
                {
                    MouseButton(button, down: false);
                }
                break;
            }

            case "mousewheel":
            {
                if (screenX.HasValue && screenY.HasValue)
                {
                    MoveMouseAbsolute(screenX.Value, screenY.Value);
                    Thread.Sleep(15);
                }
                if (step.DeltaY is { } dy && dy != 0)
                {
                    SendWheel(dy * WHEEL_DELTA, horizontal: false);
                }
                if (step.DeltaX is { } dx && dx != 0)
                {
                    SendWheel(dx * WHEEL_DELTA, horizontal: true);
                }
                break;
            }

            case "text_input":
            {
                var text = step.Text ?? string.Empty;
                SendUnicodeText(text, ct);
                if (step.PressEnter)
                {
                    SendKeyCombo("Enter");
                }
                break;
            }

            case "hotkey":
            {
                if (string.IsNullOrWhiteSpace(step.Keys))
                {
                    throw new ArgumentException("hotkey requires keys (e.g. 'Ctrl+Shift+P', 'Alt+F4', 'Enter').");
                }
                SendKeyCombo(step.Keys);
                break;
            }

            default:
                throw new ArgumentException($"Unsupported input action '{step.Action}'.");
        }
    }

    internal static void ReleaseAllInput()
    {
        try
        {
            var inputs = new List<INPUT>
            {
                MouseInput(0, 0, 0, MOUSEEVENTF_LEFTUP),
                MouseInput(0, 0, 0, MOUSEEVENTF_RIGHTUP),
                MouseInput(0, 0, 0, MOUSEEVENTF_MIDDLEUP)
            };
            ushort[] mods = [0x11, 0x10, 0x12, 0x5B, 0x5C]; // Ctrl, Shift, Alt, LWin, RWin
            foreach (var vk in mods)
            {
                inputs.Add(KeyInput(vk, 0, KEYEVENTF_KEYUP));
            }
            _ = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
        }
        catch { }
    }

    private static byte[] CaptureWindowRgba(nint hwnd, ComputerRect winRect)
    {
        var hdcScreen = GetDC(nint.Zero);
        if (hdcScreen == nint.Zero) throw new InvalidOperationException("GetDC(0) failed.");
        var hdcMem = nint.Zero;
        var hBitmap = nint.Zero;
        var hOld = nint.Zero;
        try
        {
            hdcMem = CreateCompatibleDC(hdcScreen);
            hBitmap = CreateCompatibleBitmap(hdcScreen, winRect.Width, winRect.Height);
            hOld = SelectObject(hdcMem, hBitmap);

            var printed = PrintWindow(hwnd, hdcMem, PW_RENDERFULLCONTENT);
            if (!printed)
            {
                BitBlt(hdcMem, 0, 0, winRect.Width, winRect.Height, hdcScreen, winRect.X, winRect.Y, SRCCOPY | CAPTUREBLT);
            }

            return ExtractRgbaFromBitmap(hdcMem, hBitmap, winRect.Width, winRect.Height);
        }
        finally
        {
            if (hOld != nint.Zero && hdcMem != nint.Zero) SelectObject(hdcMem, hOld);
            if (hBitmap != nint.Zero) DeleteObject(hBitmap);
            if (hdcMem != nint.Zero) DeleteDC(hdcMem);
            _ = ReleaseDC(nint.Zero, hdcScreen);
        }
    }

    private static byte[] CaptureScreenRectRgba(ComputerRect rect)
    {
        var hdcScreen = GetDC(nint.Zero);
        if (hdcScreen == nint.Zero) throw new InvalidOperationException("GetDC(0) failed.");
        var hdcMem = nint.Zero;
        var hBitmap = nint.Zero;
        var hOld = nint.Zero;
        try
        {
            hdcMem = CreateCompatibleDC(hdcScreen);
            hBitmap = CreateCompatibleBitmap(hdcScreen, rect.Width, rect.Height);
            hOld = SelectObject(hdcMem, hBitmap);

            if (!BitBlt(hdcMem, 0, 0, rect.Width, rect.Height, hdcScreen, rect.X, rect.Y, SRCCOPY | CAPTUREBLT))
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"BitBlt screen capture failed (error {Marshal.GetLastWin32Error()})."));
            }

            return ExtractRgbaFromBitmap(hdcMem, hBitmap, rect.Width, rect.Height);
        }
        finally
        {
            if (hOld != nint.Zero && hdcMem != nint.Zero) SelectObject(hdcMem, hOld);
            if (hBitmap != nint.Zero) DeleteObject(hBitmap);
            if (hdcMem != nint.Zero) DeleteDC(hdcMem);
            _ = ReleaseDC(nint.Zero, hdcScreen);
        }
    }

    private static byte[] ExtractRgbaFromBitmap(nint hdc, nint hBitmap, int width, int height)
    {
        var bmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height, // top-down DIB
                biPlanes = 1,
                biBitCount = 32,
                biCompression = BI_RGB
            }
        };

        var bgra = new byte[width * height * 4];
        var lines = GetDIBits(hdc, hBitmap, 0, (uint)height, bgra, ref bmi, DIB_RGB_COLORS);
        if (lines == 0)
        {
            throw new InvalidOperationException("GetDIBits failed while reading captured bitmap.");
        }

        // Convert BGRA -> RGBA in place
        for (var i = 0; i < bgra.Length; i += 4)
        {
            (bgra[i], bgra[i + 2]) = (bgra[i + 2], bgra[i]);
            bgra[i + 3] = 255;
        }
        return bgra;
    }

    private static void MoveMouseAbsolute(int screenX, int screenY)
    {
        var vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
        var vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
        var vw = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
        var vh = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

        var normX = (int)Math.Round(((screenX - vx) * 65535.0) / Math.Max(1, vw - 1));
        var normY = (int)Math.Round(((screenY - vy) * 65535.0) / Math.Max(1, vh - 1));
        var input = new[]
        {
            MouseInput(Math.Clamp(normX, 0, 65535), Math.Clamp(normY, 0, 65535), 0, MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK)
        };
        _ = SendInput(1, input, Marshal.SizeOf<INPUT>());
    }

    private static void MouseButton(string button, bool down)
    {
        var flag = (button, down) switch
        {
            ("right", true) => MOUSEEVENTF_RIGHTDOWN,
            ("right", false) => MOUSEEVENTF_RIGHTUP,
            ("middle", true) => MOUSEEVENTF_MIDDLEDOWN,
            ("middle", false) => MOUSEEVENTF_MIDDLEUP,
            (_, true) => MOUSEEVENTF_LEFTDOWN,
            (_, false) => MOUSEEVENTF_LEFTUP
        };
        var input = new[] { MouseInput(0, 0, 0, flag) };
        _ = SendInput(1, input, Marshal.SizeOf<INPUT>());
    }

    private static void SendWheel(int delta, bool horizontal)
    {
        var input = new[]
        {
            MouseInput(0, 0, unchecked((uint)delta), horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL)
        };
        _ = SendInput(1, input, Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicodeText(string text, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (var ch in text)
        {
            ct.ThrowIfCancellationRequested();
            if (ch == '\r') continue;
            if (ch == '\n')
            {
                SendKeyCombo("Enter");
                continue;
            }
            var pair = new[]
            {
                KeyInput(0, ch, KEYEVENTF_UNICODE),
                KeyInput(0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP)
            };
            _ = SendInput(2, pair, Marshal.SizeOf<INPUT>());
        }
    }

    private static void SendKeyCombo(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            throw new ArgumentException("Hotkey combo cannot be empty.");
        }

        var vks = parts.Select(MapVirtualKey).ToList();
        var inputs = new List<INPUT>(vks.Count * 2);
        foreach (var (vk, extended) in vks)
        {
            inputs.Add(KeyInput(vk, 0, extended ? KEYEVENTF_EXTENDEDKEY : 0));
        }
        for (var i = vks.Count - 1; i >= 0; i--)
        {
            var (vk, extended) = vks[i];
            inputs.Add(KeyInput(vk, 0, KEYEVENTF_KEYUP | (extended ? KEYEVENTF_EXTENDEDKEY : 0)));
        }
        _ = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static List<(ushort Vk, bool Extended)> ParseModifiers(List<string>? modifiers)
    {
        if (modifiers is null || modifiers.Count == 0) return [];
        return modifiers.Select(MapVirtualKey).ToList();
    }

    private static void PressModifiers(List<(ushort Vk, bool Extended)> modifiers, bool keyUp)
    {
        if (modifiers.Count == 0) return;
        var inputs = new List<INPUT>(modifiers.Count);
        var order = keyUp ? Enumerable.Reverse(modifiers) : modifiers;
        foreach (var (vk, extended) in order)
        {
            var flags = (keyUp ? KEYEVENTF_KEYUP : 0u) | (extended ? KEYEVENTF_EXTENDEDKEY : 0u);
            inputs.Add(KeyInput(vk, 0, flags));
        }
        _ = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    internal static (ushort Vk, bool Extended) MapVirtualKey(string token)
    {
        var key = token.Trim().ToUpperInvariant();
        if (key.Length == 1)
        {
            var ch = key[0];
            if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
            {
                return ((ushort)ch, false);
            }
        }

        return key switch
        {
            "CTRL" or "CONTROL" or "LCTRL" => (0x11, false),
            "RCTRL" => (0xA3, true),
            "ALT" or "OPTION" or "LALT" => (0x12, false),
            "RALT" or "ALTGR" => (0xA5, true),
            "SHIFT" or "LSHIFT" => (0x10, false),
            "RSHIFT" => (0xA1, false),
            "WIN" or "LWIN" or "SUPER" or "META" or "CMD" or "COMMAND" => (0x5B, true),
            "RWIN" => (0x5C, true),
            "ENTER" or "RETURN" => (0x0D, false),
            "ESC" or "ESCAPE" => (0x1B, false),
            "TAB" => (0x09, false),
            "SPACE" or "SPACEBAR" => (0x20, false),
            "BACKSPACE" or "BS" => (0x08, false),
            "DELETE" or "DEL" => (0x2E, true),
            "INSERT" or "INS" => (0x2D, true),
            "HOME" => (0x24, true),
            "END" => (0x23, true),
            "PAGEUP" or "PGUP" => (0x21, true),
            "PAGEDOWN" or "PGDN" => (0x22, true),
            "LEFT" or "ARROWLEFT" => (0x25, true),
            "UP" or "ARROWUP" => (0x26, true),
            "RIGHT" or "ARROWRIGHT" => (0x27, true),
            "DOWN" or "ARROWDOWN" => (0x28, true),
            "PRINTSCREEN" or "PRTSC" => (0x2C, true),
            "CAPSLOCK" => (0x14, false),
            "F1" => (0x70, false),
            "F2" => (0x71, false),
            "F3" => (0x72, false),
            "F4" => (0x73, false),
            "F5" => (0x74, false),
            "F6" => (0x75, false),
            "F7" => (0x76, false),
            "F8" => (0x77, false),
            "F9" => (0x78, false),
            "F10" => (0x79, false),
            "F11" => (0x7A, false),
            "F12" => (0x7B, false),
            "PLUS" => (0xBB, false),
            "MINUS" => (0xBD, false),
            "COMMA" => (0xBC, false),
            "PERIOD" or "DOT" => (0xBE, false),
            "SLASH" => (0xBF, false),
            _ => throw new ArgumentException($"Unsupported key token '{token}' in hotkey combo.")
        };
    }

    private static INPUT MouseInput(int dx, int dy, uint data, uint flags) => new()
    {
        type = INPUT_MOUSE,
        u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } }
    };

    private static INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    private static ComputerRect GetVirtualScreenRect() => new()
    {
        X = GetSystemMetrics(SM_XVIRTUALSCREEN),
        Y = GetSystemMetrics(SM_YVIRTUALSCREEN),
        Width = Math.Max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN)),
        Height = Math.Max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN))
    };

    private static ComputerRect GetEffectiveWindowRect(nint hwnd)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT dwmRect, Marshal.SizeOf<RECT>()) == 0 &&
            dwmRect.Right > dwmRect.Left && dwmRect.Bottom > dwmRect.Top)
        {
            return ToRect(dwmRect);
        }
        return GetWindowRect(hwnd, out var rect) ? ToRect(rect) : new ComputerRect();
    }

    private static ComputerRect ToRect(RECT r) => new()
    {
        X = r.Left,
        Y = r.Top,
        Width = Math.Max(0, r.Right - r.Left),
        Height = Math.Max(0, r.Bottom - r.Top)
    };

    private static string GetWindowTitle(nint hwnd)
    {
        var len = GetWindowTextLengthW(hwnd);
        if (len <= 0) return string.Empty;
        var buf = new char[len + 1];
        var read = GetWindowTextW(hwnd, buf, buf.Length);
        return read > 0 ? new string(buf, 0, read).Trim() : string.Empty;
    }

    private static ComputerWindowInfo DescribeWindow(nint hwnd)
    {
        var monitors = GetMonitors();
        _ = GetWindowThreadProcessId(hwnd, out var pid);
        var bounds = GetEffectiveWindowRect(hwnd);
        return new ComputerWindowInfo
        {
            Id = FormatWindowId(hwnd),
            Title = GetWindowTitle(hwnd),
            ProcessName = ResolveProcessName(pid),
            Pid = unchecked((int)pid),
            Bounds = bounds,
            IsVisible = IsWindowVisible(hwnd),
            IsMinimized = IsIconic(hwnd),
            IsMaximized = IsZoomed(hwnd),
            IsFocused = GetForegroundWindow() == hwnd,
            MonitorIndex = FindMonitorIndex(monitors, bounds)
        };
    }

    private static string ResolveProcessName(uint pid)
    {
        if (pid == 0) return string.Empty;
        var handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (handle != nint.Zero)
        {
            try
            {
                var buf = new char[512];
                var size = (uint)buf.Length;
                if (QueryFullProcessImageNameW(handle, 0, buf, ref size) && size > 0)
                {
                    return Path.GetFileNameWithoutExtension(new string(buf, 0, (int)size));
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }
        try
        {
            using var p = Process.GetProcessById(unchecked((int)pid));
            return p.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static int FindMonitorIndex(List<ComputerMonitorInfo> monitors, ComputerRect bounds)
    {
        var cx = bounds.X + (bounds.Width / 2);
        var cy = bounds.Y + (bounds.Height / 2);
        foreach (var m in monitors)
        {
            if (cx >= m.Bounds.X && cx < m.Bounds.X + m.Bounds.Width &&
                cy >= m.Bounds.Y && cy < m.Bounds.Y + m.Bounds.Height)
            {
                return m.Index;
            }
        }
        return 0;
    }

    private static string FormatWindowId(nint hwnd) => string.Create(CultureInfo.InvariantCulture, $"0x{hwnd.ToInt64():X}");

    internal static bool WindowAction(string windowId, string windowOp)
    {
        var hwnd = ParseWindowId(windowId);
        if (hwnd == nint.Zero || !IsWindow(hwnd))
        {
            return false;
        }
        return (windowOp ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "close" => PostMessageW(hwnd, WM_CLOSE, 0, nint.Zero),
            "minimize" => ShowWindow(hwnd, SW_MINIMIZE),
            "maximize" => ShowWindow(hwnd, SW_MAXIMIZE),
            "restore" => ShowWindow(hwnd, SW_RESTORE),
            _ => false
        };
    }

    internal static (int X, int Y) GetCursorPosition()
    {
        EnsureDpiAware();
        return GetCursorPos(out var pt) ? (pt.X, pt.Y) : (0, 0);
    }

    internal static void SetCursorPosition(int x, int y)
    {
        EnsureDpiAware();
        _ = SetCursorPos(x, y);
    }

    internal static string? GetFocusedWindowId()
    {
        var fg = GetForegroundWindow();
        return fg != nint.Zero ? FormatWindowId(fg) : null;
    }

    internal static string ReadClipboardText()
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(nint.Zero))
            {
                try
                {
                    var handle = GetClipboardData(CF_UNICODETEXT);
                    if (handle == nint.Zero)
                    {
                        return string.Empty;
                    }
                    var ptr = GlobalLock(handle);
                    if (ptr == nint.Zero)
                    {
                        return string.Empty;
                    }
                    try
                    {
                        return Marshal.PtrToStringUni(ptr) ?? string.Empty;
                    }
                    finally
                    {
                        _ = GlobalUnlock(handle);
                    }
                }
                finally
                {
                    _ = CloseClipboard();
                }
            }
            Thread.Sleep(20);
        }
        return string.Empty;
    }

    internal static void WriteClipboardText(string text)
    {
        var value = text ?? string.Empty;
        var byteCount = (nuint)((value.Length + 1) * sizeof(char));
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(nint.Zero))
            {
                try
                {
                    _ = EmptyClipboard();
                    var hGlobal = GlobalAlloc(GMEM_MOVEABLE, byteCount);
                    if (hGlobal == nint.Zero)
                    {
                        throw new InvalidOperationException("GlobalAlloc failed while writing clipboard.");
                    }

                    var ptr = GlobalLock(hGlobal);
                    if (ptr == nint.Zero)
                    {
                        _ = GlobalFree(hGlobal);
                        throw new InvalidOperationException("GlobalLock failed while writing clipboard.");
                    }

                    try
                    {
                        Marshal.Copy(value.ToCharArray(), 0, ptr, value.Length);
                        Marshal.WriteInt16(ptr, value.Length * sizeof(char), 0);
                    }
                    finally
                    {
                        _ = GlobalUnlock(hGlobal);
                    }

                    if (SetClipboardData(CF_UNICODETEXT, hGlobal) == nint.Zero)
                    {
                        _ = GlobalFree(hGlobal);
                        throw new InvalidOperationException("SetClipboardData failed.");
                    }
                    return;
                }
                finally
                {
                    _ = CloseClipboard();
                }
            }
            Thread.Sleep(20);
        }
        throw new InvalidOperationException("Could not open Windows clipboard.");
    }

    internal static nint ParseWindowId(string windowId)
    {
        var trimmed = windowId.Trim();
        if (trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return long.TryParse(trimmed[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex)
                ? (nint)hex
                : nint.Zero;
        }
        return long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec)
            ? (nint)dec
            : nint.Zero;
    }

    internal sealed class GlobalHotkeyMonitor : IDisposable
    {
        private const int HotkeyId = 0x544C; // 'TL'
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _ready = new(false);
        private uint _nativeThreadId;
        private int _disposed;

        public bool IsRegistered { get; private set; }

        public GlobalHotkeyMonitor(Action onKillHotkey)
        {
            _thread = new Thread(() =>
            {
                _nativeThreadId = GetCurrentThreadId();
                IsRegistered = RegisterHotKey(nint.Zero, HotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_ESCAPE);
                _ready.Set();
                if (!IsRegistered)
                {
                    return;
                }

                try
                {
                    while (GetMessageW(out var msg, nint.Zero, 0, 0) > 0)
                    {
                        if (msg.message == WM_HOTKEY && (int)msg.wParam == HotkeyId)
                        {
                            try
                            {
                                onKillHotkey();
                            }
                            catch
                            {
                                // Keep hotkey loop alive
                            }
                        }
                    }
                }
                finally
                {
                    _ = UnregisterHotKey(nint.Zero, HotkeyId);
                }
            })
            {
                IsBackground = true,
                Name = "tlbx-cu-hotkey"
            };
            _thread.Start();
            _ready.Wait(TimeSpan.FromSeconds(2));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (_nativeThreadId != 0)
            {
                _ = PostThreadMessageW(_nativeThreadId, WM_QUIT, 0, nint.Zero);
            }
            if (_thread.IsAlive)
            {
                _thread.Join(TimeSpan.FromSeconds(1));
            }
            _ready.Dispose();
        }
    }
}
#endif
