#if !WINDOWS
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Ai.Tlbx.Ade.Common.Logging;

namespace Ai.Tlbx.Ade.TtyHost.Pty;

public sealed class UnixPty : IPtyConnection
{
    private static readonly object s_ptsnameLock = new();
    private readonly Lock _lock = new();
    private int _masterFd = -1;
    private System.Diagnostics.Process? _process;
    private Microsoft.Win32.SafeHandles.SafeFileHandle? _masterHandle; // Single handle for both streams
    private FileStream? _writerStream;
    private FileStream? _readerStream;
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

    public int Pid => _process?.Id ?? -1;
    public int MasterFd => _masterFd;

    public bool IsRunning
    {
        get
        {
            if (_disposed || _process is null)
            {
                return false;
            }
            try
            {
                return !_process.HasExited;
            }
            catch
            {
                return false;
            }
        }
    }

    public int? ExitCode
    {
        get
        {
            if (_process is null)
            {
                return null;
            }
            try
            {
                return _process.HasExited ? _process.ExitCode : null;
            }
            catch
            {
                return null;
            }
        }
    }

    public static UnixPty Start(
        string app,
        string[] args,
        string workingDirectory,
        int cols,
        int rows,
        IDictionary<string, string>? environment = null)
    {
        return new UnixPty(app, args, workingDirectory, cols, rows, environment);
    }

    private UnixPty(
        string app,
        string[] args,
        string workingDirectory,
        int cols,
        int rows,
        IDictionary<string, string>? environment)
    {
        try
        {
            _masterFd = posix_openpt(O_RDWR | O_NOCTTY);
            if (_masterFd < 0)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"posix_openpt failed: {Marshal.GetLastWin32Error()}"));
            }

            // Own the descriptor before any subsequent initialization can fail.
            _masterHandle = new Microsoft.Win32.SafeHandles.SafeFileHandle((IntPtr)_masterFd, ownsHandle: true);
            if (grantpt(_masterFd) != 0)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"grantpt failed: {Marshal.GetLastWin32Error()}"));
            }

            if (unlockpt(_masterFd) != 0)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"unlockpt failed: {Marshal.GetLastWin32Error()}"));
            }

            string slaveName;
            lock (s_ptsnameLock)
            {
                var slaveNamePtr = ptsname(_masterFd);
                if (slaveNamePtr == IntPtr.Zero)
                {
                    throw new InvalidOperationException("ptsname failed");
                }
                slaveName = Marshal.PtrToStringAnsi(slaveNamePtr)!;
            }

            cols = Math.Clamp(cols, 1, 500);
            rows = Math.Clamp(rows, 1, 500);
            var winSize = new WinSize
            {
                ws_col = (ushort)cols,
                ws_row = (ushort)rows
            };
            var result = ioctl(_masterFd, TIOCSWINSZ, ref winSize);
            if (result != 0)
            {
                Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"Initial resize ioctl failed: errno {Marshal.GetLastWin32Error()}"));
            }

            // PTY descriptors do not support asynchronous FileStream handles on macOS.
            // Keep PTY input writes effectively unbuffered so interactive keystrokes do not
            // depend on explicit Stream.FlushAsync calls for visibility in the child shell.
            _writerStream = new FileStream(_masterHandle, FileAccess.Write, bufferSize: 1, isAsync: false);
            _readerStream = new FileStream(_masterHandle, FileAccess.Read, bufferSize: 16384, isAsync: false);

            // Self-invoke mthost in PTY exec mode (unified for macOS and Linux)
            // mthost --pty-exec <slave-path> <shell> [shell-args...]
            var mtHostPath = Environment.ProcessPath!;

            var psi = new ProcessStartInfo
            {
                FileName = mtHostPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = false,
                RedirectStandardOutput = false,
                RedirectStandardError = false
            };

            psi.ArgumentList.Add("--pty-exec");
            psi.ArgumentList.Add(slaveName);
            psi.ArgumentList.Add(cols.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(rows.ToString(CultureInfo.InvariantCulture));
            psi.ArgumentList.Add(app);
            foreach (var arg in args)
            {
                psi.ArgumentList.Add(arg);
            }

            psi.WorkingDirectory = Directory.Exists(workingDirectory)
                ? workingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

            if (environment is not null)
            {
                foreach (var kvp in environment)
                {
                    psi.Environment[kvp.Key] = kvp.Value;
                }
            }

            _process = System.Diagnostics.Process.Start(psi);
            if (_process is null)
            {
                throw new InvalidOperationException("Failed to start process");
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void Resize(int cols, int rows)
    {
        if (_disposed || _masterFd < 0)
        {
            return;
        }

        cols = Math.Clamp(cols, 1, 500);
        rows = Math.Clamp(rows, 1, 500);

        lock (_lock)
        {
            if (_masterFd >= 0)
            {
                var winSize = new WinSize
                {
                    ws_col = (ushort)cols,
                    ws_row = (ushort)rows
                };
                var result = ioctl(_masterFd, TIOCSWINSZ, ref winSize);
                if (result != 0)
                {
                    Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"Resize ioctl failed: errno {Marshal.GetLastWin32Error()}"));
                }
            }
        }
    }

    public void Kill()
    {
        if (_disposed || _process is null)
        {
            return;
        }

        lock (_lock)
        {
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex)
            {
                Log.Warn(() => string.Create(CultureInfo.InvariantCulture, $"Failed to terminate process {Pid}: {ex.Message}"));
            }
        }
    }

    public bool WaitForExit(int milliseconds)
    {
        if (_disposed || _process is null)
        {
            return true;
        }
        try
        {
            return _process.WaitForExit(milliseconds);
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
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

            // Kill process FIRST so it can flush buffers before FD is closed
            if (_process is not null)
            {
                try
                {
                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                        _process.WaitForExit(1000);
                    }
                }
                catch { }
            }

            // Dispose streams before closing FD
            try { _writerStream?.Dispose(); } catch { }
            try { _readerStream?.Dispose(); } catch { }
            _writerStream = null;
            _readerStream = null;

            // The streams share this handle. Dispose also covers partial initialization.
            try { _masterHandle?.Dispose(); } catch { }
            _masterHandle = null;

            _masterFd = -1;

            // Finally dispose process object
            try { _process?.Dispose(); } catch { }
            _process = null;
        }

        GC.SuppressFinalize(this);
    }

    #region Native Interop

    [StructLayout(LayoutKind.Sequential)]
    private struct WinSize
    {
        public ushort ws_row;
        public ushort ws_col;
        public ushort ws_xpixel;
        public ushort ws_ypixel;
    }

    private static readonly nuint TIOCSWINSZ = OperatingSystem.IsMacOS()
        ? 0x80087467
        : 0x5414;

    private const int O_RDWR = 2;
    private static readonly int O_NOCTTY = OperatingSystem.IsMacOS() ? 0x20000 : 256;

    [DllImport("libc", SetLastError = true)]
    private static extern int posix_openpt(int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int grantpt(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int unlockpt(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern IntPtr ptsname(int fd);

    [DllImport("libc", SetLastError = true)]
    private static extern int ioctl(int fd, nuint request, ref WinSize winsize);

    #endregion
}
#endif
