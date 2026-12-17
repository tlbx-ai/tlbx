using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Ai.Tlbx.Ade.Server.Services.Sessions;

namespace Ai.Tlbx.Ade.Server.Services.Android;

/// <summary>One bounded, pipe-owned Mac helper. An input command is never retried.</summary>
internal sealed class IphoneTool : IAsyncDisposable
{
    private readonly TtyHostSpawner.RedirectedProcessHandle _child;
    private readonly Task _drainError;

    internal static bool IsUnavailable(Exception exception) =>
        exception is AdbProtocolException or IOException or InvalidDataException or UnauthorizedAccessException;

    internal IphoneTool(string file, params string[] args)
    {
        if (!OperatingSystem.IsMacOS() ||
            !TtyHostSpawner.TryStartRedirectedProcess(file, args, Path.GetDirectoryName(file)!, null, null, null, null,
                out var child, out _) || child is null)
        {
            throw new AdbProtocolException("Could not start the iPhone helper on this Mac.");
        }

        _child = child;
        _child.Input.AutoFlush = true;
        _drainError = child.Error.BaseStream.CopyToAsync(Stream.Null);
    }

    internal async Task<string> ExchangeAsync(string? command, CancellationToken ct)
    {
        if (command is not null) await _child.Input.WriteLineAsync(command.AsMemory(), ct).ConfigureAwait(false);
        return await _child.Output.ReadLineAsync(ct).ConfigureAwait(false)
            ?? throw new AdbProtocolException("iPhone control disconnected. Unlock the paired developer iPhone and reconnect.");
    }

    internal readonly record struct Frame(byte Kind, int Width, int Height, string? Codec, byte[] Payload);

    internal enum Source { Usb, DeveloperVideo, Jpeg, Png }

