#if WINDOWS
using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;
using Ai.Tlbx.Ade.Common.Logging;
using static Ai.Tlbx.Ade.TtyHost.Pty.ConPtyNative;

namespace Ai.Tlbx.Ade.TtyHost.Pty;

[SupportedOSPlatform("windows")]
public sealed class WindowsPty : IPtyConnection
{
    private readonly Lock _lock = new();
    private IntPtr _pseudoConsoleHandle;
    private IntPtr _processHandle;
    private IntPtr _threadHandle;
    private IntPtr _attributeList;
    private SafeFileHandle? _inputWriteHandle;
    private SafeFileHandle? _outputReadHandle;
    private FileStream? _writerStream;
    private FileStream? _readerStream;
    private bool _usesPackagedConPty;
    private bool _disposed;

    public Stream WriterStream
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _writerStream ?? throw new InvalidOperationException("Writer stream not initialized");
        }
    }

    public Stream ReaderStream
    {
        get
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _readerStream ?? throw new InvalidOperationException("Reader stream not initialized");
        }
    }

    public int Pid { get; private set; }
    public int MasterFd => -1;

    public bool IsRunning
    {
        get
        {
            if (_disposed || _processHandle == IntPtr.Zero)
            {
                return false;
            }
            try
            {
                if (GetExitCodeProcess(_processHandle, out var code))
                {
                    return code == STILL_ACTIVE;
                }
            }
            catch { }
            return false;
        }
    }

    public int? ExitCode
    {
        get
        {
            if (_processHandle == IntPtr.Zero)
            {
                return null;
            }
            try
            {
                if (GetExitCodeProcess(_processHandle, out var code))
                {
                    return code == STILL_ACTIVE ? null : (int)code;
                }
            }
            catch { }
            return null;
        }
    }

    private WindowsPty() { }

    public static WindowsPty Start(
        string app,
        string[] args,
        string workingDirectory,
        int cols,
        int rows,
        IDictionary<string, string>? environment = null)
    {
        var pty = new WindowsPty();
        try
        {
            pty.StartInternal(app, args, workingDirectory, cols, rows, environment);
            return pty;
        }
        catch
        {
            pty.Dispose();
            throw;
        }
    }

    private void StartInternal(
        string app,
        string[] args,
        string workingDirectory,
        int cols,
        int rows,
        IDictionary<string, string>? environment)
    {
        SafeFileHandle? inputReadHandle = null;
        SafeFileHandle? outputWriteHandle = null;

        try
        {
            if (!CreatePipe(out inputReadHandle, out var inputWriteHandle, IntPtr.Zero, 65536))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create input pipe");
            }
            _inputWriteHandle = inputWriteHandle;

            if (!CreatePipe(out var outputReadHandle, out outputWriteHandle, IntPtr.Zero, 65536))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create output pipe");
            }
            _outputReadHandle = outputReadHandle;

            var size = new Coord((short)cols, (short)rows);
            var hr = TryCreatePackagedPseudoConsole(size, inputReadHandle, outputWriteHandle);
            if (hr != 0)
            {
                _pseudoConsoleHandle = IntPtr.Zero;
                hr = CreatePseudoConsole(size, inputReadHandle, outputWriteHandle, 0, out _pseudoConsoleHandle);
            }
            if (hr != 0)
            {
                throw new Win32Exception(hr, "Failed to create pseudo console");
            }

            inputReadHandle.Dispose();
            inputReadHandle = null;
            outputWriteHandle.Dispose();
            outputWriteHandle = null;

            var attrSize = IntPtr.Zero;
            InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref attrSize);
            _attributeList = Marshal.AllocHGlobal(attrSize);

            if (!InitializeProcThreadAttributeList(_attributeList, 1, 0, ref attrSize))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to initialize attribute list");
            }

            if (!UpdateProcThreadAttribute(
                _attributeList,
                0,
                (IntPtr)PROC_THREAD_ATTRIBUTE_PSEUDOCONSOLE,
                _pseudoConsoleHandle,
                (IntPtr)IntPtr.Size,
                IntPtr.Zero,
                IntPtr.Zero))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to update attribute");
            }

            var commandLine = BuildCommandLine(app, args);

            IntPtr envPtr = IntPtr.Zero;
            try
            {
                var startupInfo = new StartupInfoEx
                {
                    StartupInfo = new StartupInfo { cb = Marshal.SizeOf<StartupInfoEx>() },
                    lpAttributeList = _attributeList
                };

                var envBlock = BuildEnvironmentBlock(environment);
                if (envBlock is not null)
                {
                    envPtr = Marshal.StringToHGlobalUni(envBlock);
                }

                var success = CreateProcess(
                    null,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    false,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_UNICODE_ENVIRONMENT,
                    envPtr,
                    workingDirectory,
                    ref startupInfo,
                    out var processInfo);

                if (!success)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Failed to create process");
                }

                _processHandle = processInfo.hProcess;
                _threadHandle = processInfo.hThread;
                Pid = processInfo.dwProcessId;

                if (_usesPackagedConPty)
                {
                    var releaseHr = ConptyReleasePseudoConsole(_pseudoConsoleHandle);
                    if (releaseHr != 0)
                    {
                        Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"Failed to release packaged pseudo console server handles for PID {Pid}: HRESULT=0x{releaseHr:X8}"));
                    }
                }
            }
            finally
            {
                if (envPtr != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(envPtr);
                }
            }

            // Keep PTY input writes effectively unbuffered so interactive keystrokes do not
            // depend on explicit Stream.FlushAsync calls for visibility in the child shell.
            _writerStream?.Dispose();
            _readerStream?.Dispose();
            _writerStream = new FileStream(_inputWriteHandle, FileAccess.Write, 1, false);
            _readerStream = new FileStream(_outputReadHandle, FileAccess.Read, 16384, false);
        }
        catch
        {
            inputReadHandle?.Dispose();
            outputWriteHandle?.Dispose();
            throw;
        }
    }

    private int TryCreatePackagedPseudoConsole(
        Coord size,
        SafeFileHandle inputReadHandle,
        SafeFileHandle outputWriteHandle)
    {
        try
        {
            PackagedConPtyRuntime.EnsureLoaded();
            var hr = ConptyCreatePseudoConsole(size, inputReadHandle, outputWriteHandle, 0, out _pseudoConsoleHandle);
            _usesPackagedConPty = hr == 0;
            if (hr != 0)
            {
                Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"Packaged ConPTY returned HRESULT=0x{hr:X8}; using the Windows system ConPTY"));
            }
            return hr;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _usesPackagedConPty = false;
            _pseudoConsoleHandle = IntPtr.Zero;
            Log.Warn(() => $"Packaged ConPTY unavailable; using the Windows system ConPTY: {ex.Message}");
            return -1;
        }
    }

    private static string BuildCommandLine(string app, string[] args)
    {
        var sb = new StringBuilder();

        if (app.AsSpan().IndexOf(' ') >= 0)
        {
            sb.Append('"').Append(app).Append('"');
        }
        else
        {
            sb.Append(app);
        }

        foreach (var arg in args)
        {
            sb.Append(' ');
            if (arg.AsSpan().IndexOf(' ') >= 0 || arg.AsSpan().IndexOf('\"') >= 0)
            {
                sb.Append('"').Append(arg.Replace("\"", "\\\"", StringComparison.Ordinal)).Append('"');
            }
            else
            {
                sb.Append(arg);
            }
        }

        return sb.ToString();
    }

    private static string? BuildEnvironmentBlock(IDictionary<string, string>? environment)
    {
        if (environment is null || environment.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var kvp in environment)
        {
            sb.Append(kvp.Key).Append('=').Append(kvp.Value).Append('\0');
        }
        sb.Append('\0');
        return sb.ToString();
    }

    public void Resize(int cols, int rows)
    {
        if (_disposed)
        {
            return;
        }

        if (cols < 1 || cols > short.MaxValue || rows < 1 || rows > short.MaxValue)
        {
            return;
        }

        lock (_lock)
        {
            if (_pseudoConsoleHandle != IntPtr.Zero)
            {
                try
                {
                    var size = new Coord((short)cols, (short)rows);
                    var hr = _usesPackagedConPty
                        ? ConptyResizePseudoConsole(_pseudoConsoleHandle, size)
                        : ResizePseudoConsole(_pseudoConsoleHandle, size);
                    if (hr != 0)
                    {
                        Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"Failed to resize pseudo console for PID {Pid}: HRESULT=0x{hr:X8}"));
                    }
                }
                catch { }
            }
        }
    }

    public void Kill()
    {
        if (_disposed)
        {
            return;
        }

        lock (_lock)
        {
            if (_processHandle != IntPtr.Zero)
            {
                try
                {
                    TerminateProcess(_processHandle, 1);
                }
                catch (Exception ex)
                {
                    Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"Failed to terminate process {Pid}: {ex.Message}"));
                }
            }
        }
    }

    public bool WaitForExit(int milliseconds)
    {
        if (_disposed || _processHandle == IntPtr.Zero)
        {
            return true;
        }

        try
        {
            var result = WaitForSingleObject(_processHandle, (uint)milliseconds);
            return result == WAIT_OBJECT_0;
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        DisposeManagedResources();
        DisposeNativeResources();
        GC.SuppressFinalize(this);
    }

    ~WindowsPty()
    {
        if (_attributeList != IntPtr.Zero)
        {
            try
            {
                DeleteProcThreadAttributeList(_attributeList);
                Marshal.FreeHGlobal(_attributeList);
            }
            catch { }
            _attributeList = IntPtr.Zero;
        }

        if (_pseudoConsoleHandle != IntPtr.Zero)
        {
            try
            {
                if (_usesPackagedConPty)
                {
                    ConptyClosePseudoConsole(_pseudoConsoleHandle);
                }
                else
                {
                    ClosePseudoConsole(_pseudoConsoleHandle);
                }
            }
            catch { }
            _pseudoConsoleHandle = IntPtr.Zero;
        }

        if (_threadHandle != IntPtr.Zero)
        {
            try { CloseHandle(_threadHandle); } catch { }
            _threadHandle = IntPtr.Zero;
        }

        if (_processHandle != IntPtr.Zero)
        {
            try { CloseHandle(_processHandle); } catch { }
            _processHandle = IntPtr.Zero;
        }
    }

    private void DisposeManagedResources()
    {
        if (_disposed)
        {
            return;
        }

        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;

            try { _writerStream?.Dispose(); } catch { }
            try { _readerStream?.Dispose(); } catch { }
            try { _inputWriteHandle?.Dispose(); } catch { }
            try { _outputReadHandle?.Dispose(); } catch { }

            _writerStream = null;
            _readerStream = null;
            _inputWriteHandle = null;
            _outputReadHandle = null;
        }
    }

    private void DisposeNativeResources()
    {
        lock (_lock)
        {
            if (_attributeList != IntPtr.Zero)
            {
                try
                {
                    DeleteProcThreadAttributeList(_attributeList);
                    Marshal.FreeHGlobal(_attributeList);
                }
                catch { }
                _attributeList = IntPtr.Zero;
            }

            if (_pseudoConsoleHandle != IntPtr.Zero)
            {
                try
                {
                    if (_usesPackagedConPty)
                    {
                        ConptyClosePseudoConsole(_pseudoConsoleHandle);
                    }
                    else
                    {
                        ClosePseudoConsole(_pseudoConsoleHandle);
                    }
                }
                catch { }
                _pseudoConsoleHandle = IntPtr.Zero;
            }

            if (_threadHandle != IntPtr.Zero)
            {
                try { CloseHandle(_threadHandle); } catch { }
                _threadHandle = IntPtr.Zero;
            }

            if (_processHandle != IntPtr.Zero)
            {
                try { CloseHandle(_processHandle); } catch { }
                _processHandle = IntPtr.Zero;
            }
        }
    }
}
#endif
