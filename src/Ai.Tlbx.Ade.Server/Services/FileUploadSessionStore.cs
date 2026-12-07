using Ai.Tlbx.Ade.Server.Models.Files;
using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;

namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>
/// Manages in-flight chunked file uploads, streaming each chunk directly to a
/// hidden temporary part file in the target directory without buffering whole
/// files in RAM.
/// </summary>
internal sealed class FileUploadSessionStore
{
    /// <summary>
    /// 4 MiB chunk size keeps memory bounded at every hop (browser, lnk.tlbx.ai
    /// WebRTC/relay 20 MiB single-request ceiling, and local Kestrel host) while
    /// maintaining high throughput for multi-gigabyte uploads.
    /// </summary>
    public const int DefaultChunkSize = 4 * 1024 * 1024;
    private const int StreamBufferSize = 128 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    private static readonly char[] InvalidFileNameChars = Path.GetInvalidFileNameChars();

    private readonly ConcurrentDictionary<string, UploadSession> _sessions = new(StringComparer.Ordinal);

    internal sealed class UploadSession
    {
        public required string UploadId { get; init; }
        public string? SessionId { get; init; }
        public required string Directory { get; init; }
        public required string FileName { get; init; }
        public required string TempPath { get; init; }
        public required long TotalSize { get; init; }
        public long BytesWritten;
        public DateTimeOffset LastActivityUtc = DateTimeOffset.UtcNow;
        public SemaphoreSlim Gate { get; } = new(1, 1);
    }

    public static bool TrySanitizeFileName(string? rawFileName, out string sanitized)
    {
        sanitized = string.Empty;
        if (string.IsNullOrWhiteSpace(rawFileName)) return false;
        var candidate = Path.GetFileName(rawFileName.Trim());
        if (string.IsNullOrWhiteSpace(candidate) || candidate is "." or ".." || candidate.IndexOfAny(InvalidFileNameChars) >= 0)
            return false;
        sanitized = candidate;
        return true;
    }

    public static string ResolveUniqueUploadPath(string directory, string fileName)
    {
        var candidate = Path.Combine(directory, fileName);
        if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (var index = 1; index < 10_000; index++)
        {
            var next = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{stem} ({index}){ext}"));
            if (!File.Exists(next) && !Directory.Exists(next)) return next;
        }
        return Path.Combine(directory, $"{stem}-{Guid.NewGuid():N}{ext}");
    }

    public UploadSession Create(string directory, string fileName, long totalSize, string? sessionId)
    {
        SweepExpired();
        var uploadId = Guid.NewGuid().ToString("N");
        var tempPath = Path.Combine(directory, $".tlbx-upload-{uploadId}.part");
        using (new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: false))
        {
            // Create empty part file immediately so permission/disk errors fail fast on init.
        }
        TrySetHidden(tempPath, hidden: true);

        var session = new UploadSession
        {
            UploadId = uploadId,
            SessionId = sessionId,
            Directory = directory,
            FileName = fileName,
            TempPath = tempPath,
            TotalSize = totalSize,
        };
        _sessions[uploadId] = session;
        return session;
    }

    public bool TryGet(string uploadId, string? sessionId, out UploadSession? session)
    {
        if (_sessions.TryGetValue(uploadId, out session))
        {
            if (string.IsNullOrEmpty(session.SessionId)
                || string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))
            {
                return true;
            }
            session = null;
        }
        return false;
    }

    public async Task<long> AppendChunkAsync(UploadSession session, long offset, Stream body, CancellationToken ct)
    {
        await session.Gate.WaitAsync(ct);
        try
        {
            if (offset != session.BytesWritten)
            {
                throw new InvalidOperationException(
                    string.Create(CultureInfo.InvariantCulture, $"Expected upload offset {session.BytesWritten}, received {offset}."));
            }

            var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
            try
            {
                await using var fileStream = new FileStream(
                    session.TempPath,
                    FileMode.Open,
                    FileAccess.Write,
                    FileShare.None,
                    StreamBufferSize,
                    useAsync: true);
                fileStream.Seek(offset, SeekOrigin.Begin);

                long written = 0;
                while (true)
                {
                    var read = await body.ReadAsync(buffer.AsMemory(0, StreamBufferSize), ct);
                    if (read == 0) break;
                    if (session.TotalSize >= 0 && session.BytesWritten + written + read > session.TotalSize)
                    {
                        throw new InvalidDataException("Uploaded data exceeds declared file size.");
                    }
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    written += read;
                }

                await fileStream.FlushAsync(ct);
                session.BytesWritten += written;
                session.LastActivityUtc = DateTimeOffset.UtcNow;
                return session.BytesWritten;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task<UploadedFileEntry> CompleteAsync(UploadSession session, CancellationToken ct)
    {
        await session.Gate.WaitAsync(ct);
        try
        {
            if (session.TotalSize >= 0 && session.BytesWritten != session.TotalSize)
            {
                throw new InvalidDataException(
                    string.Create(CultureInfo.InvariantCulture, $"Upload incomplete: received {session.BytesWritten} of {session.TotalSize} bytes."));
            }

            var targetPath = ResolveUniqueUploadPath(session.Directory, session.FileName);
            if (!FileService.IsWithinDirectory(targetPath, session.Directory))
            {
                throw new InvalidDataException($"Invalid target path: {session.FileName}");
            }

            TrySetHidden(session.TempPath, hidden: false);
            File.Move(session.TempPath, targetPath);
            _sessions.TryRemove(session.UploadId, out _);

            return new UploadedFileEntry
            {
                Name = Path.GetFileName(targetPath),
                Path = targetPath,
                Size = session.BytesWritten,
            };
        }
        finally
        {
            session.Gate.Release();
        }
    }

    public async Task AbortAsync(string uploadId, string? sessionId)
    {
        if (!TryGet(uploadId, sessionId, out var session) || session is null) return;
        if (!_sessions.TryRemove(uploadId, out _)) return;
        await session.Gate.WaitAsync();
        try
        {
            TryDeleteFile(session.TempPath);
        }
        finally
        {
            session.Gate.Release();
            session.Gate.Dispose();
        }
    }

    public static async Task<long> StreamToTempFileAsync(Stream source, string tempPath, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferSize);
        try
        {
            await using var fileStream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                StreamBufferSize,
                useAsync: true);
            long total = 0;
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, StreamBufferSize), ct);
                if (read == 0) break;
                await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                total += read;
            }
            await fileStream.FlushAsync(ct);
            return total;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            /* Best-effort cleanup of abandoned temp part files. */
        }
    }

    private void SweepExpired()
    {
        if (_sessions.IsEmpty) return;
        var cutoff = DateTimeOffset.UtcNow - IdleTimeout;
        foreach (var pair in _sessions)
        {
            if (pair.Value.LastActivityUtc < cutoff && _sessions.TryRemove(pair.Key, out var stale))
            {
                TryDeleteFile(stale.TempPath);
                stale.Gate.Dispose();
            }
        }
    }

    private static void TrySetHidden(string path, bool hidden)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            var attrs = File.GetAttributes(path);
            File.SetAttributes(path, hidden ? attrs | FileAttributes.Hidden : attrs & ~FileAttributes.Hidden);
        }
        catch
        {
            /* Ignore attribute errors on filesystems without Hidden support. */
        }
    }
}
