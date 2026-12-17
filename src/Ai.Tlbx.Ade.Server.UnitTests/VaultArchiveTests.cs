using System.Security.Cryptography;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class VaultArchiveTests : IDisposable
{
    // Frozen export fixture. Keep each released format here even after the writer changes.
    private const string VersionOne = """
        {"schemaVersion":1,"entries":[
          {"name":"demo","description":"Example","tags":["one"],"fields":{"password":"a\nb","cert":"AP8="},"binaryFields":["cert"]},
          {"name":"demo (2)","description":"","tags":[],"fields":{"token":"old"},"binaryFields":[]}
        ]}
        """;

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tlbx-vault-");
    private readonly TestStorage _storage = new();
    private SecretVault Open() => new(_directory.FullName, _storage);
    private static VaultArchive ReadFixture() => JsonSerializer.Deserialize(VersionOne, VaultJsonContext.Default.VaultArchive)!;

    [Fact]
    public void VersionOnePreservesFieldsAcrossReopenAndRename()
    {
        var vault = Open();
        var archive = ReadFixture();
        vault.Set(new VaultEntry { Name = "demo", Fields = new(StringComparer.Ordinal) { ["token"] = "original" } }, null);
        Assert.Equal(new VaultImportResult(2, 0, 1), vault.Import(archive, "rename"));

        var reopened = Open();
        Assert.Equal("original", reopened.Get("demo").Fields["token"]);
        Assert.Equal("old", reopened.Get("demo (2)").Fields["token"]);
        var entry = Assert.Single(reopened.Export().Entries, e => e.Name == "demo (3)");
        Assert.Equal("Example", entry.Description);
        Assert.Equal("one", Assert.Single(entry.Tags));
        Assert.Equal("a\nb", entry.Fields["password"]);
        Assert.Equal("cert", Assert.Single(entry.BinaryFields));
        Assert.Equal("AP8=", entry.Fields["cert"]);
        Assert.Equal(new VaultImportResult(0, 2, 0), reopened.Import(archive, "skip"));
        Assert.Equal(new VaultImportResult(2, 0, 0), reopened.Import(archive, "overwrite"));
        Assert.Equal("AP8=", reopened.Get("demo").Fields["cert"]);
    }

    [Fact]
    public void InvalidArchiveNeverPartiallyOverwritesExistingEntries()
    {
        var vault = Open();
        var archive = ReadFixture();
        vault.Import(archive, "skip");
        archive.Entries[0].Fields["password"] = "new";
        archive.Entries[1] = archive.Entries[1] with { BinaryFields = ["missing"] };
        Assert.Throws<ArgumentException>(() => vault.Import(archive, "overwrite"));
        Assert.Equal("a\nb", vault.Get("demo").Fields["password"]);
    }

    [Fact]
    public void MissingKeyCannotSilentlyReinitializeVault()
    {
        Open().Import(ReadFixture(), "skip");
        var missing = new SecretVault(_directory.FullName, new TestStorage());
        Assert.Throws<CryptographicException>(() => missing.Export());
        Assert.Equal("old", Open().Get("demo (2)").Fields["token"]);
    }

    public void Dispose() => _directory.Delete(recursive: true);

    private sealed class TestStorage : ISecretStorage
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
        public bool LoadFailed => false;
        public string? LoadError => null;
        public string? GetSecret(string key) => _keys.GetValueOrDefault(key);
        public void SetSecret(string key, string value) => _keys[key] = value;
        public void DeleteSecret(string key) => _keys.Remove(key);
    }
}
