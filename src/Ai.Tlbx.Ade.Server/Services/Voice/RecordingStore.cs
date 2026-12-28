using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Voice;

public sealed record RecordingEntry(
    string Id,
    string Title,
    string FileName,
    string ContentType,
    long SizeBytes,
    int DurationSeconds,
    DateTimeOffset CreatedAt,
    string Source,
    string? Transcript = null,
    string TranscriptStatus = "none",
    string? TranscriptError = null,
    DateTimeOffset? TranscribedAt = null);

public sealed record RecordingListResponse(List<RecordingEntry> Recordings);

public sealed class RecordingUploadStartRequest
{
    public string? Id { get; set; }
    public string? Title { get; set; }
    public string? FileName { get; set; }
    public string? ContentType { get; set; }
    public int DurationSeconds { get; set; }
    public long? CreatedAtMs { get; set; }
    public string? Source { get; set; }
}

public sealed record RecordingUploadStartResponse(
    string UploadId,
    string RecordingId,
    bool AlreadyExists,
    RecordingEntry? Recording = null);

public sealed record RecordingUploadChunkResponse(string UploadId, long ReceivedBytes);

public sealed class RecordingStore
{
    public const long MaxRecordingBytes = 24 * 1024 * 1024; // 24 MiB (~65 min @ 48 kbps AAC-LC, fits OpenAI 25 MB API limit)
    public const int MaxChunkBytes = 512 * 1024;

    private readonly string _directory;
    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<string, ActiveUpload> _uploads = new(StringComparer.Ordinal);
    private List<RecordingEntry>? _items;

    private sealed class ActiveUpload(
        string uploadId,
        string recordingId,
        string tempPath,
        string title,
        string fileName,
        string contentType,
        int durationSeconds,
        DateTimeOffset createdAt,
        string source)
    {
        public string UploadId { get; } = uploadId;
        public string RecordingId { get; } = recordingId;
        public string TempPath { get; } = tempPath;
        public string Title { get; } = title;
        public string FileName { get; } = fileName;
        public string ContentType { get; } = contentType;
        public int DurationSeconds { get; } = durationSeconds;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public string Source { get; } = source;
        public Lock WriteGate { get; } = new();
        public long ReceivedBytes;
        public DateTimeOffset LastTouchedUtc = DateTimeOffset.UtcNow;
    }

    public RecordingStore(SettingsService settings) : this(Path.Combine(settings.SettingsDirectory, "recordings"))
    {
    }

    public RecordingStore(string directory)
    {
        _directory = directory;
    }

    private string IndexPath => Path.Combine(_directory, "index.json");

    private List<RecordingEntry> LoadUnlocked() => _items ??= File.Exists(IndexPath)
        ? JsonSerializer.Deserialize(File.ReadAllBytes(IndexPath), AppJsonContext.Default.ListRecordingEntry)
            ?? []
        : [];

