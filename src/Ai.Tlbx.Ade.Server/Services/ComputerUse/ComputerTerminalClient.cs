using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

// The private Unix client is launched inside a real terminal, under the same
// non-root UID as the server. No user command is sent in argv or AppleScript.
internal static partial class ComputerTerminalClient
{
    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint EffectiveUid();

    [LibraryImport("libc", EntryPoint = "getpeereid")]
    private static partial int GetPeerId(int fd, out uint uid, out uint gid);

    [LibraryImport("libc", EntryPoint = "getsockopt")]
    private static unsafe partial int GetSocketOption(int fd, int level, int name, uint* value, ref uint length);

    private static unsafe void VerifyUser(Socket socket)
    {
        var fd = socket.Handle.ToInt32();
        var uid = EffectiveUid();
        if (uid == 0) throw new InvalidOperationException("Computer Run requires a non-root desktop session.");
        if (OperatingSystem.IsMacOS())
        {
            if (GetPeerId(fd, out var peer, out _) == 0 && peer == uid) return;
        }
        else if (OperatingSystem.IsLinux())
        {
            uint* values = stackalloc uint[3];
            uint length = 12;
            // SOL_SOCKET, SO_PEERCRED -> pid, uid, gid on Linux x64 and arm64.
            if (GetSocketOption(fd, 1, 17, values, ref length) == 0 && length == 12 && values[1] == uid) return;
        }
        throw new InvalidOperationException("Unexpected terminal user.");
    }

    private static UnixDomainSocketEndPoint Endpoint(string token) =>
        new((OperatingSystem.IsLinux() ? "\0" : "/tmp/") + "tlbx-run-" + token);

