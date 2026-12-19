using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Ai.Tlbx.Ade.Server.Services.ComputerUse;

// One request at a time per worker. Only the child loads native code. On timeout,
// closing the process discards both the in-flight recognition and its pipe state.
internal sealed partial class ComputerOcrWorker : IDisposable
{
    private const int MaxPixels = 64 * 1024 * 1024;
    private const int MaxResultBytes = 16 * 1024 * 1024;
    private Process? _process;
    private string? _language;
    private long _retryAfter;

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint LoadLibraryEx(string filename, nint reserved, uint flags);

    [LibraryImport("libc", EntryPoint = "geteuid")]
    private static partial uint GetEffectiveUser();

    internal readonly record struct Installation(string Library, string Data, string Bin);

    // Search only known package locations. Never dlopen from PATH, a caller-supplied
    // path or the working directory. Avoid user-managed Homebrew in root services.
    internal static Installation? FindInstallation()
    {
        if (!Environment.Is64BitProcess) return null;
        if (OperatingSystem.IsWindows())
        {
            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!Path.IsPathFullyQualified(programFiles)) return null;
            var root = Path.Combine(programFiles, "Tesseract-OCR");
            var dll = Path.Combine(root, "libtesseract-5.dll");
            var data = Path.Combine(root, "tessdata");
            if (File.Exists(dll) && Directory.Exists(data))
                return new(dll, data, root);
        }
        else if (OperatingSystem.IsLinux())
        {
            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => "aarch64-linux-gnu",
                Architecture.X64 => "x86_64-linux-gnu",
                _ => null
            };
            if (arch is null) return null;
            foreach (var lib in new[] { "/usr/lib/" + arch, "/usr/lib64", "/usr/lib" })
            {
                var dll = Path.Combine(lib, "libtesseract.so.5");
                if (!File.Exists(dll)) continue;
                foreach (var data in new[] { "/usr/share/tesseract-ocr/5/tessdata", "/usr/share/tessdata", "/usr/share/tesseract/tessdata" })
                {
                    if (Directory.Exists(data)) return new(dll, data, "/usr/bin");
                }
            }
        }
        else if (OperatingSystem.IsMacOS() && GetEffectiveUser() != 0)
        {
            var root = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "/opt/homebrew" : "/usr/local";
            var dll = Path.Combine(root, "lib/libtesseract.5.dylib");
            var data = Path.Combine(root, "share/tessdata");
            if (File.Exists(dll) && Directory.Exists(data))
                return new(dll, data, Path.Combine(root, "bin"));
        }
        return null;
    }

    private static nint Load(Installation installation)
    {
        var dll = installation.Library;
        if (OperatingSystem.IsWindows())
        {
            if (((File.GetAttributes(installation.Bin) | File.GetAttributes(dll) | File.GetAttributes(installation.Data)) & FileAttributes.ReparsePoint) != 0)
                return 0;
            return LoadLibraryEx(dll, 0, 0x00000100 | 0x00000800); // DLL_LOAD_DIR | SYSTEM32
        }
        // Distribution sonames and Homebrew kegs are normally symbolic links.
        var resolved = File.ResolveLinkTarget(dll, returnFinalTarget: true)?.FullName ?? dll;
        var knownPrefix = OperatingSystem.IsMacOS()
            ? resolved.StartsWith(Path.GetDirectoryName(installation.Bin) + "/", StringComparison.Ordinal)
            : resolved.StartsWith("/usr/lib/", StringComparison.Ordinal) || resolved.StartsWith("/usr/lib64/", StringComparison.Ordinal);
        if (!knownPrefix ||
            (File.GetUnixFileMode(resolved) & UnixFileMode.OtherWrite) != 0) return 0;
        return NativeLibrary.Load(resolved);
    }

    internal static bool ValidLanguage(string language) =>
        language.Length is > 0 and <= 128 &&
        !language.AsSpan().ContainsAnyExcept("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789_+-~".AsSpan());

    internal async Task<string?> TryRecognizeAsync(
        byte[] rgba, int width, int height, string language, int psm, CancellationToken ct)
    {
        if (_retryAfter > Environment.TickCount64 || (long)width * height > MaxPixels ||
            !ValidLanguage(language) ||
            Environment.ProcessPath is not { } exe ||
            !ReferenceEquals(System.Reflection.Assembly.GetEntryAssembly(), typeof(ComputerOcrWorker).Assembly) ||
            string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase))
            return null;

        try
        {
            if (_process is null || _process.HasExited || !string.Equals(language, _language, StringComparison.Ordinal))
            {
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.Environment["OMP_THREAD_LIMIT"] = "2";
                psi.ArgumentList.Add("--computer-ocr-worker");
                if (_process is not null) Stop(_process);
                _process?.Dispose();
                _process = Process.Start(psi) ?? throw new IOException("OCR worker failed to start.");
                _process.BeginErrorReadLine();
                _language = language;
            }
            var process = _process;
            using var registration = ct.Register(static state => Stop((Process)state!), process);
            var input = process.StandardInput.BaseStream;
            var output = process.StandardOutput.BaseStream;
            var gray = new byte[width * height];
            for (var i = 0; i < gray.Length; i++) gray[i] = rgba[i * 4];

            var header = new byte[16];
            BinaryPrimitives.WriteInt32LittleEndian(header, width);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), height);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), psm);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), language.Length);
            await input.WriteAsync(header, ct).ConfigureAwait(false);
            await input.WriteAsync(Encoding.ASCII.GetBytes(language), ct).ConfigureAwait(false);
            await input.WriteAsync(gray, ct).ConfigureAwait(false);
            await input.FlushAsync(ct).ConfigureAwait(false);
            await output.ReadExactlyAsync(header.AsMemory(0, 4), ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            if (length is < 0 or > MaxResultBytes) throw new IOException("Invalid OCR result size.");
            var result = new byte[length];
            await output.ReadExactlyAsync(result, ct).ConfigureAwait(false);
            return Encoding.UTF8.GetString(result);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
            Dispose();
            ct.ThrowIfCancellationRequested();
            _retryAfter = Environment.TickCount64 + 60000;
            return null;
        }
    }

    internal static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
    }

    public void Dispose()
    {
        if (_process is not { } process) return;
        Stop(process);
        _process.Dispose();
        _process = null;
    }

    // Private binary protocol on inherited anonymous pipes. Never accept native
    // library paths, traineddata paths or unvalidated language names from the pipe.
    internal static unsafe int Run()
    {
        if (FindInstallation() is not { } installation) return 1;
        try
        {
            var library = Load(installation);
            if (library == 0) return 1;
            nint Symbol(string name) => NativeLibrary.GetExport(library, name);
            var create = (delegate* unmanaged[Cdecl]<nint>)Symbol("TessBaseAPICreate");
            var init = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, int>)Symbol("TessBaseAPIInit3");
            var setPsm = (delegate* unmanaged[Cdecl]<nint, int, void>)Symbol("TessBaseAPISetPageSegMode");
            var setImage = (delegate* unmanaged[Cdecl]<nint, byte*, int, int, int, int, void>)Symbol("TessBaseAPISetImage");
            var getText = (delegate* unmanaged[Cdecl]<nint, int, nint>)Symbol("TessBaseAPIGetTsvText");
            var freeText = (delegate* unmanaged[Cdecl]<nint, void>)Symbol("TessDeleteText");
            var clear = (delegate* unmanaged[Cdecl]<nint, void>)Symbol("TessBaseAPIClear");
            var delete = (delegate* unmanaged[Cdecl]<nint, void>)Symbol("TessBaseAPIDelete");
            using var input = new BinaryReader(Console.OpenStandardInput());
            using var output = new BinaryWriter(Console.OpenStandardOutput());
            var api = create();
            if (api == 0) return 1;
            try
            {
                var ready = false;
                while (true)
                {
                    var width = input.ReadInt32();
                    var height = input.ReadInt32();
                    var psm = input.ReadInt32();
                    var size = input.ReadInt32();
                    if (size is < 1 or > 128) return 1;
                    var lang = Encoding.ASCII.GetString(input.ReadBytes(size));
                    if (!ValidLanguage(lang) || width <= 0 || height <= 0 || (long)width * height > MaxPixels || psm is < 3 or > 13) return 1;
                    if (!ready)
                    {
                        fixed (byte* path = Encoding.UTF8.GetBytes(installation.Data + "\0"))
                        fixed (byte* languages = Encoding.UTF8.GetBytes(lang + "\0"))
                            if (init(api, path, languages) != 0) return 1;
                        ready = true;
                    }
                    var gray = input.ReadBytes(width * height);
                    if (gray.Length != width * height) return 1;
                    setPsm(api, psm);
                    fixed (byte* pixels = gray) setImage(api, pixels, width, height, 1, width);
                    var ptr = getText(api, 0);
                    if (ptr == 0) return 1;
                    byte[] tsv;
                    try { tsv = Encoding.UTF8.GetBytes(Marshal.PtrToStringUTF8(ptr) ?? string.Empty); }
                    finally { freeText(ptr); clear(api); }
                    if (tsv.Length > MaxResultBytes) return 1;
                    output.Write(tsv.Length);
                    output.Write(tsv);
                    output.Flush();
                }
            }
            finally { delete(api); }
        }
        catch (EndOfStreamException) { return 0; }
        catch (Exception) { return 1; }
    }
}