    private void SaveUnlocked(List<RecordingEntry> next)
    {
        Directory.CreateDirectory(_directory);
        var temp = IndexPath + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, next, AppJsonContext.Default.ListRecordingEntry);
            stream.Flush(true);
        }
        File.Move(temp, IndexPath, overwrite: true);
        _items = next;
    }

    private static string NormalizeId(string? rawId)
    {
        if (string.IsNullOrWhiteSpace(rawId)) return Guid.NewGuid().ToString("N");
        var trimmed = rawId.Trim();
        if (trimmed.Length is < 4 or > 64)
            throw new ArgumentException("Recording ID must be between 4 and 64 characters.");
        foreach (var ch in trimmed)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_'))
                throw new ArgumentException("Recording ID contains invalid characters.");
        }
        return trimmed;
    }

    private static string NormalizeContentType(string? raw)
    {
        var ct = (raw ?? "audio/mp4").Trim().ToLowerInvariant();
        return ct switch
        {
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "audio/mp4",
            "audio/mpeg" or "audio/mp3" => "audio/mpeg",
            "audio/wav" or "audio/wave" or "audio/x-wav" => "audio/wav",
            "audio/webm" => "audio/webm",
            "audio/ogg" => "audio/ogg",
            _ => "audio/mp4"
        };
    }

    private static string ExtensionFor(string contentType) => contentType switch
    {
        "audio/mpeg" => ".mp3",
        "audio/wav" => ".wav",
        "audio/webm" => ".webm",
        "audio/ogg" => ".ogg",
        _ => ".m4a"
    };

    private static string NormalizeFileName(string? raw, string recordingId, string contentType)
    {
        var ext = ExtensionFor(contentType);
        var clean = (raw ?? "").Trim();
        if (string.IsNullOrEmpty(clean) || clean.Length > 180 || clean.Any(char.IsControl) ||
            clean.AsSpan().ContainsAny('/', '\\') || clean is "." or "..")
        {
            return $"meeting-{recordingId}{ext}";
        }
        return clean;
    }

    private string AudioPath(string recordingId, string contentType) =>
        Path.Combine(_directory, recordingId + ExtensionFor(contentType));

    private void PruneStaleUploads()
    {
        var cutoff = DateTimeOffset.UtcNow.AddMinutes(-30);
        foreach (var pair in _uploads)
        {
            if (pair.Value.LastTouchedUtc < cutoff && _uploads.TryRemove(pair.Key, out var stale))
            {
                try { if (File.Exists(stale.TempPath)) File.Delete(stale.TempPath); } catch { }
            }
        }
    }

    public List<RecordingEntry> List()
    {
        lock (_gate)
        {
            return LoadUnlocked()
                .OrderByDescending(static r => r.CreatedAt)
                .ToList();
        }
    }

    public RecordingEntry? Get(string id)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            return LoadUnlocked().Find(r => string.Equals(r.Id, normalized, StringComparison.Ordinal));
        }
    }

    public RecordingUploadStartResponse StartUpload(RecordingUploadStartRequest request)
    {
        PruneStaleUploads();
        var recordingId = NormalizeId(request.Id);
        lock (_gate)
        {
            var existing = LoadUnlocked().Find(r => string.Equals(r.Id, recordingId, StringComparison.Ordinal));
            if (existing is not null)
            {
                return new RecordingUploadStartResponse("", existing.Id, AlreadyExists: true, Recording: existing);
            }
        }

        var contentType = NormalizeContentType(request.ContentType);
        var createdAt = request.CreatedAtMs is > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(request.CreatedAtMs.Value)
            : DateTimeOffset.UtcNow;
        var duration = Math.Clamp(request.DurationSeconds, 0, 24 * 3600);
        var source = string.IsNullOrWhiteSpace(request.Source) ? "watch" : request.Source.Trim().ToLowerInvariant();
        if (source.Length > 32 || source.Any(char.IsControl)) source = "watch";
        var defaultTitle = string.Create(CultureInfo.InvariantCulture, $"Meeting {createdAt.ToLocalTime():yyyy-MM-dd HH:mm}");
        var title = string.IsNullOrWhiteSpace(request.Title) ? defaultTitle : request.Title.Trim();
        if (title.Length > 160) title = title[..160];
        var fileName = NormalizeFileName(request.FileName, recordingId, contentType);

        Directory.CreateDirectory(_directory);
        var uploadId = Guid.NewGuid().ToString("N");
        var tempPath = Path.Combine(_directory, $".upload-{uploadId}.part");
        using (File.Create(tempPath)) { }

        var upload = new ActiveUpload(uploadId, recordingId, tempPath, title, fileName, contentType, duration, createdAt, source);
        _uploads[uploadId] = upload;
        return new RecordingUploadStartResponse(uploadId, recordingId, AlreadyExists: false);
    }

    public RecordingUploadChunkResponse AppendChunk(string uploadId, ReadOnlySpan<byte> chunk)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || !_uploads.TryGetValue(uploadId, out var upload))
            throw new KeyNotFoundException("Upload session not found.");
        if (chunk.Length > MaxChunkBytes)
            throw new ArgumentException("Chunk exceeds maximum chunk size.");

        lock (upload.WriteGate)
        {
            if (upload.ReceivedBytes + chunk.Length > MaxRecordingBytes)
                throw new InvalidOperationException("Recording exceeds the 24 MiB limit.");
            using (var stream = new FileStream(upload.TempPath, FileMode.Append, FileAccess.Write, FileShare.None))
            {
                stream.Write(chunk);
            }
            upload.ReceivedBytes += chunk.Length;
            upload.LastTouchedUtc = DateTimeOffset.UtcNow;
            return new RecordingUploadChunkResponse(upload.UploadId, upload.ReceivedBytes);
        }
    }

    public RecordingEntry CompleteUpload(string uploadId)
    {
        if (string.IsNullOrWhiteSpace(uploadId) || !_uploads.TryRemove(uploadId, out var upload))
            throw new KeyNotFoundException("Upload session not found.");

        lock (upload.WriteGate)
        {
            if (upload.ReceivedBytes <= 0 || !File.Exists(upload.TempPath))
            {
                try { if (File.Exists(upload.TempPath)) File.Delete(upload.TempPath); } catch { }
                throw new ArgumentException("Recording payload is empty.");
            }

            var finalPath = AudioPath(upload.RecordingId, upload.ContentType);
            lock (_gate)
            {
                var items = LoadUnlocked();
                var existing = items.Find(r => string.Equals(r.Id, upload.RecordingId, StringComparison.Ordinal));
                if (existing is not null)
                {
                    try { File.Delete(upload.TempPath); } catch { }
                    return existing;
                }

                File.Move(upload.TempPath, finalPath, overwrite: true);
                var entry = new RecordingEntry(
                    Id: upload.RecordingId,
                    Title: upload.Title,
                    FileName: upload.FileName,
                    ContentType: upload.ContentType,
                    SizeBytes: upload.ReceivedBytes,
                    DurationSeconds: upload.DurationSeconds,
                    CreatedAt: upload.CreatedAt,
                    Source: upload.Source);
                var next = new List<RecordingEntry>(items.Count + 1) { entry };
                next.AddRange(items);
                SaveUnlocked(next);
                return entry;
            }
        }
    }

    public (Stream Stream, RecordingEntry Entry) OpenAudio(string id)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            var entry = LoadUnlocked().Find(r => string.Equals(r.Id, normalized, StringComparison.Ordinal))
                ?? throw new KeyNotFoundException("Recording not found.");
            var path = AudioPath(entry.Id, entry.ContentType);
            if (!File.Exists(path))
                throw new KeyNotFoundException("Recording audio file is missing.");
            return (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete), entry);
        }
    }

    public RecordingEntry UpdateTranscript(string id, string status, string? transcript, string? error)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            var items = LoadUnlocked();
            var idx = items.FindIndex(r => string.Equals(r.Id, normalized, StringComparison.Ordinal));
            if (idx < 0) throw new KeyNotFoundException("Recording not found.");
            var existing = items[idx];
            var updated = existing with
            {
                TranscriptStatus = status,
                Transcript = transcript ?? existing.Transcript,
                TranscriptError = error,
                TranscribedAt = string.Equals(status, "done", StringComparison.Ordinal)
                    ? DateTimeOffset.UtcNow
                    : existing.TranscribedAt
            };
            var next = new List<RecordingEntry>(items) { [idx] = updated };
            SaveUnlocked(next);
            return updated;
        }
    }

    public bool Delete(string id)
    {
        var normalized = NormalizeId(id);
        lock (_gate)
        {
            var items = LoadUnlocked();
            var existing = items.Find(r => string.Equals(r.Id, normalized, StringComparison.Ordinal));
            if (existing is null) return false;
            var next = items.Where(r => !string.Equals(r.Id, normalized, StringComparison.Ordinal)).ToList();
            SaveUnlocked(next);
            var path = AudioPath(existing.Id, existing.ContentType);
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            return true;
        }
    }
}
