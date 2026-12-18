using Ai.Tlbx.Ade.Server.Services.Secrets;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class SecretPromptServiceTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("tlbx-secret-prompt-");
    private readonly TestStorage _storage = new();

    [Fact]
    public async Task RequestAndSubmit_SavesToVaultWithoutReturningPlaintext()
    {
        var vault = new SecretVault(_directory.FullName, _storage);
        var svc = new SecretPromptService(vault);
        string? observedRequestId = null;
        svc.OnStateChanged += msg =>
        {
            if (msg.Action == "pending") observedRequestId = msg.RequestId;
        };

        var task = svc.RequestAsync(new SecretPromptRequest
        {
            Name = "rdp-brain",
            Purpose = "Test local RDP connection",
            Tags = ["rdp"]
        }, "sess-1", "Brain test", CancellationToken.None);

        Assert.NotNull(observedRequestId);
        Assert.Single(svc.GetSnapshot().Items);

        var submitResult = svc.Submit(observedRequestId!, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["username"] = "johannes",
            ["password"] = "SuperSecret!123"
        });

        var result = await task;
        Assert.Equal("saved", result.Status);
        Assert.Equal("saved", submitResult.Status);
        Assert.Equal("rdp-brain", result.Name);
        Assert.Equal("secret://rdp-brain/username", result.References["username"]);
        Assert.Equal("secret://rdp-brain/password", result.References["password"]);
        Assert.Empty(svc.GetSnapshot().Items);

        // Verify plaintext was persisted encrypted in vault and never leaked in Note/Reason.
        Assert.DoesNotContain("SuperSecret!123", result.Note ?? string.Empty, StringComparison.Ordinal);
        var stored = vault.Get("rdp-brain");
        Assert.Equal("johannes", stored.Fields["username"]);
        Assert.Equal("SuperSecret!123", stored.Fields["password"]);
    }

    [Fact]
    public async Task Cancel_ResolvesPromptAsCancelledWithoutSaving()
    {
        var vault = new SecretVault(_directory.FullName, _storage);
        var svc = new SecretPromptService(vault);
        string? observedRequestId = null;
        svc.OnStateChanged += msg =>
        {
            if (msg.Action == "pending") observedRequestId = msg.RequestId;
        };

        var task = svc.RequestAsync(new SecretPromptRequest
        {
            Name = "rdp-cancel",
            Purpose = "Should not be saved"
        }, null, null, CancellationToken.None);

        Assert.NotNull(observedRequestId);
        svc.Cancel(observedRequestId!, "User declined.");

        var result = await task;
        Assert.Equal("cancelled", result.Status);
        Assert.Equal("User declined.", result.Reason);
        Assert.Empty(vault.List());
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
