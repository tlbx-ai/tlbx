using Ai.Tlbx.Ade.Server.Services;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class FileExplorerTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("tlbx-explorer-").FullName;

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void ClipboardPathsRoundTrip()
    {
        var path = Path.Combine(root, "A..B # ü.txt");
        File.WriteAllText(path, "hello");
        foreach (var address in new[] { path, $"\"{path}\"", $"'{path}'", new Uri(path).AbsoluteUri })
        {
            var normalized = FileService.NormalizeRequestedPath(address);
            Assert.Equal(path, normalized);
            Assert.True(FileService.ValidatePath(normalized, out _));
            var description = FileNavigationService.Describe(normalized, _ => true);
            Assert.Equal(path, description.File?.FullPath);
            Assert.Equal(root, description.ParentPath);
            Assert.True(description.File?.IsText);
        }
        Assert.False(FileService.ValidatePath(Path.Combine(root, "..", "outside"), out _));
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), FileService.NormalizeRequestedPath("~"));
    }

    [Fact]
    public async Task DirectoryAliasKeepsItsOwnAncestryAndChecksLinks()
    {
        var real = Directory.CreateDirectory(Path.Combine(root, "Real")).FullName;
        var alias = Path.Combine(root, "Alias");
        Directory.CreateSymbolicLink(alias, real);
        var document = Path.Combine(real, "note.txt");
        File.WriteAllText(document, "linked");
        File.CreateSymbolicLink(Path.Combine(real, "shortcut"), "note.txt");
        var description = FileNavigationService.Describe(alias + Path.DirectorySeparatorChar, _ => true);
        Assert.Equal(alias, description.Path);
        Assert.Equal(root, description.ParentPath);
        Assert.Equal(alias, description.Breadcrumbs.Last().Path);
        Assert.Equal(FileDocumentService.ResolvePath(document), FileDocumentService.ResolvePath(Path.Combine(alias, "shortcut")));
        var listing = await FileDirectoryService.ReadAsync(FileDocumentService.ResolvePath(alias), alias, true, true,
            path => Task.FromResult<string?>(FileDocumentService.ResolvePath(path)));
        Assert.All(listing.Entries, entry => Assert.Equal(Path.Combine(alias, entry.Name), entry.FullPath));
        Assert.Equal(6L, listing.Entries.Single(entry => entry.Name == "shortcut").Size);
        Assert.Throws<UnauthorizedAccessException>(() =>
            FileNavigationService.Describe(alias, path => path != FileDocumentService.ResolvePath(real)));
    }

    [Fact]
    public async Task ListingDefersContentAndResolvesOnlyLinks()
    {
        for (var i = 0; i < 512; i++) File.WriteAllText(Path.Combine(root, "file" + i.ToString(System.Globalization.CultureInfo.InvariantCulture)), "data");
        var listing = await FileDirectoryService.ReadAsync(FileDocumentService.ResolvePath(root), root, true, true,
            _ => throw new InvalidOperationException("Ordinary entries should use enumeration metadata"));
        Assert.Equal(512, listing.Entries.Length);
        Assert.All(listing.Entries, entry => { Assert.Null(entry.IsText); Assert.Equal(4L, entry.Size); });
    }

    [Fact]
    public void SearchUsesWholeSegmentsAndHostCase()
    {
        var file = Path.Combine(root, "ReadMe");
        File.WriteAllText(file, "first");
        Assert.Null(FileService.SearchTree(root, "Me", 2));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(file, FileService.SearchTree(root, "README", 2));
            Assert.Equal(file, FileNavigationService.Describe(Path.Combine(root, "README"), _ => true).Path);
            Assert.Equal(@"C:\", FileService.NormalizeRequestedPath("C:"));
            return;
        }
        Assert.Null(FileService.SearchTree(root, "README", 2));
        var literal = Path.Combine(root, @"one\two ");
        File.WriteAllText(literal, "unix");
        Assert.Equal(literal, FileService.NormalizeRequestedPath(literal));
        Assert.Equal(literal, FileService.SearchTree(root, @"one\two ", 2));
        var other = Path.Combine(root, "README");
        if (File.Exists(other)) return; // Case-insensitive APFS
        File.WriteAllText(other, "second");
        Assert.Equal(other, FileService.SearchTree(root, "README", 2));
        Assert.Equal(file, FileService.SearchTree(root, "ReadMe", 2));
    }

    [Fact]
    public void CyclicLinksFailWithoutRecursiveTraversal()
    {
        Directory.CreateSymbolicLink(Path.Combine(root, "a"), "b");
        Directory.CreateSymbolicLink(Path.Combine(root, "b"), "a");
        Assert.ThrowsAny<IOException>(() => FileDocumentService.ResolvePath(Path.Combine(root, "a")));
    }
}
