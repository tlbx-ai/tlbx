using Ai.Tlbx.Ade.Server.Models.Files;

namespace Ai.Tlbx.Ade.Server.Services;

/// <summary>Resolves directory hierarchy within the caller's existing path permissions.</summary>
public static class FileNavigationService
{
    public static FileNavigationResponse Describe(string path, Func<string, bool> isAccessible)
    {
        var hierarchy = new List<(string Logical, string Physical)>();
        var physical = FileDocumentService.ResolveHierarchy(path, hierarchy);
        var fullPath = hierarchy[^1].Logical;
        if (!isAccessible(fullPath) || !isAccessible(physical))
            throw new UnauthorizedAccessException();
        var directory = Directory.Exists(physical);
        var breadcrumbs = new List<FileNavigationLocation>();
        string? parent = null;
        for (var index = hierarchy.Count - 1; index >= 0; index--)
        {
            var (logical, resolved) = hierarchy[index];
            if (index == hierarchy.Count - 1)
            {
                if (!directory) continue;
            }
            else if (!isAccessible(logical) || !isAccessible(resolved) || !Directory.Exists(resolved))
                break;
            if (index == hierarchy.Count - 2) parent = logical;
            breadcrumbs.Add(new FileNavigationLocation { Path = logical, Name = LocationName(logical) });
        }
        breadcrumbs.Reverse();
        FileTreeEntry? file = null;
        if (!directory && File.Exists(physical))
        {
            var info = FileService.GetFileInfo(physical, fresh: true);
            file = new FileTreeEntry { Name = Path.GetFileName(fullPath), FullPath = fullPath, IsDirectory = false,
                Size = info.Size, MimeType = info.MimeType, IsText = info.IsText };
        }
        return new FileNavigationResponse
        {
            Path = fullPath,
            ParentPath = parent,
            Exists = file is not null || directory,
            IsDirectory = directory,
            Breadcrumbs = breadcrumbs.ToArray(),
            File = file
        };
    }

    public static string LocationName(string path) =>
        Directory.GetParent(path) is null ? path : Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
}
