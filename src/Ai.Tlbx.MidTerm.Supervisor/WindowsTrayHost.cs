using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ai.Tlbx.MidTerm.Supervisor;

/// <summary>
/// Ultra-lightweight Native AOT Win32 system tray icon (`tlbx tray`).
/// Uses raw Shell_NotifyIconW + CreatePopupMenu (~2 MB RAM, zero WPF/WinForms/WebView2).
/// Left-click opens tlbx in the default browser; right-click shows status, copy URL, restart, and hide.
/// </summary>
[SupportedOSPlatform("windows")]
internal static unsafe partial class WindowsTrayHost
{
    private const uint WM_APP = 0x8000;
    private const uint WM_TRAYICON = WM_APP + 1;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_COMMAND = 0x0111;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_GRAYED = 0x00000001;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTALIGN = 0x0008;
    private const uint TPM_BOTTOMALIGN = 0x0020;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_NONOTIFY = 0x0080;

    private const uint CF_UNICODETEXT = 13;
    private const uint GMEM_MOVEABLE = 0x0002;

    private const uint ID_OPEN = 1001;
    private const uint ID_STATUS = 1002;
    private const uint ID_COPY_URL = 1003;
    private const uint ID_RESTART = 1004;
    private const uint ID_QUIT = 1005;

    private static string s_installRoot = AppContext.BaseDirectory;
    private static nint s_hwnd;
    private static nint s_icon;
    private static uint s_taskbarCreatedMsg;

    public static int Run(string installRoot)
    {
        if (!OperatingSystem.IsWindows())
        {
            return 1;
        }

        DesktopIntegration.DetachConsoleIfWindows();

        using var singleInstance = new Mutex(initiallyOwned: true, name: @"Local\tlbx-tray-host", out var createdNew);
        if (!createdNew)
        {
            return 0;
        }

        s_installRoot = installRoot;
        var hInstance = GetModuleHandleW(null);
        s_taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");

        const string className = "TlbxTrayWindowClass";
        fixed (char* pClassName = className)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &WndProc,
                hInstance = hInstance,
                lpszClassName = pClassName
            };
            if (RegisterClassExW(&wc) == 0)
            {
                return 1;
            }

