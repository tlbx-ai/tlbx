using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests.Policy;

public sealed class EnterprisePolicyLoaderTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "tlbx-policyloader-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void BuiltInProfiles_AllValidateAndEnforceExpectedDefaults()
    {
        foreach (var profileName in EnterprisePolicyProfiles.ValidProfileNames)
        {
            Assert.True(EnterprisePolicyProfiles.TryCreate(profileName, out var policy, "Acme Corp", "https://lnk.acme.internal"));
            EnterprisePolicyLoader.ValidatePolicy(policy, "unit-test");
            Assert.True(policy.Enforced);
            Assert.Equal("Acme Corp", policy.OrganizationName);
            Assert.Equal(profileName, policy.ProfileName);
            // DACH Betriebsrat & GDPR invariant: terminal keystroke logging is ALWAYS false by default
            Assert.False(policy.Audit.LogTerminalInput);
            Assert.True(policy.Audit.Enabled);
            Assert.False(policy.Agents.AllowYoloMode);
        }

        Assert.True(EnterprisePolicyProfiles.TryCreate("airgapped", out var airgapped));
        Assert.Equal("airgapped", airgapped.Network.EgressMode);
        Assert.Equal("127.0.0.1", airgapped.Network.ForcedBindAddress);
        Assert.False(airgapped.Link.Enabled);
        Assert.Equal("disabled", airgapped.Updates.Mode);
    }

    [Fact]
    public void FailClosed_ThrowsOnMalformedJsonOrInvalidSchema()
    {
        Directory.CreateDirectory(_tempDir);

        var malformedPath = Path.Combine(_tempDir, "malformed.json");
        File.WriteAllText(malformedPath, "{ not valid json");
        Assert.Throws<EnterprisePolicyLoadException>(() =>
            EnterprisePolicyLoader.LoadFromJsonFile(malformedPath, "test", enforceUnixPermissions: false));

        var badSchemaPath = Path.Combine(_tempDir, "bad-schema.json");
        File.WriteAllText(badSchemaPath, """{"schemaVersion": 99, "enforced": true}""");
        Assert.Throws<EnterprisePolicyLoadException>(() =>
            EnterprisePolicyLoader.LoadFromJsonFile(badSchemaPath, "test", enforceUnixPermissions: false));

        var badEgressPath = Path.Combine(_tempDir, "bad-egress.json");
        File.WriteAllText(badEgressPath, """{"schemaVersion": 1, "network": {"egressMode": "magic"}}""");
        Assert.Throws<EnterprisePolicyLoadException>(() =>
            EnterprisePolicyLoader.LoadFromJsonFile(badEgressPath, "test", enforceUnixPermissions: false));

        var badOidcPath = Path.Combine(_tempDir, "bad-oidc.json");
        File.WriteAllText(badOidcPath, """{"schemaVersion": 1, "auth": {"mode": "oidc", "oidc": {"issuerUrl": "http://insecure.example"}}}""");
        Assert.Throws<EnterprisePolicyLoadException>(() =>
            EnterprisePolicyLoader.LoadFromJsonFile(badOidcPath, "test", enforceUnixPermissions: false));
    }

    [Fact]
    public void SignedPolicyFile_VerifiesValidSignatureAndRejectsTampering()
    {
        Directory.CreateDirectory(_tempDir);
        var policy = EnterprisePolicyProfiles.CreateAirGapped("Signed Corp");
        var json = JsonSerializer.Serialize(policy, EnterprisePolicyJsonContext.Default.EnterprisePolicy);

        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var pubPem = ecdsa.ExportSubjectPublicKeyInfoPem();
        var sigBytes = ecdsa.SignData(Encoding.UTF8.GetBytes(json), HashAlgorithmName.SHA256);

        var policyPath = Path.Combine(_tempDir, "policy.json");
        File.WriteAllText(policyPath, json, Encoding.UTF8);
        File.WriteAllText(policyPath + ".pub", pubPem, Encoding.UTF8);
        File.WriteAllText(policyPath + ".sig", Convert.ToBase64String(sigBytes), Encoding.UTF8);

        var loaded = EnterprisePolicyLoader.LoadFromJsonFile(policyPath, "signed-test", enforceUnixPermissions: false);
        Assert.True(loaded.IsCorporateManaged);
        Assert.True(loaded.SignatureVerified);
        Assert.Equal("Signed Corp", loaded.Policy.OrganizationName);

        // Tamper with a single character -> must fail closed!
        File.WriteAllText(policyPath, json.Replace("Signed Corp", "Tamper Corp", StringComparison.Ordinal), Encoding.UTF8);
        Assert.Throws<EnterprisePolicyLoadException>(() =>
            EnterprisePolicyLoader.LoadFromJsonFile(policyPath, "signed-test", enforceUnixPermissions: false));
    }

    [Fact]
    public void MacOsPlistXmlParser_AndDictionaryOverrides_MergeDeterministically()
    {
        const string plistXml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
              <key>SchemaVersion</key><integer>1</integer>
              <key>Enforced</key><true/>
              <key>OrganizationName</key><string>MDM Org</string>
              <key>Network.EgressMode</key><string>airgapped</string>
              <key>Link.Enabled</key><false/>
              <key>PolicyJson</key>
              <string>{"schemaVersion":1,"enforced":true,"organizationName":"Base Org","link":{"enabled":true}}</string>
            </dict>
            </plist>
            """;

        var parsed = EnterprisePolicyLoader.ParseMacOsPlistXml(plistXml);
        Assert.True(parsed.Enforced);
        Assert.Equal("MDM Org", parsed.OrganizationName);
        Assert.Equal("airgapped", parsed.Network.EgressMode);
        Assert.False(parsed.Link.Enabled);

        var overrides = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["Network.ForcedBindAddress"] = "127.0.0.1",
            ["Link.AllowedServerUrls"] = "https://lnk.corp.internal;https://lnk2.corp.internal",
            ["Desktop.RdpEnabled"] = 0
        };
        var merged = EnterprisePolicyLoader.ApplyDictionaryOverrides(parsed, overrides, "gpo-test");
        Assert.Equal("127.0.0.1", merged.Network.ForcedBindAddress);
        Assert.Equal(2, merged.Link.AllowedServerUrls.Count);
        Assert.False(merged.Desktop.RdpEnabled);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try { Directory.Delete(_tempDir, recursive: true); } catch { }
        }
    }
}
