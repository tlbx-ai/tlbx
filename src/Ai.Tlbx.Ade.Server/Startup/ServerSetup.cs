using System.IO.Compression;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Ai.Tlbx.Ade.Common.Identity;
using Ai.Tlbx.Ade.Common.Shells;
using Ai.Tlbx.Ade.Server.Services;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;

using Ai.Tlbx.Ade.Server.Services.Updates;
using Ai.Tlbx.Ade.Server.Services.StaticFiles;
using Ai.Tlbx.Ade.Server.Services.Certificates;
using Ai.Tlbx.Ade.Server.Services.WebPreview;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Browser;
using Ai.Tlbx.Ade.Server.Services.Hosting;
using Ai.Tlbx.Ade.Server.Services.Share;
using Ai.Tlbx.Ade.Server.Services.Security;
using Ai.Tlbx.Ade.Server.Services.Power;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Services.Audit;
using Microsoft.AspNetCore.ResponseCompression;

namespace Ai.Tlbx.Ade.Server.Startup;

public static class ServerSetup
{
    public static X509Certificate2? LoadedCertificate { get; private set; }
    public static bool IsFallbackCertificate { get; private set; }

    public static WebApplicationBuilder CreateBuilder(
        string[] args,
        Action<string, bool>? writeEventLog = null,
        EffectivePolicyService? policyService = null)
    {
        writeEventLog?.Invoke("CreateBuilder: Starting", false);

        policyService ??= new EffectivePolicyService(EnterprisePolicyLoader.LoadFromOs());

        var runtimeOptions = ArgumentParser.ParseOptions(args);
        if (policyService.IsCorporateManaged)
        {
            var enforcedBind = !string.IsNullOrWhiteSpace(policyService.Policy.Network.ForcedBindAddress)
                ? policyService.Policy.Network.ForcedBindAddress.Trim()
                : runtimeOptions.BindAddress;
            var enforcedPort = policyService.Policy.Network.ForcedPort ?? runtimeOptions.Port;
            runtimeOptions = runtimeOptions with { BindAddress = enforcedBind, Port = enforcedPort };
        }
        runtimeOptions.ApplyProcessEnvironment();

        var builder = WebApplication.CreateSlimBuilder(args);

#if WINDOWS
        writeEventLog?.Invoke("CreateBuilder: Configuring Windows service", false);
        builder.Host.UseWindowsService();
#endif

        writeEventLog?.Invoke("CreateBuilder: Loading settings", false);

        var settingsService = new SettingsService();
        var settings = settingsService.Load();

        writeEventLog?.Invoke($"CreateBuilder: Settings loaded - CertPath={settings.CertificatePath}, KeyProtection={settings.KeyProtection}, IsService={settingsService.IsRunningAsService}", false);

        builder.WebHost.UseKestrelHttpsConfiguration();

        writeEventLog?.Invoke("CreateBuilder: Configuring Kestrel", false);

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.AddServerHeader = false;

            writeEventLog?.Invoke("ConfigureKestrel: Loading certificate", false);

            var cert = CertificateSetup.LoadOrGenerateCertificate(settings, settingsService, writeEventLog, policyService);
            if (cert is null)
            {
                if (policyService.IsCorporateManaged && !policyService.Policy.Tls.AllowSelfSignedGeneration)
                {
                    var tlsErr = $"FATAL: TLS certificate load failed and tls.allowSelfSignedGeneration is false by organization policy. {CertificateSetup.LastCertificateError}";
                    writeEventLog?.Invoke(tlsErr, true);
                    throw new InvalidOperationException(tlsErr);
                }

                writeEventLog?.Invoke("ConfigureKestrel: Certificate load failed, using fallback", true);
                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine("Warning: Using emergency fallback certificate.");
                Console.WriteLine("         Run 'mt --generate-cert' to create a proper certificate.");
                Console.ResetColor();
                cert = CertificateGenerator.GenerateSelfSigned(["localhost"], ["127.0.0.1"], useEcdsa: true);
                IsFallbackCertificate = true;
            }

            writeEventLog?.Invoke($"ConfigureKestrel: Certificate loaded - Subject={cert.Subject}, HasPrivateKey={cert.HasPrivateKey}", false);

            LoadedCertificate?.Dispose();
            LoadedCertificate = cert;

            options.ConfigureHttpsDefaults(httpsOptions =>
            {
                httpsOptions.ServerCertificate = cert;

                var requireTls13 = policyService.IsCorporateManaged &&
                    string.Equals(policyService.Policy.Tls.MinTlsVersion, "1.3", StringComparison.Ordinal);
                httpsOptions.SslProtocols = requireTls13
                    ? System.Security.Authentication.SslProtocols.Tls13
                    : System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;

                if (!OperatingSystem.IsWindows())
                {
                    httpsOptions.OnAuthenticate = (context, sslOptions) =>
                    {
#pragma warning disable CA1416
                        sslOptions.CipherSuitesPolicy = new System.Net.Security.CipherSuitesPolicy(
                        [
                            System.Net.Security.TlsCipherSuite.TLS_AES_256_GCM_SHA384,
                            System.Net.Security.TlsCipherSuite.TLS_AES_128_GCM_SHA256,
                            System.Net.Security.TlsCipherSuite.TLS_CHACHA20_POLY1305_SHA256,
                            System.Net.Security.TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
                            System.Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384,
                            System.Net.Security.TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
                            System.Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
                            System.Net.Security.TlsCipherSuite.TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256,
                            System.Net.Security.TlsCipherSuite.TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
                        ]);
#pragma warning restore CA1416
                    };
                }
            });
        });
        builder.Logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.Extensions.Hosting.Internal.Host", Microsoft.Extensions.Logging.LogLevel.Critical);

        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(1, EnterprisePolicyJsonContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(2, AuditJsonContext.Default);
            options.SerializerOptions.TypeInfoResolverChain.Insert(3, Services.Cloud.CloudJsonContext.Default);
        });

        builder.Services.AddSingleton(policyService);
        builder.Services.AddSingleton<AuditLogService>();
        builder.Services.AddSingleton(settingsService);
        builder.Services.AddSingleton(_ => new Services.Secrets.SecretVault(
            settingsService.SettingsDirectory, settingsService.SecretStorage));
        builder.Services.AddSingleton(_ => new Services.Secrets.VaultPasskeyService(
            settingsService.SettingsDirectory));
        builder.Services.AddSingleton<Services.Secrets.SecretPromptService>();
        Services.Mcp.TlbxMcpEndpoints.AddServices(builder.Services);
        builder.Services.AddSingleton(runtimeOptions);
        builder.Services.AddSingleton(runtimeOptions.ServiceIdentity);
        builder.Services.AddSingleton(sp =>
        {
            return new ServerBindingInfo(runtimeOptions.Port, runtimeOptions.BindAddress);
        });
        builder.Services.AddSingleton(sp =>
        {
            var binding = sp.GetRequiredService<ServerBindingInfo>();
            return MidTermInstanceIdentity.Load(settingsService.SettingsDirectory, binding.Port);
        });
        builder.Services.AddSingleton<ShellRegistry>();
        builder.Services.AddSingleton<UpdateService>();
        builder.Services.AddSingleton<AuthService>();
        builder.Services.AddSingleton<ShareGrantService>();
        builder.Services.AddSingleton<TempCleanupService>();
        builder.Services.AddSingleton<CertificateInfoService>();
        builder.Services.AddSingleton<SecurityStatusService>();
        builder.Services.AddSingleton<OidcAuthService>();
        builder.Services.AddSingleton(sp => new ApiKeyService(
            sp.GetRequiredService<SettingsService>(),
            timeProvider: null,
            policy: sp.GetRequiredService<EffectivePolicyService>()));
        builder.Services.AddSingleton<IPowerShellCommandRunner, WindowsPowerShellCommandRunner>();
        builder.Services.AddSingleton(sp => new WindowsFirewallService(
            sp.GetRequiredService<ServerBindingInfo>(),
            sp.GetRequiredService<IPowerShellCommandRunner>(),
            TlbxProductIdentity.IsLegacySettingsDirectory(settingsService.SettingsDirectory)
                ? WindowsFirewallService.LegacyManagedRuleName
                : WindowsFirewallService.ManagedRuleName));
        builder.Services.AddSingleton<MainBrowserService>();
        builder.Services.AddSingleton<BackgroundImageService>();
        builder.Services.AddSingleton<Services.Mods.ModStorageService>();
        builder.Services.AddSingleton<ClipboardService>();
        builder.Services.AddSingleton<SystemSleepInhibitorService>();
        builder.Services.AddSingleton<SessionControlStateService>();
        builder.Services.AddSingleton<SessionLaunchCoordinator>();
        builder.Services.AddSingleton<TerminalSizeControlService>();
        builder.Services.AddSingleton<SessionUpdateStateService>();
        builder.Services.AddSingleton<SessionContextSnapshotService>();
        builder.Services.AddSingleton<Services.Android.IosMacDeviceService>();
        builder.Services.AddSingleton<Services.Android.AndroidDeviceService>();
        builder.Services.AddSingleton<Services.Cloud.CloudDevicesService>();
        builder.Services.AddSingleton<Services.ComputerUse.ComputerUseService>();
        builder.Services.AddSingleton<Services.Elevated.ElevatedExecutionService>();
        builder.Services.AddSingleton<Services.Android.DeviceStreamWebSocketHandler>();
        builder.Services.AddSingleton<Ai.Tlbx.Ade.Server.Services.Mcp.McpSessionEnvironmentTracker>();
        builder.Services.AddSingleton<SessionLayoutStateService>();
        builder.Services.AddSingleton<SessionTelemetryService>();
        builder.Services.AddSingleton<SessionHeatService>();
        builder.Services.AddSingleton<IManagerBarQueueRuntime, ManagerBarQueueRuntime>();
        builder.Services.AddSingleton<ManagerBarQueueService>();
        builder.Services.AddSingleton<SessionDraftSyncService>();
        builder.Services.AddSingleton<AiCliProfileService>();
        builder.Services.AddSingleton<AiCliCapabilityService>();
        builder.Services.AddSingleton<AcpAgentCatalogService>();
        builder.Services.AddSingleton<AgentControllerInstallationService>();
        builder.Services.AddSingleton<SystemHealthService>();
        builder.Services.AddSingleton<UsageHistoryService>();
        builder.Services.AddSingleton<Services.Voice.AiProviderSettings>();
        builder.Services.AddSingleton<Services.Voice.VoiceHistoryStore>();
        builder.Services.AddSingleton<AgentSideQuestionService>();
        builder.Services.AddSingleton<ConversationIndexService>();
        builder.Services.AddSingleton<SessionForegroundProcessService>();
        builder.Services.AddSingleton<SessionAgentFeedService>();
        builder.Services.AddSingleton<SessionAppServerControlHostRuntimeService>();
        builder.Services.AddSingleton<SessionSupervisorService>();
        builder.Services.AddSingleton<SessionAppServerControlRuntimeService>();
        builder.Services.AddSingleton<ISessionAppServerControlHeatSource>(static services =>
            services.GetRequiredService<SessionAppServerControlRuntimeService>());
        builder.Services.AddSingleton<SessionCodexHandoffService>();
        builder.Services.AddSingleton<SessionCliContextService>();
        builder.Services.AddSingleton<ProviderResumeCatalogService>();
        builder.Services.AddSingleton<SessionAgentVibeService>();
        builder.Services.AddSingleton<WorkerSessionRegistryService>();
        builder.Services.AddSingleton<TtyHostSessionManager>(_ =>
            new TtyHostSessionManager(
                runAsUser: settings.RunAsUser,
                runAsUserSid: settings.RunAsUserSid,
                isServiceMode: settingsService.IsRunningAsService,
                sessionControlStateService: _.GetRequiredService<SessionControlStateService>(),
                sessionLayoutStateService: _.GetRequiredService<SessionLayoutStateService>(),
                instanceIdentity: _.GetRequiredService<MidTermInstanceIdentity>(),
                foregroundProcessService: _.GetRequiredService<SessionForegroundProcessService>(),
                settingsService: _.GetRequiredService<SettingsService>()));
        builder.Services.AddSingleton<TerminalNotificationDeliveryService>();
        builder.Services.AddHostedService(static services =>
            services.GetRequiredService<TerminalNotificationDeliveryService>());
        builder.Services.AddSingleton<TtyHostMuxConnectionManager>();
        builder.Services.AddSingleton<HistoryService>();
        builder.Services.AddSingleton<InputHistoryService>();
        builder.Services.AddSingleton<ControlPlaneService>();
        builder.Services.AddSingleton<Ai.Tlbx.Ade.Server.Services.Bench.BenchStore>();
        builder.Services.AddSingleton<ActionGraphService>();
        builder.Services.AddSingleton<SessionPathAllowlistService>();
        builder.Services.AddSingleton<GitWatcherService>();
        builder.Services.AddSingleton<SessionGitMetadataService>();
        builder.Services.AddSingleton<SessionCloseCleanupService>();
        builder.Services.AddSingleton<CommandService>();
        builder.Services.AddSingleton<ShutdownService>();
        builder.Services.AddSingleton<Services.Connect.ConnectV3Service>();
        builder.Services.AddSingleton<Services.Connect.ConnectV3PeerSessionService>();
        builder.Services.AddSingleton<Services.Connect.ConnectProvisioningGate>();
        builder.Services.AddHostedService(static services => services.GetRequiredService<Services.Connect.ConnectV3Service>());
        builder.Services.AddHostedService(static services => services.GetRequiredService<Services.Connect.ConnectV3PeerSessionService>());
        builder.Services.AddSingleton(sp =>
        {
            return BrowserPreviewOriginService.Create(runtimeOptions.Port);
        });
        builder.Services.AddSingleton<BrowserPreviewRegistry>();
        builder.Services.AddSingleton<BrowserPreviewOwnerService>();
        builder.Services.AddSingleton<BrowserCommandService>();
        builder.Services.AddSingleton<BrowserUiBridge>();
        builder.Services.AddSingleton<WebPreviewStorageService>();
        builder.Services.AddSingleton<WebPreviewService>(sp =>
        {
            var cookiesDir = Path.Combine(settingsService.SettingsDirectory, "cookies");
            return new WebPreviewService(
                runtimeOptions.Port,
                sp.GetRequiredService<BrowserPreviewOriginService>(),
                cookiesDir,
                static () => LoadedCertificate,
                sp.GetRequiredService<SessionControlStateService>(),
                sp.GetRequiredService<BrowserPreviewOwnerService>());
        });

        builder.Services.AddResponseCompression(options =>
        {
            options.EnableForHttps = true;
            options.MimeTypes = ["application/json", "text/plain"];
        });

        return builder;
    }

    public static void ConfigureStaticFiles(WebApplication app)
    {
        var sourceDevMode = IsSourceDevLaunchMode();
        var sourceDevAssetVersion = sourceDevMode
            ? string.Create(CultureInfo.InvariantCulture, $"dev-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}")
            : null;
#if DEBUG
        var configuredSourceWebRoot = Environment.GetEnvironmentVariable("MIDTERM_SOURCE_WWWROOT");
        var wwwrootPath = !string.IsNullOrWhiteSpace(configuredSourceWebRoot)
            ? configuredSourceWebRoot
            : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "wwwroot");
        IFileProvider fileProvider = Directory.Exists(wwwrootPath)
            ? new PhysicalFileProvider(Path.GetFullPath(wwwrootPath))
            : new EmbeddedWebRootFileProvider(Assembly.GetExecutingAssembly(), "Ai.Tlbx.Ade.Server");
        var useCompressedFiles = false;
