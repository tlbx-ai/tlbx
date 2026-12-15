using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Services.Git;

namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>One filesystem listing and visibility policy for tree, modal and dock.</summary>
public static class FileDirectoryService
{
    public static async Task<(FileTreeEntry[] Entries, FileVisibilitySummary Visibility, string? RepoRoot)> ReadAsync(
        string path, string logicalPath, bool showHidden, bool showIgnored, Func<string, Task<string?>> accessiblePath)
    {
        // The endpoint has already resolved and authorized this directory. Only links
        // need another target authorization. Never sample file contents during enumeration.
        var entries = new DirectoryInfo(path).EnumerateFileSystemInfos().ToList();
        var repoRoot = await GitCommandRunner.GetRepoRootAsync(path);
        // Git reports a physical root even when the listing uses an alias such as macOS /var.
        // Resolve the parent only: a symlink entry belongs to this worktree, not to its target.
        var relative = repoRoot is null ? [] : entries.Select(entry =>
            Path.GetRelativePath(repoRoot, entry.FullName).Replace(Path.DirectorySeparatorChar, '/')).ToArray();
        var ignored = repoRoot is null ? null : await GitCommandRunner.GetIgnoredPathsAsync(repoRoot, relative);
        var summary = new FileVisibilitySummary { TotalCount = entries.Count, IsGitRepo = repoRoot is not null,
            IgnoreAvailable = repoRoot is null || ignored is not null };
        var result = new List<FileTreeEntry>();
        for (var i = 0; i < entries.Count; i++)
        {
            var fsInfo = entries[i];
            var entryPath = fsInfo.FullName;
            FileAttributes attributes;
            try
            {
                attributes = fsInfo.Attributes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Skip unreadable/reserved OS entries (e.g. stray Windows "nul" device files or broken links).
                summary.ExcludedCount++;
                continue;
            }

            if ((int)attributes == -1)
            {
                summary.ExcludedCount++;
                continue;
            }

            var hidden = (attributes & FileAttributes.Hidden) != 0;
            var isIgnored = ignored?.Contains(relative[i]) == true;
            if (hidden) summary.HiddenCount++;
            if (isIgnored) summary.IgnoredCount++;
            if ((!showHidden && hidden) || (!showIgnored && isIgnored)) { summary.ExcludedCount++; continue; }
            var isDirectory = (attributes & FileAttributes.Directory) != 0;
            var entry = new FileTreeEntry { Name = fsInfo.Name, FullPath = Path.Combine(logicalPath, fsInfo.Name),
                IsDirectory = isDirectory, IsHidden = hidden, IsIgnored = isIgnored };
            try
            {
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    var target = await accessiblePath(entryPath);
                    if (target is null) { result.Add(entry); continue; }
                    fsInfo = Directory.Exists(target) ? new DirectoryInfo(target) : new FileInfo(target);
                    entry.IsDirectory = fsInfo is DirectoryInfo;
                }
                entry.Modified = fsInfo.LastWriteTimeUtc;
                if (fsInfo is FileInfo file)
                {
                    entry.Size = file.Length;
                    entry.MimeType = FileService.GetMimeType(file.Name);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // Keep the entry visible even if stat/metadata fails on a locked or special file.
            }
            result.Add(entry);
        }
        summary.ShownCount = result.Count;
        return (result.OrderByDescending(entry => entry.IsDirectory)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal).ToArray(), summary, repoRoot);
    }
}
