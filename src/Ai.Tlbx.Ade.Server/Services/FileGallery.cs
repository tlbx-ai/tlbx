using System.Diagnostics;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Git;

namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>One metadata stream per gallery. Only visible tiles request image bytes.</summary>
internal static class FileGallery
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".apng", ".gif", ".webp", ".svg", ".bmp", ".avif", ".ico"
    };

    internal static async Task StreamAsync(HttpContext context, string root, bool showHidden, bool showIgnored, bool recursive)
    {
        var ct = context.RequestAborted;
        var response = context.Response;
        response.ContentType = "application/x-ndjson";
        response.Headers.CacheControl = "no-store";
        response.Headers.XContentTypeOptions = "nosniff";
        var options = new EnumerationOptions
        {
            AttributesToSkip = FileAttributes.ReparsePoint | (showHidden ? 0 : FileAttributes.Hidden),
            IgnoreInaccessible = false
        };
        var pending = new Stack<(string Folder, string? Repo)>();
        pending.Push((root, null));
        var elapsed = Stopwatch.StartNew();
        var skipped = 0;
        var batch = new List<FileSystemInfo>(256);
        using var json = new Utf8JsonWriter(response.BodyWriter);
        async Task FlushAsync(bool complete)
        {
            json.WriteStartObject();
            json.WriteNumber("skipped", skipped);
            json.WriteBoolean("complete", complete);
            json.WriteEndObject();
            json.WriteEndArray();
            json.Flush();
            await response.WriteAsync("\n", ct);
            await response.Body.FlushAsync(ct);
            json.Reset(response.BodyWriter);
            elapsed.Restart();
        }

        // Each line contains [relative path, UTC milliseconds, optional size] entries, then scan status.
        // Sibling navigation also supports size ordering without requesting a full directory listing.
        bool FlushDue() => json.BytesCommitted + json.BytesPending >= 16384 || elapsed.ElapsedMilliseconds >= 100;
        json.WriteStartArray();
        while (pending.TryPop(out var current))
        {
            ct.ThrowIfCancellationRequested();
            var (folder, repo) = current;
            async Task ProcessBatchAsync()
            {
                if (batch.Count == 0) return;
                var relative = repo is null ? [] : batch.Select(item =>
                    Path.GetRelativePath(repo, item.FullName).Replace(Path.DirectorySeparatorChar, '/')).ToArray();
                var ignored = repo is null ? null : await GitCommandRunner.GetIgnoredPathsAsync(repo, relative);
                for (var i = 0; i < batch.Count; i++)
                {
                    if (ignored?.Contains(relative[i]) == true) continue;
                    var item = batch[i];
                    if (item is DirectoryInfo)
                    {
                        pending.Push((item.FullName, repo));
                        continue;
                    }
                    var stamp = new DateTimeOffset(item.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    json.WriteStartArray();
                    json.WriteStringValue(Path.GetRelativePath(root, item.FullName));
                    json.WriteNumberValue(stamp);
                    if (!recursive) json.WriteNumberValue(((FileInfo)item).Length);
                    json.WriteEndArray();
                }
                batch.Clear();
            }
            try
            {
                if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
                // Only discover the working tree at the root and at nested Git boundaries.
                if (!showIgnored && (folder == root || Path.Exists(Path.Combine(folder, ".git"))))
                    repo = await GitCommandRunner.GetRepoRootAsync(folder);
                foreach (var item in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    if (item is DirectoryInfo ? recursive : Extensions.Contains(item.Extension)) batch.Add(item);
                    if (batch.Count >= 256 || elapsed.ElapsedMilliseconds >= 100)
                    {
                        await ProcessBatchAsync();
                        if (FlushDue())
                        {
                            await FlushAsync(false);
                            json.WriteStartArray();
                        }
                    }
                }
                await ProcessBatchAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ct.ThrowIfCancellationRequested();
                batch.Clear();
                skipped++;
            }
            if (FlushDue())
            {
                await FlushAsync(false);
                json.WriteStartArray();
            }
        }
        await FlushAsync(true);
    }
}