    internal static async Task<Stream> OpenAsync(string title, CancellationToken ct)
    {
        if (!(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) || EffectiveUid() == 0)
            throw new InvalidOperationException("Computer Run requires a non-root Linux or macOS desktop session.");
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe) || !Path.IsPathFullyQualified(exe) ||
            !ReferenceEquals(System.Reflection.Assembly.GetEntryAssembly(), typeof(ComputerTerminalClient).Assembly) ||
            string.Equals(Path.GetFileName(exe), "dotnet", StringComparison.Ordinal))
            throw new InvalidOperationException("Launch tlbx with its native executable to use visible terminals.");

        var token = Guid.NewGuid().ToString("N");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        var endpoint = Endpoint(token);
        listener.Bind(endpoint);
        // Linux abstract sockets have no filesystem entry. Socket.Dispose unlinks
        // the transient bound pathname on macOS, including on timeout or error.
        if (OperatingSystem.IsMacOS())
            File.SetUnixFileMode(endpoint.ToString(), UnixFileMode.UserRead | UnixFileMode.UserWrite);
        listener.Listen(1);
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        connect.CancelAfter(TimeSpan.FromSeconds(12));
        connect.Token.ThrowIfCancellationRequested();
        using var launcher = Launch(exe, token, title);
        var socket = await listener.AcceptAsync(connect.Token).ConfigureAwait(false);
        try
        {
            VerifyUser(socket);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static Process Launch(string exe, string token, string title)
    {
        const string mode = "--computer-terminal-client";
        var psi = new ProcessStartInfo { UseShellExecute = false };
        if (OperatingSystem.IsMacOS())
        {
            // Terminal runs its login shell. 'exec' replaces that shell before
            // the client receives any command, avoiding interactive history.
            psi.FileName = "/usr/bin/osascript";
            psi.ArgumentList.Add("-e");
            psi.ArgumentList.Add("""
                on run argv
                  set cmd to "exec " & quoted form of (item 1 of argv) & " --computer-terminal-client " & quoted form of (item 2 of argv)
                  tell application "Terminal"
                    activate
                    do script cmd
                  end tell
                end run
                """);
            psi.ArgumentList.Add(exe);
            psi.ArgumentList.Add(token);
        }
        else
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) &&
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                throw new InvalidOperationException("No graphical desktop is available.");
            var terminal = new[] { "/usr/bin/gnome-terminal", "/usr/bin/konsole", "/usr/bin/xterm", "/usr/bin/kitty", "/usr/bin/alacritty", "/usr/bin/foot", "/usr/bin/lxterminal", "/usr/bin/x-terminal-emulator" }
                .FirstOrDefault(File.Exists) ?? throw new InvalidOperationException("Install a supported terminal, such as xterm, LXTerminal, foot or GNOME Terminal.");
            psi.FileName = terminal;
            if (Path.GetFileName(terminal) == "lxterminal")
            {
                psi.ArgumentList.Add("--title=tlbx " + title);
                psi.ArgumentList.Add("--command='" + exe.Replace("'", "'\\''", StringComparison.Ordinal) + "' " + mode + " " + token);
                return Process.Start(psi) ?? throw new InvalidOperationException("Could not start LXTerminal.");
            }
            string[] prefix = Path.GetFileName(terminal) switch
            {
                "gnome-terminal" => ["--window", "--title", "tlbx " + title, "--"],
                "xterm" => ["-T", "tlbx " + title, "-e"],
                "kitty" => ["--title", "tlbx " + title],
                "alacritty" => ["--title", "tlbx " + title, "-e"],
                "foot" => ["--title", "tlbx " + title],
                "konsole" => ["--separate", "-e"],
                _ => ["-e"]
            };
            foreach (var arg in prefix) psi.ArgumentList.Add(arg);
            psi.ArgumentList.Add(exe);
            psi.ArgumentList.Add(mode);
            psi.ArgumentList.Add(token);
        }
        return Process.Start(psi) ?? throw new InvalidOperationException("Could not start a graphical terminal.");
    }

    internal static async Task<int> RunAsync(string token)
    {
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux()) || EffectiveUid() == 0 ||
            Console.IsOutputRedirected || !Guid.TryParseExact(token, "N", out _)) return 1;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await socket.ConnectAsync(Endpoint(token), stop.Token).ConfigureAwait(false);
            VerifyUser(socket);
            await using var pipe = new NetworkStream(socket, ownsSocket: false);
            var header = new byte[4];
            await pipe.ReadExactlyAsync(header, stop.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 1 or > 131072) return 1;
            var bytes = new byte[length];
            await pipe.ReadExactlyAsync(bytes, stop.Token).ConfigureAwait(false);

            stop.CancelAfter(TimeSpan.FromSeconds(605));
            using var hangup = PosixSignalRegistration.Create(PosixSignal.SIGHUP, Cancel);
            using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
            using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
            void Cancel(PosixSignalContext ctx)
            {
                ctx.Cancel = true;
                stop.Cancel();
            }
            var disconnect = ObserveDisconnectAsync(pipe, stop);
            try
            {
                return await RunShellAsync(pipe, bytes, stop.Token).ConfigureAwait(false);
            }
            finally
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await disconnect.ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException or
            OperationCanceledException or System.ComponentModel.Win32Exception)
        {
            return 1;
        }
    }

    private static async Task ObserveDisconnectAsync(Stream pipe, CancellationTokenSource stop)
    {
        try { await pipe.ReadAsync(new byte[1], stop.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        await stop.CancelAsync().ConfigureAwait(false);
    }

    private static async Task<int> RunShellAsync(Stream pipe, byte[] command, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("/bin/sh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardOutputEncoding = Encoding.UTF8,
            ArgumentList = { "-c", "exec /bin/sh -s 2>&1" }
        };
        psi.Environment.Remove("ENV");
        psi.Environment.Remove("BASH_ENV");
        psi.Environment["HISTFILE"] = "/dev/null";
        if (OperatingSystem.IsMacOS())
            psi.Environment["PATH"] = "/opt/homebrew/bin:/usr/local/bin:" + psi.Environment["PATH"];
        Console.WriteLine("$ " + Encoding.UTF8.GetString(command));
        ct.ThrowIfCancellationRequested();
        using var child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start /bin/sh.");
        using var registration = ct.Register(static value =>
        {
            try { ((Process)value!).Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        }, child);
        try
        {
            var send = SendCommandAsync(child, command, ct);
            var header = new byte[4];
            var chars = new char[4096];
            while (true)
            {
                var count = await child.StandardOutput.ReadAsync(chars, ct).ConfigureAwait(false);
                if (count == 0) break;
                var text = new string(chars, 0, count);
                Console.Write(text);
                var output = Encoding.UTF8.GetBytes(text);
                BinaryPrimitives.WriteInt32LittleEndian(header, output.Length);
                await pipe.WriteAsync(header, ct).ConfigureAwait(false);
                await pipe.WriteAsync(output, ct).ConfigureAwait(false);
            }
            await child.WaitForExitAsync(ct).ConfigureAwait(false);
            await send.ConfigureAwait(false);
            if (child.ExitCode != 0)
            {
                var message = Encoding.UTF8.GetBytes(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"\nExit code {child.ExitCode}"));
                BinaryPrimitives.WriteInt32LittleEndian(header, message.Length);
                await pipe.WriteAsync(header, ct).ConfigureAwait(false);
                await pipe.WriteAsync(message, ct).ConfigureAwait(false);
            }
            BinaryPrimitives.WriteInt32LittleEndian(header, child.ExitCode == 0 ? 0 : -1);
            await pipe.WriteAsync(header, ct).ConfigureAwait(false);
            return child.ExitCode;
        }
        finally
        {
            try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException) { }
        }
    }

    private static async Task SendCommandAsync(Process child, byte[] command, CancellationToken ct)
    {
        try { await child.StandardInput.BaseStream.WriteAsync(command, ct).ConfigureAwait(false); }
        catch (IOException) when (child.HasExited) { }
        finally { child.StandardInput.Close(); }
    }
}
