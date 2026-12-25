using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Models.Mods;
using Ai.Tlbx.Ade.Server.Services.Policy;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Mods;

public sealed partial class ModStorageService
{
    public const string DeviceModeCookieName = "tlbx-mods-device";
    private const int MaxFilesPerMod = 200;
    private const long MaxSingleFileBytes = 5 * 1024 * 1024;
    private const long MaxModTotalBytes = 25 * 1024 * 1024;
    private const int MaxRedirects = 3;

    private static readonly Dictionary<string, string> AllowedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".css"] = "text/css; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".mjs"] = "text/javascript; charset=utf-8",
        [".html"] = "text/html; charset=utf-8",
        [".json"] = "application/json; charset=utf-8",
        [".svg"] = "image/svg+xml",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
        [".gif"] = "image/gif",
        [".woff"] = "font/woff",
        [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf",
        [".otf"] = "font/otf",
        [".mp3"] = "audio/mpeg",
        [".wav"] = "audio/wav",
        [".ogg"] = "audio/ogg",
        [".glsl"] = "text/plain; charset=utf-8",
        [".wgsl"] = "text/plain; charset=utf-8",
        [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/markdown; charset=utf-8"
    };

    private static readonly HashSet<string> ValidSlots = new(StringComparer.Ordinal)
    {
        "backdrop",
        "overlay",
        "header-left",
        "header-right",
        "sidebar-top",
        "sidebar-bottom",
        "empty-state",
        "terminal-chrome-top"
    };

    private static readonly SocketsHttpHandler AssetHttpHandler = new()
    {
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    };

    private static readonly HttpClient AssetHttpClient = new(AssetHttpHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(25)
    };

    private readonly SettingsService _settingsService;
    private readonly EffectivePolicyService _policy;
    private readonly Lock _gate = new();
    private readonly Dictionary<long, Action<ModRuntimeSnapshot>> _listeners = [];
    private readonly Dictionary<string, ModClientReport> _clientReports = new(StringComparer.Ordinal);
    private long _nextListenerId;
    private ModRegistryState? _cachedRegistry;

    public ModStorageService(SettingsService settingsService, EffectivePolicyService? policy = null)
    {
        _settingsService = settingsService;
        _policy = policy ?? EffectivePolicyService.CreateUnrestricted();
    }

    public string ModsRootDirectory => Path.Combine(_settingsService.SettingsDirectory, "mods");
    private string RegistryPath => Path.Combine(ModsRootDirectory, "registry.json");

    public long AddModsListener(Action<ModRuntimeSnapshot> listener)
    {
        lock (_gate)
        {
            var id = ++_nextListenerId;
            _listeners[id] = listener;
            return id;
        }
    }

    public void RemoveModsListener(long id)
    {
        lock (_gate)
        {
            _listeners.Remove(id);
        }
    }

    public ModListResponse ListMods()
    {
        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            var items = new List<ModInfoDto>(registry.Mods.Count);
            foreach (var entry in registry.Mods.Values.OrderBy(m => m.Order).ThenBy(m => m.Id, StringComparer.Ordinal))
            {
                var manifest = TryReadManifestLocked(entry.Id) ?? new ModManifest { Id = entry.Id, Name = entry.Id };
                var files = EnumerateModFilesLocked(entry.Id);
                var reports = _clientReports.Values
                    .Where(r => string.Equals(r.ModId, entry.Id, StringComparison.Ordinal))
                    .OrderByDescending(r => r.ReportedAt, StringComparer.Ordinal)
                    .ToList();

                items.Add(new ModInfoDto
                {
                    Id = entry.Id,
                    Enabled = entry.Enabled,
                    Order = entry.Order,
                    Revision = entry.Revision,
                    InstalledAt = entry.InstalledAt,
                    UpdatedAt = entry.UpdatedAt,
                    Source = entry.Source,
                    Manifest = manifest,
                    Files = files,
                    Settings = BuildEffectiveSettings(manifest, entry.Settings),
                    ClientReports = reports
                });
            }

            return new ModListResponse
            {
                Revision = registry.Revision,
                AllowScriptMods = registry.AllowScriptMods,
                Mods = items
            };
        }
    }

    public ModRuntimeSnapshot GetRuntimeSnapshot()
    {
        lock (_gate)
        {
            return BuildRuntimeSnapshotLocked(LoadRegistryLocked());
        }
    }

    public ModSpecResponse GetSpec()
    {
        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            var activeIds = registry.Mods.Values
                .Where(m => m.Enabled)
                .OrderBy(m => m.Order)
                .ThenBy(m => m.Id, StringComparer.Ordinal)
                .Select(m => m.Id)
                .ToList();

            return new ModSpecResponse
            {
                SchemaVersion = 1,
                ApiBase = "/api/mods",
                AssetUrlTemplate = "/api/mods/assets/{id}/{revision}/{path}",
                AllowScriptMods = registry.AllowScriptMods,
                AllowedExtensions = AllowedExtensions.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList(),
                Capabilities = ["css", "js", "slots", "terminalTheme", "assets"],
                Slots =
                [
                    new ModSlotSpec { Name = "backdrop", Description = "Fixed full-bleed layer behind translucent surfaces (pointer-events: none by default)." },
                    new ModSlotSpec { Name = "overlay", Description = "Fixed full-bleed layer above the UI (pointer-events: none by default; children opt in)." },
                    new ModSlotSpec { Name = "header-left", Description = "Compact status/action slot on the left side of the top bar." },
                    new ModSlotSpec { Name = "header-right", Description = "Compact status/action slot on the right side of the top bar." },
                    new ModSlotSpec { Name = "sidebar-top", Description = "Widget slot at the top of the sidebar." },
                    new ModSlotSpec { Name = "sidebar-bottom", Description = "Widget slot at the bottom of the sidebar." },
                    new ModSlotSpec { Name = "empty-state", Description = "Custom content inside the empty-state view when no session is active." },
                    new ModSlotSpec { Name = "terminal-chrome-top", Description = "Optional compact bar above the active terminal viewport." }
                ],
                Regions =
                [
                    "sidebar",
                    "session-list",
                    "header",
                    "terminals-area",
                    "command-bay",
                    "empty-state",
                    "settings"
                ],
                CssVariables =
                [
                    "--bg-terminal", "--terminal-bg", "--bg-primary", "--bg-elevated", "--bg-sidebar",
                    "--bg-surface", "--bg-input", "--bg-dropdown", "--bg-hover", "--bg-active",
                    "--bg-session-hover", "--bg-session-active", "--bg-settings", "--bg-tertiary",
                    "--bg-dialog", "--bg-dialog-muted", "--bg-dialog-chrome",
                    "--border-color", "--border-default", "--border-subtle", "--border-emphasis",
                    "--text-primary", "--text-terminal", "--text-secondary", "--text-muted",
                    "--accent-blue", "--accent-blue-hover", "--accent-cyan", "--accent-green",
                    "--accent-orange", "--accent-red", "--accent-violet", "--accent-gold",
                    "--cta-primary", "--cta-primary-text", "--btn-primary", "--btn-secondary",
                    "--shadow-color", "--overlay-bg", "--text-on-accent"
                ],
                TerminalThemeKeys =
                [
                    "background", "foreground", "cursor", "cursorAccent", "selectionBackground",
                    "selectionForeground", "black", "red", "green", "yellow", "blue", "magenta",
                    "cyan", "white", "brightBlack", "brightRed", "brightGreen", "brightYellow",
                    "brightBlue", "brightMagenta", "brightCyan", "brightWhite"
                ],
                SettingTypes = ["boolean", "range", "color", "select", "string"],
                JsContextMembers =
                [
                    "ctx.id", "ctx.version", "ctx.revision", "ctx.signal", "ctx.assetUrl(path)",
                    "ctx.onCleanup(fn)", "ctx.listen(target, event, handler, options?)",
                    "ctx.interval(fn, ms)", "ctx.raf(fn)", "ctx.slot(name)",
                    "ctx.settings", "ctx.onSettingsChange(cb)", "ctx.storage.{get,set,remove}",
                    "ctx.ui.{getTheme,onThemeChange,isMobile,prefersReducedMotion,toast,registerCommand}",
                    "ctx.events.on(name, cb)"
                ],
                JsEvents =
                [
                    "session:active",
                    "sessions:list",
                    "terminal:bell",
                    "agent:state",
                    "layout:change"
                ],
                ActiveModIds = activeIds
            };
        }
    }

    public ModInfoDto UpsertMod(string rawModId, ModUpsertRequest request)
    {
        var modId = ValidateModId(rawModId);
        ModRuntimeSnapshot snapshot;
        ModInfoDto result;

        lock (_gate)
        {
            Directory.CreateDirectory(ModsRootDirectory);
            var registry = LoadRegistryLocked();
            var modDir = GetModDirectoryLocked(modId);
            Directory.CreateDirectory(modDir);

            var existingManifest = TryReadManifestLocked(modId);
            var manifest = request.Manifest ?? existingManifest ?? new ModManifest();
            manifest.Id = modId;
            if (!string.IsNullOrWhiteSpace(request.Name))
            {
                manifest.Name = request.Name.Trim();
            }
            if (string.IsNullOrWhiteSpace(manifest.Name))
            {
                manifest.Name = modId;
            }
            if (!string.IsNullOrWhiteSpace(request.Version))
            {
                manifest.Version = request.Version.Trim();
            }
            if (string.IsNullOrWhiteSpace(manifest.Version))
            {
                manifest.Version = "1.0.0";
            }
            if (request.Description is not null)
            {
                manifest.Description = request.Description;
            }
            if (request.Author is not null)
            {
                manifest.Author = request.Author;
            }
            if (request.Order.HasValue)
            {
                manifest.Order = request.Order.Value;
            }

            if (request.ReplaceFiles == true && request.Files is not null)
            {
                ClearModFilesLocked(modDir);
            }

            if (request.Files is not null)
            {
                foreach (var (rawPath, fileInput) in request.Files)
                {
                    var relPath = NormalizeRelativePath(rawPath);
                    if (string.Equals(relPath, "mod.json", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    var bytes = DecodeFileInput(fileInput);
                    WriteModFileLocked(modDir, relPath, bytes);
                }
            }

            NormalizeAndInferManifest(manifest, EnumerateModFilesLocked(modId));
            ValidateManifest(manifest);
            EnforceModDirectoryLimitsLocked(modDir);

            WriteManifestLocked(modDir, manifest);

            var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            if (!registry.Mods.TryGetValue(modId, out var entry))
            {
                entry = new ModRegistryEntry
                {
                    Id = modId,
                    Enabled = request.Enable ?? true,
                    Order = manifest.Order,
                    Revision = 1,
                    InstalledAt = now,
                    UpdatedAt = now,
                    Source = string.IsNullOrWhiteSpace(request.Source) ? "local-prompt" : request.Source.Trim()
                };
                registry.Mods[modId] = entry;
            }
            else
            {
                if (request.Enable.HasValue)
                {
                    entry.Enabled = request.Enable.Value;
                }
                entry.Order = request.Order ?? manifest.Order;
                entry.Revision++;
                entry.UpdatedAt = now;
                if (!string.IsNullOrWhiteSpace(request.Source))
                {
                    entry.Source = request.Source.Trim();
                }
            }

            registry.Revision++;
            SaveRegistryLocked(registry);
            snapshot = BuildRuntimeSnapshotLocked(registry);
            result = BuildModInfoLocked(entry, manifest);
        }

        NotifyListeners(snapshot);
        return result;
    }

    public ModInfoDto WriteFile(string rawModId, string rawRelativePath, ModWriteFileRequest request)
    {
        var modId = ValidateModId(rawModId);
        var relPath = NormalizeRelativePath(rawRelativePath);
        if (string.Equals(relPath, "mod.json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Use PUT /api/mods/{id} to update mod.json.");
        }

        var bytes = DecodeFileInput(new ModFileInput { Content = request.Content, ContentBase64 = request.ContentBase64 });

        ModRuntimeSnapshot snapshot;
        ModInfoDto result;

        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            if (!registry.Mods.TryGetValue(modId, out var entry))
            {
                throw new KeyNotFoundException($"Mod '{modId}' does not exist.");
            }

            var modDir = GetModDirectoryLocked(modId);
            Directory.CreateDirectory(modDir);
            WriteModFileLocked(modDir, relPath, bytes);
            EnforceModDirectoryLimitsLocked(modDir);

            var manifest = TryReadManifestLocked(modId) ?? new ModManifest { Id = modId, Name = modId };
            entry.Revision++;
            entry.UpdatedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            registry.Revision++;
            SaveRegistryLocked(registry);

            snapshot = BuildRuntimeSnapshotLocked(registry);
            result = BuildModInfoLocked(entry, manifest);
        }

        NotifyListeners(snapshot);
        return result;
    }

    public ModInfoDto DeleteFile(string rawModId, string rawRelativePath)
    {
        var modId = ValidateModId(rawModId);
        var relPath = NormalizeRelativePath(rawRelativePath);
        if (string.Equals(relPath, "mod.json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Cannot delete mod.json directly; delete the mod instead.");
        }

        ModRuntimeSnapshot snapshot;
        ModInfoDto result;

        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            if (!registry.Mods.TryGetValue(modId, out var entry))
            {
                throw new KeyNotFoundException($"Mod '{modId}' does not exist.");
            }

            var modDir = GetModDirectoryLocked(modId);
            var fullPath = ResolveSafePath(modDir, relPath);
            if (!File.Exists(fullPath))
            {
                throw new KeyNotFoundException($"File '{relPath}' not found in mod '{modId}'.");
            }

            File.Delete(fullPath);
            var manifest = TryReadManifestLocked(modId) ?? new ModManifest { Id = modId, Name = modId };
            entry.Revision++;
            entry.UpdatedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            registry.Revision++;
            SaveRegistryLocked(registry);

            snapshot = BuildRuntimeSnapshotLocked(registry);
            result = BuildModInfoLocked(entry, manifest);
        }

        NotifyListeners(snapshot);
        return result;
    }

    public ModInfoDto PatchModState(string rawModId, ModStatePatchRequest request)
    {
        var modId = ValidateModId(rawModId);
        ModRuntimeSnapshot snapshot;
        ModInfoDto result;

        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            if (!registry.Mods.TryGetValue(modId, out var entry))
            {
                throw new KeyNotFoundException($"Mod '{modId}' does not exist.");
            }

            if (request.Enabled.HasValue)
            {
                entry.Enabled = request.Enabled.Value;
            }
            if (request.Order.HasValue)
            {
                entry.Order = request.Order.Value;
            }
            if (request.Settings is not null)
            {
                entry.Settings ??= new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var (key, value) in request.Settings)
                {
                    if (!string.IsNullOrWhiteSpace(key))
                    {
                        entry.Settings[key] = value.Clone();
                    }
                }
            }

            entry.Revision++;
            entry.UpdatedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            registry.Revision++;
            SaveRegistryLocked(registry);

            var manifest = TryReadManifestLocked(modId) ?? new ModManifest { Id = modId, Name = modId };
            snapshot = BuildRuntimeSnapshotLocked(registry);
            result = BuildModInfoLocked(entry, manifest);
        }

        NotifyListeners(snapshot);
        return result;
    }

    public ModRuntimeSnapshot PatchGlobalConfig(ModGlobalConfigPatchRequest request)
    {
        ModRuntimeSnapshot snapshot;
        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            if (request.AllowScriptMods.HasValue)
            {
                registry.AllowScriptMods = request.AllowScriptMods.Value;
            }
            registry.Revision++;
            SaveRegistryLocked(registry);
            snapshot = BuildRuntimeSnapshotLocked(registry);
        }

        NotifyListeners(snapshot);
        return snapshot;
    }

    public bool DeleteMod(string rawModId)
    {
        var modId = ValidateModId(rawModId);
        ModRuntimeSnapshot? snapshot = null;
        var deleted = false;

        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            if (registry.Mods.Remove(modId))
            {
                deleted = true;
                registry.Revision++;
                SaveRegistryLocked(registry);
                snapshot = BuildRuntimeSnapshotLocked(registry);
            }

            var modDir = GetModDirectoryLocked(modId);
            if (Directory.Exists(modDir))
            {
                Directory.Delete(modDir, recursive: true);
                deleted = true;
            }

            foreach (var key in _clientReports.Keys.Where(k => k.EndsWith(":" + modId, StringComparison.Ordinal)).ToArray())
            {
                _clientReports.Remove(key);
            }
        }

        if (snapshot is not null)
        {
            NotifyListeners(snapshot);
        }
        return deleted;
    }

    public int DisableAllMods()
    {
        ModRuntimeSnapshot snapshot;
        var count = 0;

        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            foreach (var entry in registry.Mods.Values)
            {
                if (entry.Enabled)
                {
                    entry.Enabled = false;
                    count++;
                }
            }

            if (count > 0)
            {
                registry.Revision++;
                SaveRegistryLocked(registry);
            }

            snapshot = BuildRuntimeSnapshotLocked(registry);
        }

        if (count > 0)
        {
            NotifyListeners(snapshot);
        }

        return count;
    }

    public async Task<ModFetchAssetResponse> FetchAssetAsync(
        string rawModId,
        ModFetchAssetRequest request,
        CancellationToken ct)
    {
        var modId = ValidateModId(rawModId);
        var relPath = NormalizeRelativePath(request.TargetPath);
        if (string.Equals(relPath, "mod.json", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("TargetPath cannot overwrite mod.json.");
        }

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Only HTTPS URLs are allowed for asset downloads.");
        }

        byte[] downloadedBytes;
        var currentUri = uri;
        for (var redirect = 0; ; redirect++)
        {
            await EnsurePublicHostAsync(currentUri, ct);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Get, currentUri);
            httpRequest.Headers.UserAgent.ParseAdd("tlbx-mod-asset-fetcher/1.0");
            using var response = await AssetHttpClient.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);

            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                if (redirect >= MaxRedirects)
                {
                    throw new InvalidOperationException("Too many redirects while fetching mod asset.");
                }
                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                {
                    throw new ArgumentException("Redirected asset URL must use HTTPS.");
                }
                continue;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new InvalidOperationException(string.Create(CultureInfo.InvariantCulture, $"Remote server returned HTTP {(int)response.StatusCode} while fetching asset."));
            }

            if (response.Content.Headers.ContentLength is > MaxSingleFileBytes)
            {
                throw new ArgumentException($"Remote asset exceeds the {MaxSingleFileBytes / (1024 * 1024)} MiB per-file limit.");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buffer = new byte[16384];
            long total = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                total += read;
                if (total > MaxSingleFileBytes)
                {
                    throw new ArgumentException($"Remote asset exceeds the {MaxSingleFileBytes / (1024 * 1024)} MiB per-file limit.");
                }
                ms.Write(buffer, 0, read);
            }

            downloadedBytes = ms.ToArray();
            break;
        }

        ModRuntimeSnapshot snapshot;
        long revision;
        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            if (!registry.Mods.TryGetValue(modId, out var entry))
            {
                throw new KeyNotFoundException($"Mod '{modId}' does not exist.");
            }

            var modDir = GetModDirectoryLocked(modId);
            Directory.CreateDirectory(modDir);
            WriteModFileLocked(modDir, relPath, downloadedBytes);
            EnforceModDirectoryLimitsLocked(modDir);

            entry.Revision++;
            entry.UpdatedAt = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            revision = entry.Revision;
            registry.Revision++;
            SaveRegistryLocked(registry);
            snapshot = BuildRuntimeSnapshotLocked(registry);
        }

        NotifyListeners(snapshot);
        return new ModFetchAssetResponse
        {
            ModId = modId,
            TargetPath = relPath,
            AssetUrl = string.Create(CultureInfo.InvariantCulture, $"/api/mods/assets/{modId}/{revision}/{relPath}"),
            Bytes = downloadedBytes.LongLength,
            Revision = revision
        };
    }

    public async Task<ModInfoDto> ImportZipAsync(Stream zipStream, bool? enable, string source, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16384];
        long total = 0;
        int read;
        while ((read = await zipStream.ReadAsync(buffer, ct)) > 0)
        {
            total += read;
            if (total > MaxModTotalBytes)
            {
                throw new ArgumentException($"Mod archive exceeds {MaxModTotalBytes / (1024 * 1024)} MiB.");
            }
            ms.Write(buffer, 0, read);
        }

        ms.Position = 0;
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);
        var entries = archive.Entries.Where(e => !string.IsNullOrEmpty(e.Name)).ToList();
        if (entries.Count == 0)
        {
            throw new ArgumentException("Mod archive is empty.");
        }
        if (entries.Count > MaxFilesPerMod)
        {
            throw new ArgumentException($"Mod archive contains more than {MaxFilesPerMod} files.");
        }

        // Allow either root mod.json or a single top-level directory containing mod.json
        string stripPrefix = "";
        var manifestEntry = entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/'), "mod.json", StringComparison.OrdinalIgnoreCase));
        if (manifestEntry is null)
        {
            var topDirs = entries
                .Select(e => e.FullName.Replace('\\', '/').Split('/', 2)[0])
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (topDirs.Count == 1)
            {
                stripPrefix = topDirs[0] + "/";
                manifestEntry = entries.FirstOrDefault(e =>
                    string.Equals(e.FullName.Replace('\\', '/'), stripPrefix + "mod.json", StringComparison.OrdinalIgnoreCase));
            }
        }

        if (manifestEntry is null)
        {
            throw new ArgumentException("Mod archive must contain a mod.json manifest.");
        }

        ModManifest manifest;
        await using (var manifestStream = manifestEntry.Open())
        {
            manifest = await JsonSerializer.DeserializeAsync(manifestStream, AppJsonContext.Default.ModManifest, ct)
                ?? throw new ArgumentException("Invalid mod.json manifest.");
        }

        var modId = ValidateModId(manifest.Id);
        var files = new Dictionary<string, ModFileInput>(StringComparer.Ordinal);
        long uncompressedTotal = 0;

        foreach (var entry in entries)
        {
            var rawName = entry.FullName.Replace('\\', '/');
            if (!string.IsNullOrEmpty(stripPrefix))
            {
                if (!rawName.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                rawName = rawName[stripPrefix.Length..];
            }

            if (string.IsNullOrWhiteSpace(rawName) || string.Equals(rawName, "mod.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var relPath = NormalizeRelativePath(rawName);
            await using var entryStream = entry.Open();
            using var entryMs = new MemoryStream();
            var entryBuf = new byte[16384];
            long fileBytes = 0;
            int n;
            while ((n = await entryStream.ReadAsync(entryBuf, ct)) > 0)
            {
                fileBytes += n;
                uncompressedTotal += n;
                if (fileBytes > MaxSingleFileBytes)
                {
                    throw new ArgumentException($"File '{relPath}' exceeds {MaxSingleFileBytes / (1024 * 1024)} MiB.");
                }
                if (uncompressedTotal > MaxModTotalBytes)
                {
                    throw new ArgumentException($"Uncompressed mod exceeds {MaxModTotalBytes / (1024 * 1024)} MiB.");
                }
                entryMs.Write(entryBuf, 0, n);
            }

            files[relPath] = new ModFileInput { ContentBase64 = Convert.ToBase64String(entryMs.ToArray()) };
        }

        return UpsertMod(modId, new ModUpsertRequest
        {
            Manifest = manifest,
            Files = files,
            Enable = enable ?? true,
            ReplaceFiles = true,
            Source = source
        });
    }

    public async Task<ModInfoDto> ImportPathAsync(string sourcePath, bool? enable, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            throw new ArgumentException("Source path is required.");
        }

        var fullPath = Path.GetFullPath(sourcePath.Trim());
        if (File.Exists(fullPath))
        {
            await using var fs = File.OpenRead(fullPath);
            return await ImportZipAsync(fs, enable, "imported-zip", ct);
        }

        if (!Directory.Exists(fullPath))
        {
            throw new FileNotFoundException($"Mod pack path not found: {fullPath}");
        }

        var manifestPath = Path.Combine(fullPath, "mod.json");
        if (!File.Exists(manifestPath))
        {
            throw new ArgumentException($"Directory '{fullPath}' does not contain a mod.json file.");
        }

        var manifestJson = await File.ReadAllTextAsync(manifestPath, ct);
        var manifest = JsonSerializer.Deserialize(manifestJson, AppJsonContext.Default.ModManifest)
            ?? throw new ArgumentException("Invalid mod.json manifest.");
        var modId = ValidateModId(manifest.Id);

        var files = new Dictionary<string, ModFileInput>(StringComparer.Ordinal);
        long totalBytes = 0;

        foreach (var filePath in Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories))
        {
            var attrs = File.GetAttributes(filePath);
            if (attrs.HasFlag(FileAttributes.ReparsePoint))
            {
                throw new ArgumentException($"Symlinks are not allowed in mod packs: '{filePath}'.");
            }

            var rel = Path.GetRelativePath(fullPath, filePath).Replace('\\', '/');
            if (string.Equals(rel, "mod.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var normalized = NormalizeRelativePath(rel);
            var bytes = await File.ReadAllBytesAsync(filePath, ct);
            if (bytes.LongLength > MaxSingleFileBytes)
            {
                throw new ArgumentException($"File '{normalized}' exceeds {MaxSingleFileBytes / (1024 * 1024)} MiB.");
            }
            totalBytes += bytes.LongLength;
            if (totalBytes > MaxModTotalBytes)
            {
                throw new ArgumentException($"Mod directory exceeds {MaxModTotalBytes / (1024 * 1024)} MiB.");
            }
            if (files.Count >= MaxFilesPerMod)
            {
                throw new ArgumentException($"Mod directory exceeds {MaxFilesPerMod} files.");
            }

            files[normalized] = new ModFileInput { ContentBase64 = Convert.ToBase64String(bytes) };
        }

        return UpsertMod(modId, new ModUpsertRequest
        {
            Manifest = manifest,
            Files = files,
            Enable = enable ?? true,
            ReplaceFiles = true,
            Source = "imported-dir"
        });
    }

    public byte[] ExportZip(string rawModId)
    {
        var modId = ValidateModId(rawModId);
        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            if (!registry.Mods.ContainsKey(modId))
            {
                throw new KeyNotFoundException($"Mod '{modId}' does not exist.");
            }

            var modDir = GetModDirectoryLocked(modId);
            if (!Directory.Exists(modDir))
            {
                throw new KeyNotFoundException($"Mod directory for '{modId}' does not exist.");
            }

            using var ms = new MemoryStream();
            using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var filePath in Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(modDir, filePath).Replace('\\', '/');
                    var entry = archive.CreateEntry(rel, CompressionLevel.Optimal);
                    using var entryStream = entry.Open();
                    using var fs = File.OpenRead(filePath);
                    fs.CopyTo(entryStream);
                }
            }

            return ms.ToArray();
        }
    }

    public bool TryResolveAssetFile(string rawModId, string rawRelativePath, out string fullPath, out string contentType)
    {
        fullPath = "";
        contentType = "application/octet-stream";

        try
        {
            var modId = ValidateModId(rawModId);
            var relPath = NormalizeRelativePath(rawRelativePath);
            var ext = Path.GetExtension(relPath);
            if (!AllowedExtensions.TryGetValue(ext, out var mime))
            {
                return false;
            }

            lock (_gate)
            {
                var modDir = GetModDirectoryLocked(modId);
                var candidate = ResolveSafePath(modDir, relPath);
                if (!File.Exists(candidate))
                {
                    return false;
                }

                if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                {
                    return false;
                }

                fullPath = candidate;
                contentType = mime;
                return true;
            }
        }
        catch
        {
            return false;
        }
    }

    public string BuildHeadStylesheetTags(HttpRequest request)
    {
        if (_policy.IsCorporateManaged && !_policy.Policy.Mods.Enabled)
        {
            return string.Empty;
        }

        if (IsSafeModeRequest(request))
        {
            return string.Empty;
        }

        if (request.Cookies.TryGetValue(DeviceModeCookieName, out var deviceMode)
            && string.Equals(deviceMode, "off", StringComparison.OrdinalIgnoreCase))
        {
            return string.Empty;
        }

        var snapshot = GetRuntimeSnapshot();
        if (snapshot.ActiveMods.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        foreach (var mod in snapshot.ActiveMods)
        {
            foreach (var style in mod.Styles)
            {
                var href = string.Create(CultureInfo.InvariantCulture, $"/api/mods/assets/{Uri.EscapeDataString(mod.Id)}/{mod.Revision}/{EscapePathSegments(style)}");
                sb.Append("    <link rel=\"stylesheet\" data-tlbx-mod-style=\"")
                  .Append(WebUtility.HtmlEncode(mod.Id))
                  .Append("\" data-tlbx-mod-rev=\"")
                  .Append(mod.Revision.ToString(CultureInfo.InvariantCulture))
                  .Append("\" href=\"")
                  .Append(href)
                  .Append("\" />\n");
            }
        }

        return sb.ToString();
    }

    public static bool IsSafeModeRequest(HttpRequest request)
    {
        if (request.Query.TryGetValue("safeMode", out var safeMode)
            && (string.Equals(safeMode.ToString(), "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(safeMode.ToString(), "true", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (request.Query.TryGetValue("mods", out var modsParam)
            && string.Equals(modsParam.ToString(), "off", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    public void ReportClientStatus(ModStatusReportRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.ClientId))
        {
            return;
        }

        var clientId = request.ClientId.Trim();
        if (clientId.Length > 128)
        {
            clientId = clientId[..128];
        }

        var now = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        lock (_gate)
        {
            // Clear stale reports for this client before storing the fresh snapshot
            foreach (var key in _clientReports.Keys.Where(k => k.StartsWith(clientId + ":", StringComparison.Ordinal)).ToArray())
            {
                _clientReports.Remove(key);
            }

            foreach (var entry in request.Entries.Take(128))
            {
                if (string.IsNullOrWhiteSpace(entry.ModId))
                {
                    continue;
                }

                var modId = entry.ModId.Trim();
                var key = $"{clientId}:{modId}";
                _clientReports[key] = new ModClientReport
                {
                    ClientId = clientId,
                    ModId = modId,
                    Revision = entry.Revision,
                    Status = entry.Status is "loaded" or "faulted" or "disabled" ? entry.Status : "loaded",
                    Error = entry.Error?.Length > 1024 ? entry.Error[..1024] : entry.Error,
                    Stack = entry.Stack?.Length > 4096 ? entry.Stack[..4096] : entry.Stack,
                    ReportedAt = now
                };
            }
        }
    }

    public ModStatusResponse GetClientStatus()
    {
        lock (_gate)
        {
            var registry = LoadRegistryLocked();
            return new ModStatusResponse
            {
                Revision = registry.Revision,
                Reports = _clientReports.Values
                    .OrderByDescending(r => r.ReportedAt, StringComparer.Ordinal)
                    .ToList()
            };
        }
    }

    private ModRuntimeSnapshot BuildRuntimeSnapshotLocked(ModRegistryState registry)
    {
        if (_policy.IsCorporateManaged && !_policy.Policy.Mods.Enabled)
        {
            return new ModRuntimeSnapshot
            {
                Revision = registry.Revision,
                AllowScriptMods = false,
                ActiveMods = []
            };
        }

        var active = new List<ModRuntimeItem>();
        foreach (var entry in registry.Mods.Values
            .Where(m => m.Enabled)
            .OrderBy(m => m.Order)
            .ThenBy(m => m.Id, StringComparer.Ordinal))
        {
            if (_policy.IsCorporateManaged &&
                _policy.Policy.Mods.AllowedModIds.Count > 0 &&
                !_policy.Policy.Mods.AllowedModIds.Any(id => string.Equals(id, entry.Id, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var manifest = TryReadManifestLocked(entry.Id);
            if (manifest is null)
            {
                continue;
            }

            var effectiveAllowScripts = registry.AllowScriptMods &&
                (!_policy.IsCorporateManaged || _policy.Policy.Mods.AllowScriptMods);
            var runtimeSlots = new List<ModSlotDefinition>();
            if (effectiveAllowScripts && manifest.Slots is { Count: > 0 })
            {
                var modDir = GetModDirectoryLocked(entry.Id);
                foreach (var slot in manifest.Slots)
                {
                    string? htmlContent = null;
                    try
                    {
                        var rel = NormalizeRelativePath(slot.Html);
                        var full = ResolveSafePath(modDir, rel);
                        if (File.Exists(full) && !File.GetAttributes(full).HasFlag(FileAttributes.ReparsePoint) && new FileInfo(full).Length <= 256 * 1024)
                        {
                            htmlContent = File.ReadAllText(full, Encoding.UTF8);
                        }
                    }
                    catch
                    {
                        htmlContent = null;
                    }

                    runtimeSlots.Add(new ModSlotDefinition
                    {
                        Slot = slot.Slot,
                        Html = slot.Html,
                        Shadow = slot.Shadow,
                        HtmlContent = htmlContent
                    });
                }
            }

            active.Add(new ModRuntimeItem
            {
                Id = entry.Id,
                Name = string.IsNullOrWhiteSpace(manifest.Name) ? entry.Id : manifest.Name,
                Version = string.IsNullOrWhiteSpace(manifest.Version) ? "1.0.0" : manifest.Version,
                Revision = entry.Revision,
                Order = entry.Order,
                Capabilities = manifest.Capabilities ?? [],
                Styles = manifest.Styles ?? [],
                Scripts = effectiveAllowScripts ? (manifest.Scripts ?? []) : [],
                Slots = runtimeSlots,
                TerminalTheme = manifest.TerminalTheme,
                Settings = BuildEffectiveSettings(manifest, entry.Settings),
                SettingDefinitions = manifest.Settings ?? []
            });
        }

        return new ModRuntimeSnapshot
        {
            Revision = registry.Revision,
            AllowScriptMods = registry.AllowScriptMods && (!_policy.IsCorporateManaged || _policy.Policy.Mods.AllowScriptMods),
            ActiveMods = active
        };
    }

    private ModInfoDto BuildModInfoLocked(ModRegistryEntry entry, ModManifest manifest)
    {
        return new ModInfoDto
        {
            Id = entry.Id,
            Enabled = entry.Enabled,
            Order = entry.Order,
            Revision = entry.Revision,
            InstalledAt = entry.InstalledAt,
            UpdatedAt = entry.UpdatedAt,
            Source = entry.Source,
            Manifest = manifest,
            Files = EnumerateModFilesLocked(entry.Id),
            Settings = BuildEffectiveSettings(manifest, entry.Settings),
            ClientReports = _clientReports.Values
                .Where(r => string.Equals(r.ModId, entry.Id, StringComparison.Ordinal))
                .OrderByDescending(r => r.ReportedAt, StringComparer.Ordinal)
                .ToList()
        };
    }

    private static Dictionary<string, JsonElement> BuildEffectiveSettings(
        ModManifest manifest,
        Dictionary<string, JsonElement>? overrides)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        if (manifest.Settings is not null)
        {
            foreach (var def in manifest.Settings)
            {
                if (!string.IsNullOrWhiteSpace(def.Key) && def.Default.HasValue)
                {
                    result[def.Key] = def.Default.Value.Clone();
                }
            }
        }

        if (overrides is not null)
        {
            foreach (var (key, value) in overrides)
            {
                result[key] = value.Clone();
            }
        }

        return result;
    }

    private void NotifyListeners(ModRuntimeSnapshot snapshot)
    {
        Action<ModRuntimeSnapshot>[] listeners;
        lock (_gate)
        {
            listeners = [.. _listeners.Values];
        }

        foreach (var listener in listeners)
        {
            try
            {
                listener(snapshot);
            }
            catch (Exception ex)
            {
                Log.Warn(() => $"Mods listener error: {ex.Message}");
            }
        }
    }

    private ModRegistryState LoadRegistryLocked()
    {
        if (_cachedRegistry is not null)
        {
            return _cachedRegistry;
        }

        if (File.Exists(RegistryPath))
        {
            try
            {
                var json = File.ReadAllText(RegistryPath);
                var parsed = JsonSerializer.Deserialize(json, AppJsonContext.Default.ModRegistryState);
                if (parsed is not null)
                {
                    parsed.Mods ??= new Dictionary<string, ModRegistryEntry>(StringComparer.Ordinal);
                    _cachedRegistry = parsed;
                    return parsed;
                }
            }
            catch (Exception ex)
            {
                Log.Warn(() => $"Could not load mods registry '{RegistryPath}': {ex.Message}");
            }
        }

        _cachedRegistry = new ModRegistryState();
        return _cachedRegistry;
    }

    private void SaveRegistryLocked(ModRegistryState registry)
    {
        Directory.CreateDirectory(ModsRootDirectory);
        var json = JsonSerializer.Serialize(registry, AppJsonContext.Default.ModRegistryState);
        var tmpPath = RegistryPath + ".tmp";
        File.WriteAllText(tmpPath, json, Encoding.UTF8);
        File.Move(tmpPath, RegistryPath, overwrite: true);
        _cachedRegistry = registry;
    }

    private string GetModDirectoryLocked(string modId) => Path.Combine(ModsRootDirectory, modId);

    private ModManifest? TryReadManifestLocked(string modId)
    {
        var manifestPath = Path.Combine(GetModDirectoryLocked(modId), "mod.json");
        if (!File.Exists(manifestPath))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(manifestPath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, AppJsonContext.Default.ModManifest);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Failed to read manifest for mod '{modId}': {ex.Message}");
            return null;
        }
    }

    private void WriteManifestLocked(string modDir, ModManifest manifest)
    {
        var manifestPath = Path.Combine(modDir, "mod.json");
        var tmpPath = manifestPath + ".tmp";
        var json = JsonSerializer.Serialize(manifest, AppJsonContext.Default.ModManifest);
        File.WriteAllText(tmpPath, json, Encoding.UTF8);
        File.Move(tmpPath, manifestPath, overwrite: true);
    }

    private List<string> EnumerateModFilesLocked(string modId)
    {
        var modDir = GetModDirectoryLocked(modId);
        if (!Directory.Exists(modDir))
        {
            return [];
        }

        return Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(modDir, p).Replace('\\', '/'))
            .OrderBy(p => p, StringComparer.Ordinal)
            .ToList();
    }

    private static void ClearModFilesLocked(string modDir)
    {
        if (!Directory.Exists(modDir))
        {
            return;
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(modDir).ToArray())
        {
            if (Directory.Exists(entry))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }
    }

    private static void WriteModFileLocked(string modDir, string relPath, byte[] bytes)
    {
        if (bytes.LongLength > MaxSingleFileBytes)
        {
            throw new ArgumentException($"File '{relPath}' exceeds {MaxSingleFileBytes / (1024 * 1024)} MiB.");
        }

        var fullPath = ResolveSafePath(modDir, relPath);
        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var tmpPath = fullPath + ".tmp";
        File.WriteAllBytes(tmpPath, bytes);
        File.Move(tmpPath, fullPath, overwrite: true);
    }

    private static void EnforceModDirectoryLimitsLocked(string modDir)
    {
        var files = Directory.EnumerateFiles(modDir, "*", SearchOption.AllDirectories).ToList();
        if (files.Count > MaxFilesPerMod)
        {
            throw new ArgumentException($"Mod exceeds maximum file count ({MaxFilesPerMod}).");
        }

        long totalBytes = 0;
        foreach (var file in files)
        {
            totalBytes += new FileInfo(file).Length;
        }

        if (totalBytes > MaxModTotalBytes)
        {
            throw new ArgumentException($"Mod exceeds maximum total size ({MaxModTotalBytes / (1024 * 1024)} MiB).");
        }
    }

    private static void NormalizeAndInferManifest(ModManifest manifest, List<string> existingFiles)
    {
        if (manifest.Styles is null)
        {
            var autoCss = existingFiles
                .Where(f => f.EndsWith(".css", StringComparison.OrdinalIgnoreCase) && !f.Contains('/', StringComparison.Ordinal))
                .ToList();
            if (autoCss.Count > 0)
            {
                manifest.Styles = autoCss;
            }
        }

        if (manifest.Scripts is null)
        {
            var autoJs = existingFiles
                .Where(f => (f.EndsWith(".js", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase))
                            && !f.Contains('/', StringComparison.Ordinal))
                .ToList();
            if (autoJs.Count > 0)
            {
                manifest.Scripts = autoJs;
            }
        }

        var caps = new HashSet<string>(manifest.Capabilities ?? [], StringComparer.Ordinal);
        if (manifest.Styles is { Count: > 0 }) caps.Add("css");
        if (manifest.Scripts is { Count: > 0 }) caps.Add("js");
        if (manifest.Slots is { Count: > 0 }) caps.Add("slots");
        if (manifest.TerminalTheme is { Count: > 0 }) caps.Add("terminalTheme");
        manifest.Capabilities = caps.OrderBy(c => c, StringComparer.Ordinal).ToList();
    }

    private static void ValidateManifest(ModManifest manifest)
    {
        ValidateModId(manifest.Id);
        if (manifest.Styles is not null)
        {
            manifest.Styles = manifest.Styles.Select(NormalizeRelativePath).ToList();
        }
        if (manifest.Scripts is not null)
        {
            manifest.Scripts = manifest.Scripts.Select(NormalizeRelativePath).ToList();
        }
        if (manifest.Slots is not null)
        {
            foreach (var slot in manifest.Slots)
            {
                if (!ValidSlots.Contains(slot.Slot))
                {
                    throw new ArgumentException($"Unknown mod slot '{slot.Slot}'. Valid slots: {string.Join(", ", ValidSlots)}.");
                }
                slot.Html = NormalizeRelativePath(slot.Html);
            }
        }
    }

    private static byte[] DecodeFileInput(ModFileInput input)
    {
        if (input.ContentBase64 is not null)
        {
            try
            {
                return Convert.FromBase64String(input.ContentBase64);
            }
            catch (FormatException)
            {
                throw new ArgumentException("Invalid base64 file content.");
            }
        }

        return Encoding.UTF8.GetBytes(input.Content ?? string.Empty);
    }

    public static string ValidateModId(string rawId)
    {
        var trimmed = (rawId ?? string.Empty).Trim().ToLowerInvariant();
        if (!ModIdRegex().IsMatch(trimmed))
        {
            throw new ArgumentException("Mod id must match ^[a-z0-9][a-z0-9-]{0,63}$.");
        }
        return trimmed;
    }

    public static string NormalizeRelativePath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            throw new ArgumentException("Relative file path is required.");
        }

        var normalized = rawPath.Trim().Replace('\\', '/');
        if (normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Contains('\0', StringComparison.Ordinal) || normalized.Any(char.IsControl))
        {
            throw new ArgumentException($"Invalid relative file path: '{rawPath}'.");
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
        {
            throw new ArgumentException($"Path traversal is not allowed: '{rawPath}'.");
        }

        var clean = string.Join('/', segments);
        var ext = Path.GetExtension(clean);
        if (string.IsNullOrEmpty(ext) || !AllowedExtensions.ContainsKey(ext))
        {
            throw new ArgumentException($"File extension '{ext}' is not allowed in mod packs.");
        }

        return clean;
    }

    private static string ResolveSafePath(string modDir, string normalizedRelativePath)
    {
        var rootFull = Path.GetFullPath(modDir);
        var combined = Path.GetFullPath(Path.Combine(rootFull, normalizedRelativePath.Replace('/', Path.DirectorySeparatorChar)));
        var rootWithSep = rootFull.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ? rootFull : rootFull + Path.DirectorySeparatorChar;
        if (!combined.StartsWith(rootWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new ArgumentException("Resolved path escaped the mod directory.");
        }

        return combined;
    }

    private static string EscapePathSegments(string relPath) =>
        string.Join('/', relPath.Split('/').Select(Uri.EscapeDataString));

    private static async Task EnsurePublicHostAsync(Uri uri, CancellationToken ct)
    {
        if (uri.IsLoopback || string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Asset downloads cannot target localhost or loopback addresses.");
        }

        IPAddress[] addresses;
        if (IPAddress.TryParse(uri.Host, out var literal))
        {
            addresses = [literal];
        }
        else
        {
            addresses = await Dns.GetHostAddressesAsync(uri.Host, ct);
        }

        if (addresses.Length == 0)
        {
            throw new InvalidOperationException($"Could not resolve host '{uri.Host}'.");
        }

        foreach (var addr in addresses)
        {
            if (IsPrivateOrLocalAddress(addr))
            {
                throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"Asset downloads cannot target private or local address '{addr}'."));
            }
        }
    }

    private static bool IsPrivateOrLocalAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return b[0] == 0
                || b[0] == 10
                || b[0] == 127
                || (b[0] == 169 && b[1] == 254)
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168)
                || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast || address.Equals(IPAddress.IPv6None))
            {
                return true;
            }
            var b = address.GetAddressBytes();
            return (b[0] & 0xFE) == 0xFC; // fc00::/7 unique local
        }

        return true;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,63}$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, 1000)]
    private static partial Regex ModIdRegex();
}
