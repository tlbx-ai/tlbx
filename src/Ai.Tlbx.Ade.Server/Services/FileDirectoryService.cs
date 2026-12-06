using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Services.Git;

namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>One filesystem listing and visibility policy for tree, modal and dock.</summary>
public static class FileDirectoryService
{
    public static async Task<(FileTreeEntry[] Entries, FileVisibilitySummary Visibility)> ReadAsync(
        string path, bool showHidden, bool showIgnored, Func<string, Task<string?>> accessiblePath)
    {
        var directoryInfo = new DirectoryInfo(path);
        var entries = new List<FileSystemInfo>();
        try
        {
            foreach (var info in directoryInfo.EnumerateFileSystemInfos())
            {
                entries.Add(info);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            throw;
        }

        var repoRoot = await GitCommandRunner.GetRepoRootAsync(path);
        var physicalParent = FileDocumentService.ResolvePath(path);
        // Git reports a physical root even when the listing uses an alias such as macOS /var.
        // Resolve the parent only: a symlink entry belongs to this worktree, not to its target.
        var relative = repoRoot is null ? [] : entries.Select(entry =>
            Path.GetRelativePath(repoRoot, Path.Combine(physicalParent, entry.Name)).Replace('\\', '/')).ToArray();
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
            var entry = new FileTreeEntry { Name = fsInfo.Name, FullPath = entryPath,
                IsDirectory = isDirectory, IsHidden = hidden, IsIgnored = isIgnored };
            try
            {
                var canonical = await accessiblePath(entryPath);
                if (canonical is not null)
                {
                    entry.Modified = File.GetLastWriteTimeUtc(canonical);
                    if (!isDirectory)
                    {
                        var info = FileService.GetFileInfo(canonical, fresh: true);
                        entry.Size = info.Size; entry.MimeType = info.MimeType; entry.IsText = info.IsText;
                    }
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
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase).ToArray(), summary);
    }
}