    internal async Task<Frame> ReadFrameAsync(Source source, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (source != Source.Usb)
            {
                var command = source switch { Source.Png => "P", Source.Jpeg => "J", _ => "V" };
                await _child.Input.WriteLineAsync(command.AsMemory(), limit.Token).ConfigureAwait(false);
            }
            var output = _child.Output.BaseStream;
            var header = new byte[16];
            await output.ReadExactlyAsync(header, limit.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(header);
            var width = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
            var height = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(6));
            var videoWidth = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(8));
            var videoHeight = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(10));
            var kind = header[12];
            var validKind = source switch
            {
                Source.Png => kind == 3,
                Source.Jpeg => kind == 4,
                Source.DeveloperVideo => kind is 1 or 2,
                _ => kind is 1 or 2 or 4
            };
            if (length <= 0 || length > (source == Source.Png ? 32 : 4) * 1024 * 1024 ||
                width is 0 or > 16384 || height is 0 or > 16384 ||
                videoWidth == 0 || videoWidth > width || videoHeight == 0 || videoHeight > height || !validKind)
            {
                throw new InvalidDataException("Invalid iPhone frame.");
            }

            var payload = GC.AllocateUninitializedArray<byte>(length);
            await output.ReadExactlyAsync(payload, limit.Token).ConfigureAwait(false);
            return new Frame(kind, width, height, kind == 1 ? "avc1." + Convert.ToHexString(header.AsSpan(13, 3)) : null, payload);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbProtocolException("Timed out waiting for an iPhone frame.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        // EOF lets the input helper lift a drag and the video relay release its USB source.
        try
        {
            _child.Input.Close();
            using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(350));
            await _child.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            await _drainError.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
        {
            try { _child.Process.Kill(entireProcessTree: true); } catch { }
        }
        finally
        {
            _child.Dispose();
        }
    }

    private static async Task<string> RunAsync(string file, string[] args, int seconds, CancellationToken ct)
    {
        await using var job = new IphoneTool(file, args);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var result = await job._child.Output.ReadToEndAsync(timeout.Token).ConfigureAwait(false);
            await job._child.Process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            if (job._child.Process.ExitCode != 0)
                throw new AdbProtocolException($"iPhone helper setup failed ({Path.GetFileName(file)}). Check the selected Xcode installation.");
            return result.Trim();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdbProtocolException("iPhone helper setup timed out.");
        }
    }

    internal static Task PrepareVideoAsync(CancellationToken ct) => PrepareAsync(video: true, ct);

    internal static async Task<string> VideoPermissionAsync(bool request, CancellationToken ct)
    {
        var file = await PrepareAsync(video: true, ct).ConfigureAwait(false);
        return await RunAsync(file, [request ? "--request-authorization" : "--authorization"], request ? 125 : 7, ct).ConfigureAwait(false);
    }

    internal static async Task<IphoneTool> OpenVideoAsync(IosMacDeviceService.Iphone phone, Source source, int fps, bool h264, CancellationToken ct)
    {
        var file = await PrepareAsync(video: true, ct).ConfigureAwait(false);
        var rate = fps.ToString(CultureInfo.InvariantCulture);
        return source == Source.DeveloperVideo
            ? new IphoneTool(file, "--developer-stream", phone.CoreId!, rate)
            : new IphoneTool(file, phone.Udid, rate, h264 ? "h264" : "jpeg", phone.Name);
    }

    internal static async Task<IphoneTool> OpenDeviceAsync(string id, bool control, CancellationToken ct)
    {
        var file = await PrepareAsync(video: false, ct).ConfigureAwait(false);
        return new IphoneTool(file, id, control ? "control" : "frames");
    }

    // Keep cold builds independent of the first viewer. Closing a tab must not cause
    // the next one to restart swiftc, or block the separate screenshot/control path.
    private static readonly Lock BuildLock = new();
    private static Task<string>? _device;
    private static Task<string>? _video;

    private static Task<string> PrepareAsync(bool video, CancellationToken ct)
    {
        lock (BuildLock)
        {
            ref var build = ref (video ? ref _video : ref _device);
            if (build is null || build.IsFaulted || build.IsCanceled || (build.IsCompletedSuccessfully && !File.Exists(build.Result)))
                build = BuildAsync(video);
            return build.WaitAsync(ct);
        }
    }

    private static async Task<string> BuildAsync(bool video)
    {
        if (!OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        var library = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Path.IsPathFullyQualified(library)) throw new AdbProtocolException("The Mac user cache is unavailable.");
        var root = Path.GetFullPath(Path.Combine(library, "..", "Caches", "ai.tlbx.iphone"));
        const UnixFileMode userOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
        Directory.CreateDirectory(root, userOnly);
        if (new DirectoryInfo(root).LinkTarget is not null || (File.GetUnixFileMode(root) & ~userOnly) != 0)
            throw new AdbProtocolException("The iPhone helper requires a private user cache.");

        string[] names = video
            ? ["IphoneVideo.swift", "IphoneVideo.plist", "IphoneVideo.entitlements", "IphoneDevice.m", "IphoneCapture.h"]
            : ["IphoneDevice.m"];
        var sources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var name in names)
        {
            using var resource = typeof(IphoneTool).Assembly.GetManifestResourceStream("tlbx.iphone." + name)
                ?? throw new AdbProtocolException("Missing embedded iPhone helper.");
            var bytes = new byte[resource.Length];
            resource.ReadExactly(bytes);
            sources.Add(name, bytes);
            hash.AppendData(bytes);
        }
        var generation = Path.Combine(root, (video ? "video-" : "device-") + Convert.ToHexStringLower(hash.GetHashAndReset())[..20]);
        const string app = "tlbx iPhone Screen.app";
        const string device = "tlbx-iphone-device";
        var binary = video ? Path.Combine(app, "Contents", "MacOS", "tlbx-iphone-video") : device;
        var signed = video ? app : device;
        if (!Directory.Exists(generation))
        {
            var work = Path.Combine(root, ".build-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work, userOnly);
            try
            {
                foreach (var (name, bytes) in sources) await File.WriteAllBytesAsync(Path.Combine(work, name), bytes).ConfigureAwait(false);
                var output = Path.Combine(work, binary);
                var source = Path.Combine(work, names[0]);
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                var bridge = Path.Combine(work, "capture.o");
                if (video)
                {
                    File.Copy(Path.Combine(work, names[1]), Path.Combine(work, app, "Contents", "Info.plist"));
                    await RunAsync("/usr/bin/xcrun", ["clang", "-DTLBX_SCREEN_SOURCE", "-Os", "-fobjc-arc", "-c",
                        Path.Combine(work, "IphoneDevice.m"), "-o", bridge], 45, CancellationToken.None).ConfigureAwait(false);
                }
                await RunAsync("/usr/bin/xcrun", video
                    ? ["swiftc", "-O", "-import-objc-header", Path.Combine(work, "IphoneCapture.h"), bridge, source, "-o", output]
                    : ["clang", "-Os", "-fobjc-arc", "-framework", "Foundation", "-framework", "CoreGraphics",
                       "-framework", "ImageIO", source, "-o", output], 90, CancellationToken.None).ConfigureAwait(false);
                string[] entitlements = video ? ["--entitlements", Path.Combine(work, names[2])] : [];
                await RunAsync("/usr/bin/codesign",
                    ["--force", "-s", "-", "--options", "runtime", .. entitlements, Path.Combine(work, signed)],
                    15, CancellationToken.None).ConfigureAwait(false);
                if (video) File.Delete(bridge);
                foreach (var name in names) File.Delete(Path.Combine(work, name));
                try { Directory.Move(work, generation); }
                catch (IOException) when (Directory.Exists(generation)) { /* Another server completed the same build. */ }
            }
            finally
            {
                if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            }
        }

        var path = Path.Combine(generation, binary);
        if (!File.Exists(path) || new DirectoryInfo(generation).LinkTarget is not null || new FileInfo(path).LinkTarget is not null)
            throw new AdbProtocolException("Invalid cached iPhone helper.");
        await RunAsync("/usr/bin/codesign", ["--verify", "--strict", Path.Combine(generation, signed)],
            15, CancellationToken.None).ConfigureAwait(false);
        return path;
    }
}
