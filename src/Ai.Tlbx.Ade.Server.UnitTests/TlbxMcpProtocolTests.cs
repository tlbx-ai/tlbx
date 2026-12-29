using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Protocol;
using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Mcp;
using Ai.Tlbx.Ade.Server.Services.Connect;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
using Ai.Tlbx.Ade.Server.Startup;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Ai.Tlbx.Ade.Server.UnitTests;

public sealed class TlbxMcpProtocolTests
{
    private static readonly HttpClient Http = new();

    [Fact]
    public async Task SharedDiscoveryCanHandshakeWithRealSdkButCannotExecuteToolsOrEnumerateArtifacts()
    {
        var started = new DateTime(2026, 10, 30);
        var runtime = new TlbxMcpClientContextService(() => [],
            pid => pid switch { 100 => (200, started.AddMinutes(1)), 200 => (1, started), _ => null },
            () => System.Text.Encoding.UTF8.GetBytes("discovery-fixture-key-with-32bytes"), TimeProvider.System,
            pid => pid == 200);
        var credential = runtime.Bind(100);
        Assert.Equal("discovery", credential.Mode);
        Assert.Null(credential.SessionId);
        using var leases = CreateLeases();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        TlbxMcpEndpoints.AddServices(builder.Services);
        builder.Services.AddSingleton(runtime);
        builder.Services.AddSingleton(leases);
        await using var app = builder.Build();
        app.Use(async (context, next) => { Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, true); await next(context); });
        TlbxMcpEndpoints.Map(app);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            await using var transport = new HttpClientTransport(new()
            {
                Endpoint = new Uri(address + TlbxMcpEndpoints.Path),
                AdditionalHeaders = new Dictionary<string, string>(StringComparer.Ordinal) { [TlbxMcpClientContextService.RuntimeHeader] = credential.ContextToken }
            });
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            Assert.Contains(await client.ListToolsAsync(cancellationToken: ct), tool => tool.Name == "terminal_prompt");
            foreach (var method in new[] { "tools/call", "resources/list", "resources/read" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, address + TlbxMcpEndpoints.Path);
                request.Headers.Add(TlbxMcpClientContextService.RuntimeHeader, credential.ContextToken);
                request.Content = new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"" + method + "\",\"params\":{}}", System.Text.Encoding.UTF8, "application/json");
                using var response = await Http.SendAsync(request, ct);
                Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
                Assert.Contains("TLBX_MCP_THREAD_PROOF_REQUIRED", await response.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            }
        }
        finally { await app.StopAsync(ct); }
    }

    [Theory]
    [InlineData("initialize", true)]
    [InlineData("server/discover", true)]
    [InlineData("tools/list", true)]
    [InlineData("resources/templates/list", true)]
    [InlineData("tools/call", false)]
    [InlineData("resources/list", false)]
    [InlineData("resources/read", false)]
    [InlineData("prompts/get", false)]
    [InlineData("subscriptions/listen", false)]
    public async Task DiscoveryOnlyAllowsDescriptorMethodsAndRestoresTheRequestBody(string method, bool allowed)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"method\":\"" + method + "\",\"id\":1}");
        await using var body = new MemoryStream(bytes);
        context.Request.Body = body;
        var error = await TlbxMcpEndpoints.ValidateDiscoveryRequestAsync(context);
        Assert.Equal(allowed, error is null);
        Assert.Equal(0, body.Position);
    }

    [Fact]
    public async Task DiscoveryRejectsBatchesAndOversizedBodiesWithoutTrustingContentLength()
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.ContentType = "application/json";
        await using var large = new MemoryStream(new byte[65537]);
        context.Request.Body = large;
        Assert.Equal(413, (await TlbxMcpEndpoints.ValidateDiscoveryRequestAsync(context))!.Value.Status);
        await using var batch = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("[{\"jsonrpc\":\"2.0\",\"method\":\"tools/list\",\"id\":1}]"));
        context.Request.Body = batch;
        Assert.Equal(409, (await TlbxMcpEndpoints.ValidateDiscoveryRequestAsync(context))!.Value.Status);
    }

    [Fact]
    public async Task RealHttpClientDiscoversToolsAndKeepsTwoCallingSessionsSeparate()
    {
        using var leases = CreateLeases();
        var first = leases.CreateHostLease("first001", 100).Split(':')[1];
        var second = leases.CreateHostLease("second02", 101).Split(':')[1];
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        TlbxMcpEndpoints.AddServices(builder.Services);
        builder.Services.AddSingleton(leases);
        await using var app = builder.Build();
        app.Use(async (context, next) =>
        {
            Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, true);
            await next(context);
        });
        TlbxMcpEndpoints.Map(app);
        var ct = TestContext.Current.CancellationToken;
        await app.StartAsync(ct);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features
                .Get<IServerAddressesFeature>()!.Addresses.Single();
            async Task Check(string token, string expected)
            {
                await using var transport = new HttpClientTransport(new()
                {
                    Endpoint = new Uri(address + TlbxMcpEndpoints.Path),
                    AdditionalHeaders = new Dictionary<string, string>(StringComparer.Ordinal) { [SessionCliContextService.LeaseHeader] = token }
                });
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                Assert.Contains(tools, t => t.Name == TlbxMcpDiscoverTool.ToolName);
                Assert.Contains(tools, t => t.Name == TlbxMcpCallTool.ToolName);
                Assert.Contains("browser_screenshot", tools.Single(t => t.Name == TlbxMcpDiscoverTool.ToolName).Description, StringComparison.Ordinal);
                var result = await client.CallToolAsync("context_get", cancellationToken: ct);
                Assert.Equal(expected, result.StructuredContent!.Value.GetProperty("sessionId").GetString());
                var repaired = await client.CallToolAsync("context_repair", cancellationToken: ct);
                Assert.Equal("verified", repaired.StructuredContent!.Value.GetProperty("repair").GetString());
                Assert.Equal(expected, repaired.StructuredContent.Value.GetProperty("sessionId").GetString());
                var exported = await client.CallToolAsync("context_export", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["format"] = "pwsh", ["previewName"] = "a'b ü"
                }, cancellationToken: ct);
                Assert.Equal("a'b ü", exported.StructuredContent!.Value.GetProperty("previewName").GetString());
                Assert.Contains("$env:MT_PREVIEW_NAME='a''b ü'", exported.StructuredContent.Value.GetProperty("export").GetString(), StringComparison.Ordinal);
                Assert.DoesNotContain(token, exported.StructuredContent.Value.GetRawText(), StringComparison.Ordinal);
                var spoof = await client.CallToolAsync("context_get", new Dictionary<string, object?>(StringComparer.Ordinal) { ["sessionId"] = "sibling" }, cancellationToken: ct);
                Assert.True(spoof.IsError);
            }
            await Task.WhenAll(Check(first, "first001"), Check(second, "second02"));
            using var body = new StringContent("{}");
            using var missing = await Http.PostAsync(address + TlbxMcpEndpoints.Path, body, ct);
            Assert.Equal(HttpStatusCode.Conflict, missing.StatusCode);
            Assert.Equal("text/plain", missing.Content.Headers.ContentType?.MediaType);
            Assert.Contains("TLBX_MCP_CONTEXT_REQUIRED", await missing.Content.ReadAsStringAsync(ct), StringComparison.Ordinal);
            Assert.False(AuthMiddleware.IsPublicPath(TlbxMcpEndpoints.Path));
        }
        finally { await app.StopAsync(ct); }
    }

    [Fact]
    public void OperatorSelectionCannotGrantAuthenticationOrInventSelf()
    {
        using var leases = CreateLeases();
        foreach (var (fullUser, credential, expected) in new (bool FullUser, string? Credential, int? Expected)[]
        {
            (false, null, 401), (false, "untrusted-key", 401),
            (true, null, 401), (true, "authenticated-fixture-key", null)
        })
        {
            var context = new DefaultHttpContext();
            Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, fullUser);
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
            context.Request.Headers[TlbxMcpEndpoints.OperatorHeader] = "explicit";
            if (credential is not null) context.Request.Headers["X-API-Key"] = credential;
            Assert.Equal(expected, TlbxMcpEndpoints.Authorize(context, leases)?.Status);
            Assert.False(context.Items.ContainsKey(TlbxMcpEndpoints.SessionItem));
            Assert.False(context.Items.ContainsKey(TlbxMcpEndpoints.RuntimeItem));
            if (expected is null)
            {
                Assert.Equal("operator", context.Items[TlbxMcpEndpoints.CallerModeItem]);
                Assert.StartsWith("operator:key:", Assert.IsType<string>(context.Items[TlbxMcpEndpoints.CallerIdentityItem]), StringComparison.Ordinal);
                foreach (var conflicting in new[] { TlbxMcpClientContextService.RuntimeHeader, SessionCliContextService.LeaseHeader })
                {
                    context.Request.Headers[conflicting] = "cannot-be-combined";
                    Assert.Equal(409, TlbxMcpEndpoints.Authorize(context, leases)?.Status);
                    context.Request.Headers.Remove(conflicting);
                }
                context.Request.Headers[TlbxMcpEndpoints.OperatorHeader] = new[] { "explicit", "explicit" };
                Assert.Equal(409, TlbxMcpEndpoints.Authorize(context, leases)?.Status);
            }
        }
    }

    [Fact]
    public void BindingRequiresOneLiveLeaseAndLoopbackAndCannotChooseSelf()
    {
        var live = true;
        using var leases = CreateLeases(() => live);
        var token = leases.CreateHostLease("first001", 100).Split(':')[1];
        var context = new DefaultHttpContext();
        Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, true);
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        Assert.NotNull(TlbxMcpEndpoints.Authorize(context, leases));
        context.Request.Headers[SessionCliContextService.LeaseHeader] = token;
        Assert.Null(TlbxMcpEndpoints.Authorize(context, leases));
        Assert.Equal("first001", context.Items[TlbxMcpEndpoints.SessionItem]);
        context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
        Assert.Equal(403, TlbxMcpEndpoints.Authorize(context, leases)!.Value.Status);
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers[SessionCliContextService.LeaseHeader] = new[] { token, token };
        Assert.NotNull(TlbxMcpEndpoints.Authorize(context, leases));
        context.Request.Headers[SessionCliContextService.LeaseHeader] = token;
        live = false;
        Assert.NotNull(TlbxMcpEndpoints.Authorize(context, leases));
        using var restarted = CreateLeases();
        Assert.NotNull(TlbxMcpEndpoints.Authorize(context, restarted));
    }

    [Fact]
    public void ConnectCannotTurnRemoteMcpRequestsIntoLoopbackRequests()
    {
        foreach (var path in new[] { "/api/mcp", "/API/MCP/", "/api/%6dcp", "/api/%256dcp", "/api/mcp?x=1" })
            Assert.Throws<InvalidDataException>(() => ConnectRequestPolicy.ResolvePath(new Uri("https://localhost:2000"), path));
    }

    [Theory]
    [InlineData("Forwarded")]
    [InlineData("X-Forwarded-For")]
    [InlineData("X-MidTerm-Internal-Proxy")]
    public void ProxyHeadersCannotEstablishLocalIdentity(string header)
    {
        using var leases = CreateLeases();
        var context = new DefaultHttpContext();
        Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, true);
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers[SessionCliContextService.LeaseHeader] = leases.CreateHostLease("first001", 100).Split(':')[1];
        context.Request.Headers[header] = "untrusted";
        Assert.Equal(403, TlbxMcpEndpoints.Authorize(context, leases)!.Value.Status);
    }

    [Fact]
    public void ExpiredLeaseCannotBeReusedForMcp()
    {
        var clock = new FakeTimeProvider();
        using var leases = new SessionCliContextService(() => [],
            _ => (1, new DateTime(2026, 10, 30)), clock);
        var token = leases.CreateHostLease("first001", 100).Split(':')[1];
        var context = new DefaultHttpContext();
        Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, true);
        context.Connection.RemoteIpAddress = IPAddress.Loopback;
        context.Request.Headers[SessionCliContextService.LeaseHeader] = token;
        Assert.Null(TlbxMcpEndpoints.Authorize(context, leases));
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.NotNull(TlbxMcpEndpoints.Authorize(context, leases));
    }

    [Fact]
    public void ScreenshotsAreInlineImagesAndRejectInvalidOrUnboundedPayloads()
    {
        const string png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l9sAAAAASUVORK5CYII=";
        var result = TlbxMcpTool.Screenshot("data:image/png;base64," + png);
        var image = Assert.IsType<ImageContentBlock>(Assert.Single(result.Content));
        Assert.Equal("image/png", image.MimeType);
        Assert.Equal(Convert.FromBase64String(png), image.DecodedData.ToArray());
        Assert.True(TlbxMcpTool.Screenshot("data:image/png;base64,invalid").IsError);
        Assert.True(TlbxMcpTool.Screenshot("data:image/png;base64,aGVsbG8=").IsError);
        Assert.True(TlbxMcpTool.Screenshot("Q:\\untrusted.png").IsError);
        Assert.True(TlbxMcpTool.Screenshot("data:image/png;base64," + new string('A', 16_000_000)).IsError);
    }

    [Fact]
    public async Task SessionsListIncludeReposExposesSharedTargetBindingsAcrossLiveSessions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "tlbx-mcp-repos-" + Guid.NewGuid().ToString("N"));
        var commonRepo = Path.Combine(tempRoot, "common-cwd");
        var sharedTarget = Path.Combine(tempRoot, "shared-target");
        var settingsDir = Path.Combine(tempRoot, "settings");
        Directory.CreateDirectory(commonRepo);
        Directory.CreateDirectory(sharedTarget);
        Directory.CreateDirectory(settingsDir);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            await InitGitRepoAsync(commonRepo, ct);
            await InitGitRepoAsync(sharedTarget, ct);
            var expectedCommonRoot = Path.GetFullPath(commonRepo).TrimEnd(Path.DirectorySeparatorChar);
            var expectedTargetRoot = Path.GetFullPath(sharedTarget).TrimEnd(Path.DirectorySeparatorChar);

            using var leases = CreateLeases();
            var token = leases.CreateHostLease("sess0001", 501).Split(':')[1];
            await using var sessionManager = new TtyHostSessionManager(isServiceMode: false);
            var settingsService = new SettingsService(settingsDir);
            var profileService = new AiCliProfileService();
            var heatService = new SessionHeatService(new SessionTelemetryService(), new EmptyHeatSource());
            await using var hostRuntime = new SessionAppServerControlHostRuntimeService(settingsService);
            await using var appControlRuntime = new SessionAppServerControlRuntimeService(sessionManager, profileService, hostRuntime, settingsService);
            var supervisor = new SessionSupervisorService(heatService, profileService, hostRuntime);
            using var gitWatcher = new GitWatcherService();

            AddLiveSession(sessionManager, "sess0001", expectedCommonRoot);
            AddLiveSession(sessionManager, "sess0002", expectedCommonRoot);
            await gitWatcher.RegisterSessionAsync("sess0001", expectedCommonRoot);
            await gitWatcher.RegisterSessionAsync("sess0002", expectedCommonRoot);
            Assert.NotNull(await gitWatcher.AddSessionRepoAsync("sess0001", expectedTargetRoot, label: "shared-target", role: "target", source: "manual"));
            Assert.NotNull(await gitWatcher.AddSessionRepoAsync("sess0002", expectedTargetRoot, label: "shared-target", role: "target", source: "manual"));

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            TlbxMcpEndpoints.AddServices(builder.Services);
            builder.Services.AddSingleton(leases);
            builder.Services.AddSingleton(sessionManager);
            builder.Services.AddSingleton(supervisor);
            builder.Services.AddSingleton(appControlRuntime);
            builder.Services.AddSingleton(gitWatcher);
            await using var app = builder.Build();
            app.Use(async (context, next) =>
            {
                Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, true);
                await next(context);
            });
            TlbxMcpEndpoints.Map(app);
            await app.StartAsync(ct);
            try
            {
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                await using var transport = new HttpClientTransport(new()
                {
                    Endpoint = new Uri(address + TlbxMcpEndpoints.Path),
                    AdditionalHeaders = new Dictionary<string, string>(StringComparer.Ordinal) { [SessionCliContextService.LeaseHeader] = token }
                });
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);

                // Default sessions_list remains compact and omits repos.
                var defaultResult = await client.CallToolAsync("sessions_list", cancellationToken: ct);
                Assert.NotEqual(true, defaultResult.IsError);
                var defaultSessions = defaultResult.StructuredContent!.Value.GetProperty("sessions");
                for (var i = 0; i < defaultSessions.GetArrayLength(); i++)
                {
                    Assert.False(defaultSessions[i].TryGetProperty("repos", out _));
                }

                // includeRepos:true exposes both sessions' cwd and shared target bindings in one call.
                var withRepos = await client.CallToolAsync("sessions_list", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["includeRepos"] = true
                }, cancellationToken: ct);
                Assert.NotEqual(true, withRepos.IsError);
                var sessionsWithRepos = withRepos.StructuredContent!.Value.GetProperty("sessions");
                Assert.Equal(2, sessionsWithRepos.GetArrayLength());
                for (var i = 0; i < sessionsWithRepos.GetArrayLength(); i++)
                {
                    var reposEl = sessionsWithRepos[i].GetProperty("repos");
                    Assert.Equal(2, reposEl.GetArrayLength());
                    var repos = new[] { reposEl[0], reposEl[1] };
                    var primary = repos.Single(r => r.GetProperty("isPrimary").GetBoolean());
                    Assert.Equal(expectedCommonRoot, primary.GetProperty("repoRoot").GetString(), ignoreCase: true);
                    Assert.Equal("cwd", primary.GetProperty("role").GetString());
                    Assert.False(primary.TryGetProperty("label", out _));

                    var target = repos.Single(r => !r.GetProperty("isPrimary").GetBoolean());
                    Assert.Equal(expectedTargetRoot, target.GetProperty("repoRoot").GetString(), ignoreCase: true);
                    Assert.Equal("target", target.GetProperty("role").GetString());
                    Assert.False(target.TryGetProperty("source", out _));
                }

                // details:true + includeRepos:true retains full session fields and adds label/source metadata.
                var detailedWithRepos = await client.CallToolAsync("sessions_list", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["details"] = true,
                    ["includeRepos"] = true
                }, cancellationToken: ct);
                Assert.NotEqual(true, detailedWithRepos.IsError);
                var detailedFirst = detailedWithRepos.StructuredContent!.Value.GetProperty("sessions")[0];
                Assert.True(detailedFirst.TryGetProperty("pid", out _));
                var detailedReposEl = detailedFirst.GetProperty("repos");
                var detailedTarget = new[] { detailedReposEl[0], detailedReposEl[1] }.Single(r => !r.GetProperty("isPrimary").GetBoolean());
                Assert.Equal("shared-target", detailedTarget.GetProperty("label").GetString());
                Assert.Equal("manual", detailedTarget.GetProperty("source").GetString());

                // Non-boolean includeRepos is rejected.
                var invalidArg = await client.CallToolAsync("sessions_list", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["includeRepos"] = "yes"
                }, cancellationToken: ct);
                Assert.True(invalidArg.IsError);
                Assert.Contains("TLBX_MCP_INVALID_ARGUMENT", ((TextContentBlock)Assert.Single(invalidArg.Content)).Text, StringComparison.Ordinal);
            }
            finally { await app.StopAsync(ct); }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { /* Windows git file locks */ }
            }
        }
    }

    [Fact]
    public async Task SessionsListIncludeReposRespectsPolicyBlockingReposList()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "tlbx-mcp-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        var ct = TestContext.Current.CancellationToken;
        try
        {
            using var leases = CreateLeases();
            var token = leases.CreateHostLease("sess0001", 502).Split(':')[1];
            await using var sessionManager = new TtyHostSessionManager(isServiceMode: false);
            var settingsService = new SettingsService(tempRoot);
            var profileService = new AiCliProfileService();
            var heatService = new SessionHeatService(new SessionTelemetryService(), new EmptyHeatSource());
            await using var hostRuntime = new SessionAppServerControlHostRuntimeService(settingsService);
            await using var appControlRuntime = new SessionAppServerControlRuntimeService(sessionManager, profileService, hostRuntime, settingsService);
            var supervisor = new SessionSupervisorService(heatService, profileService, hostRuntime);
            using var gitWatcher = new GitWatcherService();
            var policy = EffectivePolicyService.CreateFromPolicy(new EnterprisePolicy
            {
                Enforced = true,
                Mcp = new McpPolicy { Enabled = true, DisabledTools = ["repos_list"] }
            });

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            TlbxMcpEndpoints.AddServices(builder.Services);
            builder.Services.AddSingleton(leases);
            builder.Services.AddSingleton(sessionManager);
            builder.Services.AddSingleton(supervisor);
            builder.Services.AddSingleton(appControlRuntime);
            builder.Services.AddSingleton(gitWatcher);
            builder.Services.AddSingleton(policy);
            await using var app = builder.Build();
            app.Use(async (context, next) =>
            {
                Ai.Tlbx.Ade.Server.Services.RequestAccessContext.SetFullUser(context, true);
                await next(context);
            });
            TlbxMcpEndpoints.Map(app);
            await app.StartAsync(ct);
            try
            {
                var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                await using var transport = new HttpClientTransport(new()
                {
                    Endpoint = new Uri(address + TlbxMcpEndpoints.Path),
                    AdditionalHeaders = new Dictionary<string, string>(StringComparer.Ordinal) { [SessionCliContextService.LeaseHeader] = token }
                });
                await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);

                // Plain sessions_list remains allowed.
                var allowed = await client.CallToolAsync("sessions_list", cancellationToken: ct);
                Assert.NotEqual(true, allowed.IsError);

                // includeRepos:true is denied because repos_list is blocked by enterprise policy.
                var denied = await client.CallToolAsync("sessions_list", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["includeRepos"] = true
                }, cancellationToken: ct);
                Assert.True(denied.IsError);
                Assert.Contains("TLBX_POLICY_DENIED", ((TextContentBlock)Assert.Single(denied.Content)).Text, StringComparison.Ordinal);
            }
            finally { await app.StopAsync(ct); }
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                try { Directory.Delete(tempRoot, recursive: true); } catch { /* ignore cleanup races */ }
            }
        }
    }

    private static void AddLiveSession(TtyHostSessionManager manager, string sessionId, string cwd)
    {
        var cacheField = typeof(TtyHostSessionManager).GetField("_sessionCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var cache = (ConcurrentDictionary<string, SessionInfo>)cacheField.GetValue(manager)!;
        cache[sessionId] = new SessionInfo
        {
            Id = sessionId,
            Pid = 100,
            HostPid = 101,
            ShellType = "Pwsh",
            CurrentDirectory = cwd,
            CreatedAt = DateTime.UtcNow,
            IsRunning = true
        };
    }

    private static async Task InitGitRepoAsync(string directory, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("git", "init --quiet")
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start git init.");
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"git init failed with exit code {process.ExitCode}."));
        }
    }

    private sealed class EmptyHeatSource : ISessionAppServerControlHeatSource
    {
        public event Action<string>? TextActivity { add { } remove { } }
        public SessionAppServerControlHeatSnapshot GetHeatSnapshot(string sessionId) => new();
    }

    private static SessionCliContextService CreateLeases(Func<bool>? live = null) => new(
        () => [], _ => live?.Invoke() == false ? null : (1, new DateTime(2026, 10, 30)), TimeProvider.System);
}