            s_hwnd = CreateWindowExW(
                0, pClassName, pClassName, 0,
                0, 0, 0, 0,
                0, 0, hInstance, null);
        }

        if (s_hwnd == 0)
        {
            return 1;
        }

        s_icon = LoadTrayIcon();
        AddTrayIcon();

        try
        {
            MSG msg;
            while (GetMessageW(&msg, 0, 0, 0) > 0)
            {
                _ = TranslateMessage(&msg);
                _ = DispatchMessageW(&msg);
            }
            return 0;
        }
        finally
        {
            RemoveTrayIcon();
            if (s_icon != 0)
            {
                _ = DestroyIcon(s_icon);
                s_icon = 0;
            }
            if (s_hwnd != 0)
            {
                _ = DestroyWindow(s_hwnd);
                s_hwnd = 0;
            }
        }
    }

    private static nint LoadTrayIcon()
    {
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            nint smallIcon = 0;
            if (ExtractIconExW(exePath, 0, null, &smallIcon, 1) > 0 && smallIcon != 0)
            {
                return smallIcon;
            }
        }

        // Fallback to standard application icon (IDI_APPLICATION = 32512).
        return LoadIconW(0, (char*)32512);
    }

    private static void AddTrayIcon()
    {
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = s_hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = s_icon
        };
        const string tip = "tlbx — Click to open";
        for (var i = 0; i < tip.Length && i < 127; i++)
        {
            nid.szTip[i] = tip[i];
        }
        _ = Shell_NotifyIconW(NIM_ADD, &nid);
    }

    private static void RemoveTrayIcon()
    {
        if (s_hwnd == 0) return;
        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = s_hwnd,
            uID = 1
        };
        _ = Shell_NotifyIconW(NIM_DELETE, &nid);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_TRAYICON)
        {
            var mouseMsg = (uint)(lParam & 0xFFFF);
            if (mouseMsg is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            {
                _ = Task.Run(() => DesktopIntegration.RunOpenAsync(s_installRoot, static _ => { }));
                return 0;
            }

            if (mouseMsg is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                ShowContextMenu(hWnd);
                return 0;
            }
        }
        else if (s_taskbarCreatedMsg != 0 && msg == s_taskbarCreatedMsg)
        {
            AddTrayIcon();
            return 0;
        }
        else if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return 0;
        }
        else if (msg == WM_COMMAND)
        {
            HandleMenuCommand((uint)(wParam & 0xFFFF));
            return 0;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static void ShowContextMenu(nint hWnd)
    {
        var (running, version, url) = DesktopIntegration.ProbeStatusAsync().GetAwaiter().GetResult();
        var menu = CreatePopupMenu();
        if (menu == 0) return;

        try
        {
            var statusLabel = running
                ? $"Status: Running ({version ?? "online"})"
                : "Status: Stopped";

            _ = AppendMenuW(menu, MF_STRING, ID_OPEN, $"Open tlbx ({url})");
            _ = SetMenuDefaultItem(menu, ID_OPEN, 0);
            _ = AppendMenuW(menu, MF_SEPARATOR, 0, null);
            _ = AppendMenuW(menu, MF_STRING | MF_GRAYED, ID_STATUS, statusLabel);
            _ = AppendMenuW(menu, MF_STRING, ID_COPY_URL, "Copy URL");
            _ = AppendMenuW(menu, MF_STRING, ID_RESTART, running ? "Restart tlbx" : "Start tlbx");
            _ = AppendMenuW(menu, MF_SEPARATOR, 0, null);
            _ = AppendMenuW(menu, MF_STRING, ID_QUIT, "Hide Tray Icon");

            _ = SetForegroundWindow(hWnd);
            POINT pt;
            _ = GetCursorPos(&pt);
            var cmd = TrackPopupMenuEx(
                menu,
                TPM_RIGHTALIGN | TPM_BOTTOMALIGN | TPM_RETURNCMD | TPM_NONOTIFY,
                pt.X, pt.Y, hWnd, 0);
            if (cmd != 0)
            {
                HandleMenuCommand(cmd, url);
            }
        }
        finally
        {
            _ = DestroyMenu(menu);
        }
    }

    private static void HandleMenuCommand(uint cmd, string? cachedUrl = null)
    {
        switch (cmd)
        {
            case ID_OPEN:
                _ = Task.Run(() => DesktopIntegration.RunOpenAsync(s_installRoot, static _ => { }));
                break;
            case ID_COPY_URL:
                CopyToClipboard(cachedUrl ?? DesktopIntegration.ResolveConfiguredUrl());
                break;
            case ID_RESTART:
                _ = Task.Run(() => DesktopIntegration.TryRestartServiceOrDaemon(s_installRoot));
                break;
            case ID_QUIT:
                PostQuitMessage(0);
                break;
        }
    }

    private static void CopyToClipboard(string text)
    {
        if (!OpenClipboard(s_hwnd))
        {
            return;
        }

        try
        {
            _ = EmptyClipboard();
            var bytes = (nuint)((text.Length + 1) * sizeof(char));
            var hGlobal = GlobalAlloc(GMEM_MOVEABLE, bytes);
            if (hGlobal == 0) return;

            var ptr = (char*)GlobalLock(hGlobal);
            if (ptr is null)
            {
                _ = GlobalFree(hGlobal);
                return;
            }

            try
            {
                text.AsSpan().CopyTo(new Span<char>(ptr, text.Length));
                ptr[text.Length] = '\0';
            }
            finally
            {
                _ = GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(CF_UNICODETEXT, hGlobal) == 0)
            {
                _ = GlobalFree(hGlobal);
            }
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public delegate* unmanaged[Stdcall]<nint, uint, nuint, nint, nint> lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public char* lpszMenuName;
        public char* lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        public fixed char szTip[128];
        public uint dwState;
        public uint dwStateMask;
        public fixed char szInfo[256];
        public uint uTimeoutOrVersion;
        public fixed char szInfoTitle[64];
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint GetModuleHandleW(string? lpModuleName);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint RegisterWindowMessageW(string lpString);

    [LibraryImport("user32.dll")]
    private static partial ushort RegisterClassExW(WNDCLASSEXW* lpwcx);

    [LibraryImport("user32.dll")]
    private static partial nint CreateWindowExW(
        uint dwExStyle, char* lpClassName, char* lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, void* lpParam);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int GetMessageW(MSG* lpMsg, nint hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TranslateMessage(MSG* lpMsg);

    [LibraryImport("user32.dll")]
    private static partial nint DispatchMessageW(MSG* lpMsg);

    [LibraryImport("user32.dll")]
    private static partial nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [LibraryImport("user32.dll")]
    private static partial void PostQuitMessage(int nExitCode);

    [LibraryImport("user32.dll")]
    private static partial nint LoadIconW(nint hInstance, char* lpIconName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyIcon(nint hIcon);

    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ExtractIconExW(string lpszFile, int nIconIndex, nint* phiconLarge, nint* phiconSmall, uint nIcons);

    [LibraryImport("shell32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool Shell_NotifyIconW(uint dwMessage, NOTIFYICONDATAW* lpData);

    [LibraryImport("user32.dll")]
    private static partial nint CreatePopupMenu();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyMenu(nint hMenu);

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AppendMenuW(nint hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetMenuDefaultItem(nint hMenu, uint uItem, uint fByPos);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(POINT* lpPoint);

    [LibraryImport("user32.dll")]
    private static partial uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hWnd, nint lptpm);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenClipboard(nint hWndNewOwner);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseClipboard();

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool EmptyClipboard();

    [LibraryImport("user32.dll")]
    private static partial nint SetClipboardData(uint uFormat, nint hMem);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [LibraryImport("kernel32.dll")]
    private static partial void* GlobalLock(nint hMem);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalUnlock(nint hMem);

    [LibraryImport("kernel32.dll")]
    private static partial nint GlobalFree(nint hMem);
}
