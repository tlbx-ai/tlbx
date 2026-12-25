using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Bench;

public sealed record BenchFile(string Id, string Name, int Size);
public sealed record BenchItem(string Id, string Text, string Topic, string? Detail, bool Done,
    List<BenchFile> Files, string? SessionId, long Revision)
{
    public bool Pinned { get; init; }
    public bool HasDetail { get; init; }
}

public sealed class BenchReadRequest
{
    public string? Id { get; set; }
    public string? Topic { get; set; }
    public string? FileId { get; set; }
}

public sealed record BenchReadResponse(List<BenchItem> Items, string? FileBase64 = null);

public sealed class BenchWriteRequest
{
    public string? Id { get; set; }
    public long? Revision { get; set; }
    public string? Text { get; set; }
    public string? Topic { get; set; }
    public string? Detail { get; set; }
    public bool? Pinned { get; set; }
    public bool? Done { get; set; }
    public bool Delete { get; set; }
    public string? SessionId { get; set; }
    public string? FileName { get; set; }
    public string? FileBase64 { get; set; }
    public string? RemoveFileId { get; set; }
}

public sealed class BenchStore(SettingsService settings, TtyHostSessionManager sessions)
{
    private readonly string _directory = Path.Combine(settings.SettingsDirectory, "bench");
    private readonly Lock _gate = new();
    private List<BenchItem>? _items;
    private string IndexPath => Path.Combine(_directory, "items.json");

    // Publish a replacement snapshot only after its atomic rename succeeds.
    private List<BenchItem> Items => _items ??= File.Exists(IndexPath)
        ? JsonSerializer.Deserialize(File.ReadAllBytes(IndexPath), AppJsonContext.Default.ListBenchItem)
            ?? throw new InvalidDataException("Invalid Bench index.")
        : [];

    private void Save(List<BenchItem> next)
    {
        Directory.CreateDirectory(_directory);
        var temp = IndexPath + ".tmp";
        using (var stream = File.Create(temp))
        {
            JsonSerializer.Serialize(stream, next, AppJsonContext.Default.ListBenchItem);
            stream.Flush(true);
        }
        File.Move(temp, IndexPath, overwrite: true);
        _items = next;
    }

    private BenchItem Find(string id) => Items.Find(i => i.Id == id)
        ?? throw new KeyNotFoundException("Bench item no longer exists.");

    private BenchItem Present(BenchItem item, bool full) => item with
    {
        SessionId = item.SessionId is { } id && sessions.GetSession(id)?.IsRunning == true ? id : null,
        Detail = full ? item.Detail : null
    };

    private static bool Matches(BenchItem item, string? topic) =>
        topic == null || item.Topic.Equals(topic.Trim(), StringComparison.OrdinalIgnoreCase);

    public BenchReadResponse Read(BenchReadRequest request)
    {
        lock (_gate)
        {
            if (request.Id is { } id)
            {
                var item = Find(id);
                var content = request.FileId is { } fileId
                    ? Convert.ToBase64String(File.ReadAllBytes(FilePath(FindFile(item, fileId)))) : null;
                return new([Present(item, true)], content);
            }
            if (request.FileId != null) throw new ArgumentException("Supply id with fileId.");
            return new(Items.Where(i => Matches(i, request.Topic)).Select(i => Present(i, false)).ToList());
        }
    }

    private static BenchFile FindFile(BenchItem item, string id) =>
        item.Files.Find(f => f.Id == id) ?? throw new KeyNotFoundException("Attachment no longer exists.");

    private string FilePath(BenchFile file) => Path.Combine(_directory, Guid.ParseExact(file.Id, "N").ToString("N"));

    public (Stream Stream, string Name) Download(string id, string fileId)
    {
        lock (_gate)
        {
            var file = FindFile(Find(id), fileId);
            return (File.Open(FilePath(file), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete), file.Name);
        }
    }

