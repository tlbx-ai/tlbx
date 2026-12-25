using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Audit;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Policy;

public sealed class AuditLogServiceTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tlbx-audit-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void SecretRedactor_ScrubsBearerApiKeysPasswordsPemBlocksAndDynamicSecrets()
    {
        const string input =
            "Authorization: Bearer eyJhbGciOiJSUzI1NiJ9.secretpayload.sig " +
            "key=sk-proj-1234567890abcdefghijklmnop " +
            "token=mtk_0123456789ab_0123456789abcdef0123456789abcdef " +
            "password=SuperSecretPassword123 " +
            "vault=MyCorpVaultSecretValue999";

        var redacted = AuditSecretRedactor.Redact(input, ["MyCorpVaultSecretValue999"]);

        Assert.NotNull(redacted);
        Assert.DoesNotContain("secretpayload", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("sk-proj-1234567890", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("mtk_0123456789ab_", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("SuperSecretPassword123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("MyCorpVaultSecretValue999", redacted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AuditLogService_WritesRedactedJsonlAndExposesRecentRingBuffer()
    {
        var auditDir = Path.Combine(_tempDir, "audit");
        var policy = EffectivePolicyService.CreateFromPolicy(new EnterprisePolicy
        {
            Enforced = true,
            OrganizationName = "Audit Corp",
            Audit = new AuditPolicy
            {
                Enabled = true,
                LogTerminalInput = false,
                FileDirectory = auditDir,
                WindowsEventLog = false,
                StdoutJson = false
            }
        });

        await using var audit = new AuditLogService(policy, auditDir, "12.26.1-dev");
        Assert.True(audit.IsEnabled);
        Assert.False(audit.LogTerminalInput);

        audit.RegisterSensitiveValue("CorpDbPassword_2026!");
        audit.Record(
            category: "policy",
            action: "policy.deny",
            outcome: "deny",
            actor: "alice@corp.internal",
            sourceIp: "127.0.0.1",
            policyKey: "link.enabled",
            target: "POST /api/connect/create",
            detail: "Denied request with Bearer secretTokenValue12345 and CorpDbPassword_2026!");

        await audit.FlushAsync(TestContext.Current.CancellationToken);
        var recent = audit.GetRecentEvents(10);
        Assert.True(recent.Enabled);
        Assert.False(recent.LogTerminalInput);
        Assert.Single(recent.Events);

        await audit.DisposeAsync();

        var files = Directory.GetFiles(auditDir, "audit-*.jsonl");
        Assert.Single(files);

        var lines = await File.ReadAllLinesAsync(files[0], TestContext.Current.CancellationToken);
        Assert.Single(lines);

        Assert.DoesNotContain("secretTokenValue12345", lines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("CorpDbPassword_2026!", lines[0], StringComparison.Ordinal);

        var parsed = JsonSerializer.Deserialize(lines[0], AuditJsonContext.Default.AuditEvent);
        Assert.NotNull(parsed);
        Assert.Equal("policy.deny", parsed.Action);
        Assert.Equal("deny", parsed.Outcome);
        Assert.Equal("alice@corp.internal", parsed.Actor);
        Assert.Equal("link.enabled", parsed.PolicyKey);
        Assert.Equal("Audit Corp", parsed.OrganizationName);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