#else
        IFileProvider fileProvider = new EmbeddedWebRootFileProvider(
            Assembly.GetExecutingAssembly(),
            "Ai.Tlbx.Ade.Server");
        var useCompressedFiles = true;
#endif
        ConfigureStaticFiles(app, fileProvider, useCompressedFiles, sourceDevMode, sourceDevAssetVersion);
    }

    internal static void ConfigureStaticFiles(WebApplication app, IFileProvider fileProvider,
        bool useCompressedFiles, bool sourceDevMode, string? sourceDevAssetVersion)
    {

        var manifestFile = fileProvider.GetFileInfo("site.webmanifest");
        var compressedManifest = !manifestFile.Exists;
        if (compressedManifest) manifestFile = fileProvider.GetFileInfo("site.webmanifest.br");
        string? manifest = null;
        if (manifestFile.Exists)
        {
            using var manifestStream = manifestFile.CreateReadStream();
            using var manifestReader = new StreamReader(compressedManifest
                ? new BrotliStream(manifestStream, CompressionMode.Decompress) : manifestStream);
            manifest = PwaManifest.WithServerName(manifestReader.ReadToEnd(), Environment.MachineName);
        }

        // Rewrite clean URLs and consolidate icon requests
        app.Use(async (context, next) =>
        {
            var path = context.Request.Path.Value;
            if (path == "/trust" || path == "/login")
            {
                context.Request.Path = path + ".html";
            }
            else if (path == "/swagger")
            {
                context.Request.Path = "/swagger/index.html";
            }
            else if (path == "/shared" || (path?.StartsWith("/shared/", StringComparison.Ordinal) ?? false))
            {
                context.Request.Path = "/index.html";
            }
            else if (path == "/apple-touch-icon.png")
            {
                context.Request.Path = "/android-chrome-192x192.png";
            }
            await next();
        });

        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });

        app.Use(async (context, next) =>
        {
            if (manifest is null || context.Request.Path != "/site.webmanifest"
                || (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)))
            {
                await next();
                return;
            }

            context.Response.ContentType = "application/manifest+json; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache, must-revalidate";
            if (HttpMethods.IsGet(context.Request.Method))
            {
                await context.Response.WriteAsync(manifest, context.RequestAborted);
            }
        });

        app.Use(async (context, next) =>
        {
            if ((!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                || !IsLocalDevAssetRequest(context.Request)
                || !StaticAssetCacheHeaders.TryNormalizeLoopbackAssetOrigin(
                    context.Request.Query["devAssets"].ToString(),
                    out var devAssetOrigin))
            {
                await next();
                return;
            }

            var path = StaticAssetCacheHeaders.ResolveHtmlEntryPointPath(
                context.Request.Path.Value ?? string.Empty);
            if (!StaticAssetCacheHeaders.IsHtmlEntryPoint(path))
            {
                await next();
                return;
            }

            var html = await ReadHtmlEntryPointAsync(fileProvider, path, context.RequestAborted);
            if (html is null)
            {
                await next();
                return;
            }
            var version = string.Create(CultureInfo.InvariantCulture, $"dev-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");
            var rewrittenHtml = PwaManifest.WithServerNameHtml(StaticAssetCacheHeaders.RewriteDevAssetUrls(
                StaticAssetCacheHeaders.StampHtmlAssetUrls(html, version),
                devAssetOrigin), Environment.MachineName);

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
            context.Response.Headers.Pragma = "no-cache";
            if (!HttpMethods.IsHead(context.Request.Method))
            {
                await context.Response.WriteAsync(rewrittenHtml, context.RequestAborted);
            }
        });

        if (sourceDevMode && fileProvider is PhysicalFileProvider)
        {
            app.Use(async (context, next) =>
            {
                if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                {
                    await next();
                    return;
                }

                var path = StaticAssetCacheHeaders.ResolveHtmlEntryPointPath(
                    context.Request.Path.Value ?? string.Empty);
                if (!StaticAssetCacheHeaders.IsHtmlEntryPoint(path))
                {
                    await next();
                    return;
                }

                var fileInfo = fileProvider.GetFileInfo(path);
                if (!fileInfo.Exists)
                {
                    await next();
                    return;
                }

                await using var stream = fileInfo.CreateReadStream();
                using var reader = new StreamReader(stream);
                var html = await reader.ReadToEndAsync(context.RequestAborted);
                var stampedHtml = StaticAssetCacheHeaders.StampHtmlAssetUrls(
                    PwaManifest.WithServerNameHtml(html, Environment.MachineName),
                    sourceDevAssetVersion ?? "dev");
                if (string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase))
                {
                    stampedHtml = InjectModStylesheets(stampedHtml, app.Services.GetRequiredService<Services.Mods.ModStorageService>(), context.Request);
                }

                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
                context.Response.Headers.Pragma = "no-cache";
                await context.Response.WriteAsync(stampedHtml, context.RequestAborted);
            });
        }

        // Apply the same installation name to Apple's home-screen metadata,
        // including HTML available only as Brotli resources in published binaries.
        app.Use(async (context, next) =>
        {
            var path = StaticAssetCacheHeaders.ResolveHtmlEntryPointPath(context.Request.Path.Value ?? string.Empty);
            if ((!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
                || !StaticAssetCacheHeaders.IsHtmlEntryPoint(path))
            {
                await next();
                return;
            }
            var html = await ReadHtmlEntryPointAsync(fileProvider, path, context.RequestAborted);
            if (html is null)
            {
                await next();
                return;
            }
            var renderedHtml = PwaManifest.WithServerNameHtml(html, Environment.MachineName);
            if (string.Equals(path, "/index.html", StringComparison.OrdinalIgnoreCase))
            {
                renderedHtml = InjectModStylesheets(renderedHtml, app.Services.GetRequiredService<Services.Mods.ModStorageService>(), context.Request);
            }
            var eTag = StaticAssetCacheHeaders.CreateContentETag(renderedHtml);
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache, must-revalidate";
            context.Response.Headers.ETag = eTag;
            var ifNoneMatch = context.Request.Headers.IfNoneMatch.ToString();
            if (!string.IsNullOrEmpty(ifNoneMatch)
                && (ifNoneMatch.Contains('*', StringComparison.Ordinal)
                    || ifNoneMatch.Split(',').Any(tag => string.Equals(tag.Trim(), eTag, StringComparison.Ordinal))))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
            if (HttpMethods.IsGet(context.Request.Method))
            {
                await context.Response.WriteAsync(renderedHtml, context.RequestAborted);
            }
        });

        // In release builds, serve pre-compressed .br files for text assets
        if (useCompressedFiles)
        {
            app.UseMiddleware<CompressedStaticFilesMiddleware>(fileProvider);
        }

        var contentTypeProvider = new FileExtensionContentTypeProvider();
        contentTypeProvider.Mappings[".ico"] = "image/x-icon";
        contentTypeProvider.Mappings[".webp"] = "image/webp";
        contentTypeProvider.Mappings[".webmanifest"] = "application/manifest+json";
        contentTypeProvider.Mappings[".br"] = "application/octet-stream";
        contentTypeProvider.Mappings[".woff"] = "font/woff";
        contentTypeProvider.Mappings[".woff2"] = "font/woff2";
        contentTypeProvider.Mappings[".ttf"] = "font/ttf";
        contentTypeProvider.Mappings[".eot"] = "application/vnd.ms-fontobject";
        contentTypeProvider.Mappings[".zip"] = "application/zip";
        contentTypeProvider.Mappings[".wasm"] = "application/wasm";
        contentTypeProvider.Mappings[".bcmap"] = "application/octet-stream";
        contentTypeProvider.Mappings[".pfb"] = "application/octet-stream";
        contentTypeProvider.Mappings[".icc"] = "application/octet-stream";

        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = fileProvider,
            ContentTypeProvider = contentTypeProvider,
            OnPrepareResponse = ctx =>
            {
                var path = ctx.Context.Request.Path.Value ?? "";
                var isFont = StaticAssetCacheHeaders.IsFontAsset(path);

                if (isFont)
                {
                    ctx.Context.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
                    ctx.Context.Response.Headers["Access-Control-Allow-Origin"] = "*";
                }
                else
                {
#if DEBUG
                    ctx.Context.Response.Headers.Remove("ETag");
                    ctx.Context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
                    ctx.Context.Response.Headers.Pragma = "no-cache";
#else
                    // Let StaticFileMiddleware keep its built-in per-file validators.
                    ctx.Context.Response.Headers.CacheControl = StaticAssetCacheHeaders.GetCacheControl(path, ctx.Context.Request.QueryString.Value);
#endif
                }
            }
        });

    }

    internal static bool IsSourceDevLaunchMode()
    {
        return string.Equals(
            Environment.GetEnvironmentVariable("MIDTERM_LAUNCH_MODE"),
            "source-dev",
            StringComparison.OrdinalIgnoreCase);
    }

    public static void ConfigureMiddleware(
        WebApplication app,
        SettingsService settingsService,
        AuthService authService,
        ShareGrantService shareGrantService,
        BrowserPreviewOriginService previewOriginService,
        BrowserPreviewRegistry previewRegistry)
    {
        app.UseResponseCompression();
        Services.Connect.ConnectLocalAccessPolicy.Configure(app, previewOriginService);

        // HSTS middleware - always enabled (HTTPS only)
        app.Use(async (context, next) =>
        {
            context.Response.Headers.StrictTransportSecurity = "max-age=31536000; includeSubDomains";
            await next();
        });

        // Enable upgrade detection before authentication and preview authorization.
        app.UseWebSockets(new WebSocketOptions
        {
            KeepAliveInterval = TimeSpan.FromSeconds(30)
        });

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/webpreview", StringComparison.OrdinalIgnoreCase))
                PreviewProxyAuthorization.ApplyResponsePolicy(context);
            await next();
        });

        // Auth middleware must run BEFORE static files so unauthenticated users get redirected to login
        AuthMiddleware.ConfigureAuthMiddleware(
            app,
            settingsService,
            authService,
            shareGrantService,
            previewRegistry);

        // Layer-2 Enterprise Policy enforcement (zero overhead in pedestrian mode)
        app.UseMiddleware<PolicyEnforcementMiddleware>();

        // Web preview reverse proxy — after auth and policy checks, before security headers (short-circuits for /webpreview/*)
        app.UseMiddleware<WebPreviewProxyMiddleware>();

        // Security headers middleware
        app.Use(async (context, next) =>
        {
            var headers = context.Response.Headers;
            headers["X-Frame-Options"] = "SAMEORIGIN";
            headers["X-Content-Type-Options"] = "nosniff";
            headers["Referrer-Policy"] = "strict-origin-when-cross-origin";

            var devAssetOrigin = IsLocalDevAssetRequest(context.Request)
                && StaticAssetCacheHeaders.TryNormalizeLoopbackAssetOrigin(
                    context.Request.Query["devAssets"].ToString(),
                    out var normalizedDevAssetOrigin)
                    ? normalizedDevAssetOrigin
                    : null;
            var policySvc = app.Services.GetService<EffectivePolicyService>();
            var allowCloudConnectSrc = policySvc is null || (!policySvc.IsAirGapped && policySvc.IsUpdatesEffectivelyEnabled);
            headers.ContentSecurityPolicy = BuildContentSecurityPolicy(
                previewOriginService.GetOrigin(context.Request),
                devAssetOrigin,
                allowCloudConnectSrc);

            await next();
        });

        ConfigureStaticFiles(app);
    }

    internal static string BuildContentSecurityPolicy(
        string? previewOrigin = null,
        string? devAssetOrigin = null,
        bool allowCloudConnectSrc = true)
    {
        var frameSources = new List<string> { "'self'", "blob:", "data:" };
        if (!string.IsNullOrWhiteSpace(previewOrigin))
        {
            frameSources.Add(previewOrigin);
        }

        var devAssetSource = string.IsNullOrWhiteSpace(devAssetOrigin) ? string.Empty : " " + devAssetOrigin;
        var cloudConnectSrc = allowCloudConnectSrc ? " https://builds.tlbx.ai https://midterm.tlbx.ai" : string.Empty;
        return "default-src 'self'; " +
               $"script-src 'self' 'wasm-unsafe-eval'{devAssetSource}; " +
               "worker-src 'self' blob:; " +
               $"style-src 'self' 'unsafe-inline'{devAssetSource}; " +
               "img-src 'self' data: blob:; " +
               $"font-src 'self' data:{devAssetSource}; " +
               $"connect-src 'self' ws: wss:{cloudConnectSrc}; " +
               $"frame-src {string.Join(' ', frameSources)}; " +
               "frame-ancestors 'self'";
    }

    internal static async Task<string?> ReadHtmlEntryPointAsync(IFileProvider fileProvider, string path, CancellationToken ct)
    {
        var fileInfo = fileProvider.GetFileInfo(path);
        var compressed = !fileInfo.Exists;
        if (compressed) fileInfo = fileProvider.GetFileInfo(path + ".br");
        if (!fileInfo.Exists) return null;

        await using var stream = fileInfo.CreateReadStream();
        // Published archives retain only the Brotli version of compressible assets.
        // The dev overlay must rewrite that HTML before ordinary compressed serving.
        using var reader = new StreamReader(compressed ? new BrotliStream(stream, CompressionMode.Decompress) : stream);
        return await reader.ReadToEndAsync(ct);
    }

    private static string InjectModStylesheets(string html, Services.Mods.ModStorageService modStorage, HttpRequest request)
    {
        var tags = modStorage.BuildHeadStylesheetTags(request);
        if (string.IsNullOrEmpty(tags))
        {
            return html;
        }

        const string closingHead = "</head>";
        var idx = html.IndexOf(closingHead, StringComparison.OrdinalIgnoreCase);
        return idx < 0 ? html : html.Insert(idx, tags);
    }

    private static bool IsLocalDevAssetRequest(HttpRequest request) =>
        request.HttpContext.Connection.RemoteIpAddress is { } remoteAddress
        && IPAddress.IsLoopback(remoteAddress);
}
