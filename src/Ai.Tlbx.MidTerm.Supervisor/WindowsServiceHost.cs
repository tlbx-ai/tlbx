using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Ai.Tlbx.MidTerm.Supervisor;

/// <summary>
/// Minimal Native-AOT Windows Service Control Manager (SCM) host with zero external dependencies.
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsServiceHost
{
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceStartPending = 0x00000002;
    private const uint ServiceStopPending = 0x00000003;
    private const uint ServiceRunning = 0x00000004;
    private const uint ServiceStopped = 0x00000001;
    private const uint ServiceAcceptStop = 0x00000001;
    private const uint ServiceAcceptShutdown = 0x00000004;
    private const uint ServiceControlStop = 0x00000001;
    private const uint ServiceControlInterrogate = 0x00000004;
    private const uint ServiceControlShutdown = 0x00000005;

    private static Func<CancellationToken, Task<int>>? s_runAsync;
    private static CancellationTokenSource? s_stopCts;
    private static nint s_statusHandle;
    private static string s_serviceName = "tlbx";
    private static ServiceMainDelegate? s_serviceMainDelegate;
    private static ServiceControlHandlerExDelegate? s_controlHandlerDelegate;

    public static bool TryRunAsService(string serviceName, Func<CancellationToken, Task<int>> runAsync)
    {
        s_serviceName = string.IsNullOrWhiteSpace(serviceName) ? "tlbx" : serviceName;
        s_runAsync = runAsync;
        s_serviceMainDelegate = ServiceMain;

        var namePtr = Marshal.StringToHGlobalUni(s_serviceName);
        try
        {
            var table = new ServiceTableEntry[2];
            table[0] = new ServiceTableEntry
            {
                ServiceName = namePtr,
                ServiceProc = Marshal.GetFunctionPointerForDelegate(s_serviceMainDelegate)
            };
            table[1] = default;

            return StartServiceCtrlDispatcherW(table);
        }
        finally
        {
            Marshal.FreeHGlobal(namePtr);
        }
    }

    private static void ServiceMain(uint argc, nint argv)
    {
        s_controlHandlerDelegate = ServiceControlHandler;
        s_statusHandle = RegisterServiceCtrlHandlerExW(
            s_serviceName,
            Marshal.GetFunctionPointerForDelegate(s_controlHandlerDelegate),
            0);
        if (s_statusHandle == 0)
        {
            return;
        }

        ReportStatus(ServiceStartPending, 0, 5000);
        s_stopCts = new CancellationTokenSource();
        ReportStatus(ServiceRunning, 0, 0);

        var exitCode = 0;
        try
        {
            if (s_runAsync is not null)
            {
                exitCode = s_runAsync(s_stopCts.Token).GetAwaiter().GetResult();
            }
        }
        catch
        {
            exitCode = 1;
        }
        finally
        {
            s_stopCts.Dispose();
            s_stopCts = null;
            ReportStatus(ServiceStopped, (uint)exitCode, 0);
        }
    }

    private static uint ServiceControlHandler(uint control, uint eventType, nint eventData, nint context)
    {
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                ReportStatus(ServiceStopPending, 0, 10000);
                try { s_stopCts?.Cancel(); } catch { }
                return 0;
            case ServiceControlInterrogate:
                return 0;
            default:
                return 120; // ERROR_CALL_NOT_IMPLEMENTED
        }
    }

    private static void ReportStatus(uint currentState, uint win32ExitCode, uint waitHint)
    {
        if (s_statusHandle == 0)
        {
            return;
        }

        var status = new ServiceStatus
        {
            ServiceType = ServiceWin32OwnProcess,
            CurrentState = currentState,
            ControlsAccepted = currentState == ServiceRunning ? ServiceAcceptStop | ServiceAcceptShutdown : 0,
            Win32ExitCode = win32ExitCode,
            ServiceSpecificExitCode = 0,
            CheckPoint = 0,
            WaitHint = waitHint
        };
        SetServiceStatus(s_statusHandle, ref status);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainDelegate(uint argc, nint argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ServiceControlHandlerExDelegate(uint control, uint eventType, nint eventData, nint context);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public nint ServiceName;
        public nint ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] serviceTable);

    [LibraryImport("advapi32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint RegisterServiceCtrlHandlerExW(string serviceName, nint handlerProc, nint context);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetServiceStatus(nint statusHandle, ref ServiceStatus status);
}