    private static (string Text, string Topic) Parse(BenchWriteRequest patch, BenchItem? old)
    {
        var text = (patch.Text ?? old?.Text ?? "").Trim();
        var topic = (patch.Topic ?? old?.Topic ?? "").Trim();
        var colon = text.IndexOf(':', StringComparison.Ordinal);
        if (old == null && patch.Topic == null && colon is > 0 and <= 80 &&
            colon + 1 < text.Length && char.IsWhiteSpace(text[colon + 1]) &&
            !text.AsSpan(0, colon).ContainsAny('\r','\n'))
        {
            topic = text[..colon].Trim();
            text = text[(colon + 1)..].Trim();
        }
        if (text.Length is 0 or > 16384 || topic.Length > 120 || topic.Any(char.IsControl) ||
            patch.Detail?.Length > 2_000_000)
            throw new ArgumentException("Text must contain 1–16384 characters. Topic limit 120, detail limit 2 million.");
        return (text, topic);
    }

    public BenchItem? Write(BenchWriteRequest patch)
    {
        lock (_gate)
        {
            var old = patch.Id is { } id ? Find(id) : null;
            if (patch.Revision != null && patch.Revision != old?.Revision)
                throw new InvalidOperationException("Item changed. Reload before editing.");
            var next = new List<BenchItem>(Items);
            if (patch.Delete)
            {
                if (old == null) throw new ArgumentException("Supply id to delete.");
                next.Remove(old);
                Save(next);
                foreach (var file in old.Files) File.Delete(FilePath(file));
                return null;
            }

            var (text, topic) = Parse(patch, old);
            var detail = patch.Detail ?? old?.Detail;
            var files = new List<BenchFile>(old?.Files ?? []);
            var removed = patch.RemoveFileId is { } removeId
                ? FindFile(old ?? throw new ArgumentException("Supply id to remove a file."), removeId) : null;
            if (removed != null) files.Remove(removed);
            BenchFile? added = null;
            byte[]? bytes = null;
            if (patch.FileName != null || patch.FileBase64 != null)
            {
                var name = patch.FileName?.Trim();
                if (string.IsNullOrEmpty(name) || name.Length > 255 || name.Any(char.IsControl) ||
                    name.AsSpan().ContainsAny('/', '\\') || name is "." or ".." || patch.FileBase64 == null)
                    throw new ArgumentException("Supply a plain fileName and fileBase64.");
                bytes = Convert.FromBase64String(patch.FileBase64);
                if (bytes.Length > 10 * 1024 * 1024) throw new ArgumentException("Attachment exceeds 10 MiB.");
                added = new(Guid.NewGuid().ToString("N"), name, bytes.Length);
                files.Add(added);
            }

            var item = new BenchItem(old?.Id ?? Guid.NewGuid().ToString("N"), text, topic, detail,
                patch.Done ?? old?.Done ?? false, files, patch.SessionId ?? old?.SessionId,
                (old?.Revision ?? 0) + 1)
            {
                HasDetail = !string.IsNullOrEmpty(detail),
                Pinned = patch.Pinned ?? old?.Pinned ?? false
            };
            if (old == null) next.Insert(0, item);
            else next[next.IndexOf(old)] = item;
            try
            {
                if (added != null)
                {
                    Directory.CreateDirectory(_directory);
                    File.WriteAllBytes(FilePath(added), bytes!);
                }
                Save(next);
            }
            catch
            {
                if (added != null) File.Delete(FilePath(added));
                throw;
            }
            if (removed != null) File.Delete(FilePath(removed));
            return Present(item, true);
        }
    }

    public List<BenchItem> SelectOpen(string? id, string? topic)
    {
        lock (_gate)
        {
            if ((id == null) == (topic == null)) throw new ArgumentException("Choose an item or a topic.");
            var items = Items.Where(i => !i.Done && (id != null ? i.Id == id : Matches(i, topic))).ToList();
            return items.Count > 0 ? items : throw new InvalidOperationException("No open items.");
        }
    }

    public void Link(List<BenchItem> items, string sessionId)
    {
        lock (_gate)
        {
            // An edit during bootstrap takes precedence over a delayed association.
            var selected = items.ToDictionary(i => i.Id, StringComparer.Ordinal);
            Save(Items.Select(i => selected.TryGetValue(i.Id, out var original) && original.Revision == i.Revision
                ? i with { SessionId = sessionId, Revision = i.Revision + 1 } : i).ToList());
        }
    }
}
