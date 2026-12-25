using Ai.Tlbx.Ade.Server.Models.Files;
using Ai.Tlbx.Ade.Server.Services.Git;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using System.Threading.Channels;

namespace Ai.Tlbx.Ade.Server.Services;

public static class FileEndpoints
{
    public static void MapFileEndpoints(
        WebApplication app,
        TtyHostSessionManager sessionManager,
        SessionPathAllowlistService allowlistService,
        SettingsService settingsService,
        GitWatcherService gitWatcher)
    {
        var policyService = app.Services.GetService<Services.Policy.EffectivePolicyService>();
        var fileService = new FileService(sessionManager, allowlistService, gitWatcher, policyService);
        var documents = new FileDocumentService();
        var uploadSessions = new FileUploadSessionStore();
        FileOperationEndpoints.Map(app, fileService, settingsService);
        var readers = app.MapGroup("/api/files").AddEndpointFilter(new FileSessionIdentityFilter(fileService, settingsService));

        readers.MapGet("/events", async (HttpContext context, string path, string sessionId) =>
        {
            var (resolved, error) = await ResolveFileAccessAsync(path, sessionId, fileService);
            if (error is not null) { await error.ExecuteAsync(context); return; }
            if (!Directory.Exists(resolved)) { context.Response.StatusCode = 404; return; }
            var ct = context.RequestAborted;
            var changes = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
            { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true, SingleWriter = false });
            using var watcher = new FileSystemWatcher(resolved!)
            { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
            FileSystemEventHandler changed = (_, _) => changes.Writer.TryWrite(true);
            RenamedEventHandler renamed = (_, _) => changes.Writer.TryWrite(true);
            ErrorEventHandler overflow = (_, _) => changes.Writer.TryWrite(true);
            watcher.Changed += changed; watcher.Created += changed; watcher.Deleted += changed;
            watcher.Renamed += renamed; watcher.Error += overflow;
            watcher.EnableRaisingEvents = true;
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-cache";
            try
            {
                await context.Response.WriteAsync("event: ready\ndata: 1\n\n", ct); await context.Response.Body.FlushAsync(ct);
                // Link closes idle streams after 30 seconds. SSE comments keep a
                // quiet directory connected without triggering a file refresh.
                var interval = TimeSpan.FromSeconds(15);
                var keepAlive = Task.Delay(interval, ct);
                var change = changes.Reader.WaitToReadAsync(ct).AsTask();
                while (!ct.IsCancellationRequested)
                {
                    if (await Task.WhenAny(change, keepAlive) == keepAlive)
                    {
                        await context.Response.WriteAsync(": keep-alive\n\n", ct);
                        keepAlive = Task.Delay(interval, ct);
                    }
                    else
                    {
                        if (!await change) break;
                        await Task.Delay(180, ct);
                        while (changes.Reader.TryRead(out _)) { }
                        await context.Response.WriteAsync("event: changed\ndata: 1\n\n", ct);
                        change = changes.Reader.WaitToReadAsync(ct).AsTask();
                    }
                    await context.Response.Body.FlushAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        });

        var picker = app.MapGroup("/api/files/picker");
#if WINDOWS
        if (settingsService.IsRunningAsService)
        {
            picker.AddEndpointFilter(async (context, next) =>
            {
                if (!OperatingSystem.IsWindows()) return await next(context);
                var settings = settingsService.Load();
                if (!TtyHostSpawner.TryGetUserToken(settings.RunAsUser, settings.RunAsUserSid, out var rawToken, out _))
                    return Results.Problem("The Windows user session is unavailable.", statusCode: 503);

                using var token = new Microsoft.Win32.SafeHandles.SafeAccessTokenHandle(rawToken);
                return await System.Security.Principal.WindowsIdentity.RunImpersonatedAsync(token, () => next(context).AsTask());
            });
        }
#endif
        picker.MapGet("/home", () =>
        {
            var settings = settingsService.Load();
            var homePath = LauncherPathResolver.ResolveHomePath(settings);
            var startPath = LauncherPathResolver.ResolveStartPath(settings);
            return Results.Json(
                new LauncherPathResponse
                {
                    Path = homePath,
                    HomePath = homePath,
                    StartPath = startPath
                },
                AppJsonContext.Default.LauncherPathResponse);
        });

        picker.MapGet("/roots", () =>
        {
            var roots = GetLauncherRootEntries().ToArray();
            return Results.Json(
                new LauncherDirectoryListResponse
                {
                    Path = string.Empty,
                    ParentPath = null,
                    Entries = roots
                },
                AppJsonContext.Default.LauncherDirectoryListResponse);
        });

        picker.MapGet("/directories", (string path) =>
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return Results.BadRequest("Path is required");
            }

            if (!TryNormalizeExistingDirectory(path, out var fullPath, out var errorResult))
            {
                return errorResult!;
            }

            try
            {
                var entries = Directory.EnumerateDirectories(fullPath)
                    .Select(directory => new LauncherDirectoryEntry
                    {
                        Name = Path.GetFileName(directory),
                        FullPath = directory,
                        IsRoot = false
                    })
                    .OrderBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var parentPath = Directory.GetParent(fullPath)?.FullName;
                return Results.Json(
                    new LauncherDirectoryListResponse
                    {
                        Path = fullPath,
                        ParentPath = parentPath,
                        Entries = entries
                    },
                    AppJsonContext.Default.LauncherDirectoryListResponse);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.StatusCode(403);
            }
            catch (IOException ex)
            {
                return Results.Problem(ex.Message);
            }
        });

        picker.MapGet("/writable", (string path) =>
        {
            if (!TryNormalizeExistingDirectory(path, out var fullPath, out var errorResult))
            {
                return errorResult!;
            }

            return Results.Json(
                new LauncherDirectoryAccessResponse
                {
                    Path = fullPath,
                    CanWrite = IsLauncherDirectoryWritable(fullPath)
                },
                AppJsonContext.Default.LauncherDirectoryAccessResponse);
        });

        picker.MapPost("/folders", (LauncherCreateDirectoryRequest request) =>
        {
            if (!TryNormalizeExistingDirectory(request.ParentPath, out var parentPath, out var errorResult))
            {
                return errorResult!;
            }

            if (!IsLauncherDirectoryWritable(parentPath))
            {
                return Results.Text("Directory is not writable", statusCode: StatusCodes.Status403Forbidden);
            }

            if (!TryValidateLauncherDirectoryName(request.Name, out var directoryName, out var validationError))
            {
                return Results.Text(validationError, statusCode: StatusCodes.Status400BadRequest);
            }

            var targetPath = Path.GetFullPath(Path.Combine(parentPath, directoryName));
            if (!FileService.IsWithinDirectory(targetPath, parentPath))
            {
                return Results.Text(
                    "Folder name must stay within the selected directory",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (Directory.Exists(targetPath) || File.Exists(targetPath))
            {
                return Results.Text(
                    "A file or folder with that name already exists",
                    statusCode: StatusCodes.Status409Conflict);
            }

            try
            {
                Directory.CreateDirectory(targetPath);
                return Results.Json(
                    new LauncherDirectoryMutationResponse
                    {
                        Path = targetPath
                    },
                    AppJsonContext.Default.LauncherDirectoryMutationResponse);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            catch (IOException ex)
            {
                return Results.Problem(ex.Message);
            }
        });

        picker.MapPost("/clone", async (LauncherCloneRepositoryRequest request, CancellationToken ct) =>
        {
            if (!TryNormalizeExistingDirectory(request.ParentPath, out var parentPath, out var errorResult))
            {
                return errorResult!;
            }

            if (!IsLauncherDirectoryWritable(parentPath))
            {
                return Results.Text("Directory is not writable", statusCode: StatusCodes.Status403Forbidden);
            }

            if (!TryResolveCloneDirectoryName(request.RepositoryUrl, out var directoryName))
            {
                return Results.Text("Repository URL is invalid", statusCode: StatusCodes.Status400BadRequest);
            }

            var repositoryUrl = request.RepositoryUrl.Trim();
            var targetPath = Path.GetFullPath(Path.Combine(parentPath, directoryName));
            if (!FileService.IsWithinDirectory(targetPath, parentPath))
            {
                return Results.Text(
                    "Repository destination must stay within the selected directory",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            if (Directory.Exists(targetPath) || File.Exists(targetPath))
            {
                return Results.Text(
                    "A file or folder with that name already exists",
                    statusCode: StatusCodes.Status409Conflict);
            }

            try
            {
                ct.ThrowIfCancellationRequested();
                var (exitCode, stdout, stderr) = await GitCommandRunner.CloneAsync(
                    parentPath,
                    repositoryUrl,
                    directoryName);
                if (exitCode != 0)
                {
                    var failureText = string.IsNullOrWhiteSpace(stderr)
                        ? (string.IsNullOrWhiteSpace(stdout) ? "Git clone failed" : stdout.Trim())
                        : stderr.Trim();
                    return Results.Text(
                        failureText,
                        statusCode: exitCode < 0 ? StatusCodes.Status500InternalServerError : StatusCodes.Status400BadRequest);
                }

                return Results.Json(
                    new LauncherDirectoryMutationResponse
                    {
                        Path = targetPath
                    },
                    AppJsonContext.Default.LauncherDirectoryMutationResponse);
            }
            catch (OperationCanceledException)
            {
                return Results.Text("Git clone was cancelled", statusCode: 499);
            }
        });

        readers.MapPost("/register", (FileRegisterRequest request) =>
        {
            if (string.IsNullOrEmpty(request.SessionId))
            {
                return Results.BadRequest("sessionId is required");
            }

            if (!fileService.IsSessionValid(request.SessionId))
            {
                return Results.BadRequest("Invalid session");
            }

            fileService.RegisterPaths(request.SessionId, request.Paths);
            return Results.Ok();
        });

        readers.MapPost("/check", async (FileCheckRequest request, string? sessionId) =>
        {
            var results = new Dictionary<string, FilePathInfo>(StringComparer.Ordinal);
            foreach (var path in request.Paths)
            {
                var (resolved, accessError) = await ResolveFileAccessAsync(path, sessionId, fileService);
                if (accessError is not null)
                {
                    results[path] = new FilePathInfo { Exists = false };
                    continue;
                }

                results[path] = FileService.GetFileInfo(resolved!);
            }

            return Results.Json(
                new FileCheckResponse { Results = results },
                AppJsonContext.Default.FileCheckResponse);
        });

        readers.MapGet("/navigation", async (string path, string? sessionId, bool includeDetectedRoots = true) =>
        {
            path = FileService.NormalizeRequestedPath(path);
            if (!FileService.ValidatePath(path, out var error)) return error!;
            if (!string.IsNullOrEmpty(sessionId) && !fileService.IsSessionValid(sessionId))
                return DocumentError(new FileDocumentException(404, "session_closed", "The file's session is no longer available."), sessionId, fileService);
            var cwd = await fileService.GetSessionWorkingDirectoryAsync(sessionId);
            try
            {
                var navigation = FileNavigationService.Describe(path, candidate =>
                    string.IsNullOrEmpty(sessionId) || fileService.IsPathAccessible(sessionId, candidate, cwd));
                navigation.WorkingDirectory = cwd;
                if (includeDetectedRoots && !string.IsNullOrEmpty(sessionId)) navigation.Roots = fileService.GetNavigationRoots(sessionId, cwd);
                return Results.Json(navigation, AppJsonContext.Default.FileNavigationResponse);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "access_denied", Message = "Access denied to this folder." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 403);
            }
            catch (IOException ex)
            { return DocumentError(ex, sessionId, fileService); }
        }).Produces<FileNavigationResponse>();

        readers.MapGet("/list", async (string path, string? sessionId, bool showHidden = false, bool showIgnored = true) =>
        {
            var (resolved, error) = await ResolveFileAccessAsync(path, sessionId, fileService);
            if (error is not null) return error;
            var fullPath = resolved!;
            var logicalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(FileService.NormalizeRequestedPath(path)));

            if (!Directory.Exists(fullPath))
            {
                return Results.NotFound("Directory not found");
            }

            try
            {
                var listing = await FileDirectoryService.ReadAsync(fullPath, logicalPath, showHidden, showIgnored, async candidate =>
                {
                    var (accessible, candidateError) = await ResolveFileAccessAsync(candidate, sessionId, fileService);
                    return candidateError is null ? accessible : null;
                });
                var entries = listing.Entries.Select(entry => new DirectoryEntry
                { Name = entry.Name, IsDirectory = entry.IsDirectory, Size = entry.Size, Modified = entry.Modified,
                    MimeType = entry.MimeType, IsHidden = entry.IsHidden, IsIgnored = entry.IsIgnored }).ToArray();

                if (!string.IsNullOrEmpty(sessionId)) fileService.RegisterPaths(sessionId, [logicalPath, fullPath]);

                return Results.Json(
                    new DirectoryListResponse { Path = logicalPath, Entries = entries, Visibility = listing.Visibility },
                    AppJsonContext.Default.DirectoryListResponse);
            }
            catch (UnauthorizedAccessException)
            {
                return Results.StatusCode(403);
            }
            catch (IOException ex)
            {
                return Results.Problem(ex.Message);
            }
        });

        readers.MapGet("/document", async (string path, string? sessionId, bool full = false, long offset = 0, CancellationToken ct = default) =>
        {
            var (resolved, error) = await ResolveFileAccessAsync(path, sessionId, fileService);
            if (error is not null) return error;
            try
            {
                var document = await documents.ReadAsync(resolved!, full, ct, offset);
                document.Path = path;
                if (sessionId is not null) { fileService.RegisterPath(sessionId, path); fileService.RegisterPath(sessionId, resolved!); }
                return Results.Json(document, AppJsonContext.Default.FileDocumentResponse);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return DocumentError(ex, sessionId, fileService); }
        }).Produces<FileDocumentResponse>().Produces<FileDocumentErrorResponse>(409);

        readers.MapPut("/save", async (FileSaveRequest request, string? sessionId, CancellationToken ct) =>
        {
            var (resolved, error) = await ResolveFileAccessAsync(request.Path, sessionId, fileService);
            if (error is not null) return error;
            try
            {
                var saved = await documents.SaveAsync(resolved!, request.Content, request.ExpectedVersion, ct);
                return Results.Json(saved, AppJsonContext.Default.FileSaveResponse);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return DocumentError(ex, sessionId, fileService); }
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(64 * 1024 * 1024))
            .Produces<FileSaveResponse>().Produces<FileDocumentErrorResponse>(409);

        readers.MapGet("/gallery", async (HttpContext context, string path, string? sessionId,
            bool showHidden = false, bool showIgnored = true, bool recursive = true) =>
        {
            var (resolved, error) = await ResolveFileAccessAsync(path, sessionId, fileService);
            if (error is not null) { await error.ExecuteAsync(context); return; }
            if (!Directory.Exists(resolved)) { context.Response.StatusCode = 404; return; }
            await FileGallery.StreamAsync(context, resolved!, showHidden, showIgnored, recursive);
        });

        readers.MapGet("/thumbnail", async (HttpContext context, string path, string? sessionId, bool tile = false) =>
        {
            var (resolved, error) = await ResolveFileAccessAsync(path, sessionId, fileService);
            if (error is not null) return error;
            try
            {
                var info = new FileInfo(resolved!);
                if (!info.Exists) return Results.NotFound();
                if (FileService.GetMimeType(info.Name) == "image/svg+xml")
                {
                    // Let the browser render vectors as images. Restrict direct navigation too.
                    if (info.Length > FileImagePreview.MaxEncodedBytes) return Results.StatusCode(415);
                    context.Response.Headers.CacheControl = "private, no-cache";
                    context.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; style-src 'unsafe-inline'; img-src data:";
                    context.Response.Headers.XContentTypeOptions = "nosniff";
                    return Results.File(info.FullName, "image/svg+xml", lastModified: info.LastWriteTimeUtc);
                }
                var width = tile ? FileImagePreview.TileSize : FileImagePreview.MaxWidth;
                var height = tile ? FileImagePreview.TileSize : FileImagePreview.MaxHeight;
                var preview = await FileImagePreview.GetAsync(info, context.RequestAborted, tile);
                if (preview is null) return Results.StatusCode(415);
                context.Response.Headers.CacheControl = "private, no-cache";
                return Results.File(preview.Value.Bytes, preview.Value.ContentType, lastModified: info.LastWriteTimeUtc,
                    entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue(
                        FormattableString.Invariant($"\"{info.Length:x}-{info.LastWriteTimeUtc.Ticks:x}-{width}x{height}\"")));
            }
            catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
            catch (IOException) { return Results.NotFound(); }
        });

        readers.MapGet("/view", async (HttpContext context, string path, string? sessionId) =>
        {
            return await ServeFileAsync(context, path, inline: true, sessionId, fileService);
        });

        readers.MapGet("/download", async (HttpContext context, string path, string? sessionId) =>
        {
            return await ServeFileAsync(context, path, inline: false, sessionId, fileService);
        });

        readers.MapGet("/resolve", async (string sessionId, string path, bool deep = false, CancellationToken ct = default) =>
        {
            if (string.IsNullOrEmpty(sessionId) || string.IsNullOrEmpty(path) || FileService.HasParentSegment(path))
            {
                return Results.Json(new FileResolveResponse { Exists = false }, AppJsonContext.Default.FileResolveResponse);
            }

            path = FileService.NormalizeRequestedPath(path);
            var session = await sessionManager.GetSessionFreshAsync(sessionId, ct);
            var cwd = session?.CurrentDirectory;
            if (string.IsNullOrEmpty(cwd) || !Directory.Exists(cwd))
            {
                return Results.Json(new FileResolveResponse { Exists = false }, AppJsonContext.Default.FileResolveResponse);
            }

            foreach (var tryPath in FileService.GetSlashVariants(path))
            {
                var exactPath = Path.GetFullPath(Path.Combine(cwd, tryPath));
                if (File.Exists(exactPath) || Directory.Exists(exactPath))
                {
                    var (accessiblePath, accessError) = await ResolveFileAccessAsync(exactPath, sessionId, fileService);
                    if (accessError is not null) continue;
                    fileService.RegisterPath(sessionId, exactPath);
                    return Results.Json(FileService.BuildResolveResponse(exactPath, accessiblePath), AppJsonContext.Default.FileResolveResponse);
                }
            }

            if (deep)
            {
                foreach (var tryPath in FileService.GetSlashVariants(path))
                {
                    var found = FileService.SearchTree(cwd, tryPath, maxDepth: 5);
                    if (found is not null)
                    {
                        var (accessiblePath, accessError) = await ResolveFileAccessAsync(found, sessionId, fileService);
                        if (accessError is not null) continue;
                        fileService.RegisterPath(sessionId, found);
                        return Results.Json(FileService.BuildResolveResponse(found, accessiblePath), AppJsonContext.Default.FileResolveResponse);
                    }
                }
            }

            return Results.Json(new FileResolveResponse { Exists = false }, AppJsonContext.Default.FileResolveResponse);
        });

        readers.MapGet("/tree", async (string path, string? sessionId, int depth, bool showHidden = false, bool showIgnored = true) =>
        {
            var (resolved, error) = await ResolveFileAccessAsync(path, sessionId, fileService);
            if (error is not null) return error;
            var fullPath = resolved!;
            var logicalPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(FileService.NormalizeRequestedPath(path)));
            if (!Directory.Exists(fullPath))
            {
                return Results.NotFound("Directory not found");
            }

            (FileTreeEntry[] Entries, FileVisibilitySummary Visibility, string? RepoRoot) listing;

            try
            {
                listing = await FileDirectoryService.ReadAsync(fullPath, logicalPath, showHidden, showIgnored, async candidate =>
                {
                    var (accessible, candidateError) = await ResolveFileAccessAsync(candidate, sessionId, fileService);
                    return candidateError is null ? accessible : null;
                });
                var repoRoot = listing.RepoRoot;
                var cachedStatus = repoRoot is not null && !string.IsNullOrEmpty(sessionId)
                    ? gitWatcher.GetCachedStatus(sessionId, repoRoot) : null;
                var gitStatusMap = cachedStatus is null ? null : GitFileStatusMapBuilder.Build(cachedStatus);
                foreach (var entry in listing.Entries)
                    if (gitStatusMap is not null && repoRoot is not null &&
                        gitStatusMap.TryGetValue(Path.GetRelativePath(repoRoot, Path.Combine(fullPath, entry.Name)).Replace(Path.DirectorySeparatorChar, '/'), out var badge))
                        entry.GitStatus = badge;
            }
            catch (UnauthorizedAccessException)
            {
                return Results.StatusCode(403);
            }

            var response = new FileTreeResponse
            {
                Path = logicalPath,
                Entries = listing.Entries,
                IsGitRepo = listing.Visibility.IsGitRepo,
                Visibility = listing.Visibility
            };
            if (!string.IsNullOrEmpty(sessionId)) fileService.RegisterPaths(sessionId, [logicalPath, fullPath]);

            return Results.Json(response, AppJsonContext.Default.FileTreeResponse);
        });

        readers.MapPost("/upload/init", async (FileUploadInitRequest request, string? sessionId) =>
        {
            var directory = FileService.NormalizeRequestedPath(request.Directory ?? string.Empty);
            var (resolvedDir, error) = await ResolveFileAccessAsync(directory, sessionId, fileService);
            if (error is not null) return error;
            if (!Directory.Exists(resolvedDir))
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "not_found", Message = "Target folder not found." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 404);
            }

            if (request.TotalSize < 0)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "invalid_request", Message = "Invalid file size." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            if (!FileUploadSessionStore.TrySanitizeFileName(request.FileName, out var fileName))
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "invalid_request", Message = $"Invalid file name: {request.FileName}" },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            var candidateTarget = Path.Combine(resolvedDir!, fileName);
            if (!FileService.IsWithinDirectory(candidateTarget, resolvedDir!))
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "invalid_request", Message = $"Invalid target path: {fileName}" },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            try
            {
                var session = uploadSessions.Create(resolvedDir!, fileName, request.TotalSize, sessionId);
                return Results.Json(
                    new FileUploadInitResponse
                    {
                        UploadId = session.UploadId,
                        ChunkSize = FileUploadSessionStore.DefaultChunkSize
                    },
                    AppJsonContext.Default.FileUploadInitResponse);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "upload_failed", Message = ex.Message },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }
        }).Produces<FileUploadInitResponse>();

        readers.MapPut("/upload/{uploadId}/chunk", async (HttpContext context, string uploadId, long offset, string? sessionId, CancellationToken ct) =>
        {
            DisableRequestBodyLimits(context);
            if (!uploadSessions.TryGet(uploadId, sessionId, out var session) || session is null)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "not_found", Message = "Upload session not found." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 404);
            }

            try
            {
                var bytesWritten = await uploadSessions.AppendChunkAsync(session, offset, context.Request.Body, ct);
                return Results.Json(
                    new FileUploadChunkResponse { UploadId = uploadId, BytesWritten = bytesWritten },
                    AppJsonContext.Default.FileUploadChunkResponse);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "offset_mismatch", Message = ex.Message },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 409);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "upload_failed", Message = ex.Message },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }
        }).Produces<FileUploadChunkResponse>();

        readers.MapPost("/upload/{uploadId}/complete", async (string uploadId, string? sessionId, CancellationToken ct) =>
        {
            if (!uploadSessions.TryGet(uploadId, sessionId, out var session) || session is null)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "not_found", Message = "Upload session not found." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 404);
            }

            try
            {
                var entry = await uploadSessions.CompleteAsync(session, ct);
                return Results.Json(entry, AppJsonContext.Default.UploadedFileEntry);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "upload_failed", Message = ex.Message },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }
        }).Produces<UploadedFileEntry>();

        readers.MapDelete("/upload/{uploadId}", async (string uploadId, string? sessionId) =>
        {
            await uploadSessions.AbortAsync(uploadId, sessionId);
            return Results.NoContent();
        });

        readers.MapPost("/upload", async (HttpContext context, string directory, string? sessionId, CancellationToken ct) =>
        {
            DisableRequestBodyLimits(context);

            directory = FileService.NormalizeRequestedPath(directory);
            var (resolvedDir, error) = await ResolveFileAccessAsync(directory, sessionId, fileService);
            if (error is not null) return error;
            if (!Directory.Exists(resolvedDir))
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "not_found", Message = "Target folder not found." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 404);
            }

            if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var mediaType)
                || !mediaType.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "invalid_request", Message = "Multipart form data is required." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            var boundary = HeaderUtilities.RemoveQuotes(mediaType.Boundary).Value;
            if (string.IsNullOrWhiteSpace(boundary))
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "invalid_request", Message = "Missing multipart boundary." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            var reader = new MultipartReader(boundary, context.Request.Body);
            var uploaded = new List<UploadedFileEntry>();
            var errors = new List<string>();
            var sawAnyFile = false;

            try
            {
                while (await reader.ReadNextSectionAsync(ct) is { } section)
                {
                    if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                        || !disposition.IsFileDisposition())
                    {
                        continue;
                    }

                    sawAnyFile = true;
                    var rawFileName = HeaderUtilities.RemoveQuotes(
                        disposition.FileNameStar.HasValue ? disposition.FileNameStar : disposition.FileName).Value;
                    if (!FileUploadSessionStore.TrySanitizeFileName(rawFileName, out var safeName))
                    {
                        errors.Add($"Invalid file name: {rawFileName}");
                        continue;
                    }

                    var targetPreview = Path.Combine(resolvedDir!, safeName);
                    if (!FileService.IsWithinDirectory(targetPreview, resolvedDir!))
                    {
                        errors.Add($"Invalid target path: {safeName}");
                        continue;
                    }

                    var tempPath = Path.Combine(resolvedDir!, $".tlbx-upload-{Guid.NewGuid():N}.part");
                    try
                    {
                        var written = await FileUploadSessionStore.StreamToTempFileAsync(section.Body, tempPath, ct);
                        var targetPath = FileUploadSessionStore.ResolveUniqueUploadPath(resolvedDir!, safeName);
                        File.Move(tempPath, targetPath);
                        uploaded.Add(new UploadedFileEntry
                        {
                            Name = Path.GetFileName(targetPath),
                            Path = targetPath,
                            Size = written
                        });
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        FileUploadSessionStore.TryDeleteFile(tempPath);
                        errors.Add($"{safeName}: {ex.Message}");
                    }
                    catch
                    {
                        FileUploadSessionStore.TryDeleteFile(tempPath);
                        throw;
                    }
                }
            }
            catch (InvalidDataException ex)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "invalid_request", Message = ex.Message },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            if (!sawAnyFile)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "invalid_request", Message = "No files were provided." },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            if (uploaded.Count == 0 && errors.Count > 0)
            {
                return Results.Json(
                    new FileDocumentErrorResponse { Code = "upload_failed", Message = errors[0] },
                    AppJsonContext.Default.FileDocumentErrorResponse,
                    statusCode: 400);
            }

            return Results.Json(
                new DirectoryUploadResponse
                {
                    Directory = resolvedDir!,
                    Uploaded = uploaded.ToArray(),
                    Errors = errors.ToArray()
                },
                AppJsonContext.Default.DirectoryUploadResponse);
        }).Produces<DirectoryUploadResponse>();
    }

    private static void DisableRequestBodyLimits(HttpContext context)
    {
        var bodySizeFeature = context.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySizeFeature is { IsReadOnly: false })
        {
            bodySizeFeature.MaxRequestBodySize = null;
        }
        var minDataRateFeature = context.Features.Get<IHttpMinRequestBodyDataRateFeature>();
        if (minDataRateFeature is not null)
        {
            minDataRateFeature.MinDataRate = null;
        }
    }

    private static async Task<(string? Path, IResult? Error)> ResolveFileAccessAsync(string path, string? sessionId, FileService files)
    {
        path = FileService.NormalizeRequestedPath(path);
        if (!FileService.ValidatePath(path, out var error)) return (null, error);
        var cwd = await files.GetSessionWorkingDirectoryAsync(sessionId);
        if (!string.IsNullOrEmpty(sessionId) && !files.IsSessionValid(sessionId))
            return (null, DocumentError(new FileDocumentException(404, "session_closed", "The file's session is no longer available."), sessionId, files));
        if (!string.IsNullOrEmpty(sessionId) && !files.IsPathAccessible(sessionId, path, cwd))
            return (null, DocumentError(new UnauthorizedAccessException(), sessionId, files));
        try
        {
            var resolved = FileDocumentService.ResolvePath(path);
            if (!string.IsNullOrEmpty(sessionId) && !files.IsPathAccessible(sessionId, resolved, cwd))
                return (null, DocumentError(new UnauthorizedAccessException(), sessionId, files));
            return (resolved, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return (null, DocumentError(ex, sessionId, files)); }
    }

    internal static IResult DocumentError(Exception exception, string? sessionId, FileService files)
    {
        var status = 500;
        var response = new FileDocumentErrorResponse { Code = "io_error", Message = "The file operation failed. Retry or keep a copy of your draft." };
        switch (exception)
        {
            case FileDocumentException document:
                status = document.StatusCode;
                response.Code = document.Code;
                response.Message = document.Message;
                response.CurrentVersion = document.CurrentVersion;
                response.RecoveryPath = document.RecoveryPath;
                if (sessionId is not null && document.RecoveryPath is not null) files.RegisterPath(sessionId, document.RecoveryPath);
                break;
            case FileNotFoundException or DirectoryNotFoundException:
                status = 404; response.Code = "deleted"; response.Message = "The file no longer exists. Your unsaved draft has not been written.";
                break;
            case UnauthorizedAccessException:
                status = 403; response.Code = "access_denied"; response.Message = "You do not have permission to write or read this file.";
                break;
            case ArgumentException:
                status = 400; response.Code = "invalid_path"; response.Message = "The supplied path or name is invalid.";
                break;
            case SessionCallerIdentityException:
                status = 403; response.Code = "session_identity"; response.Message = "The session owner could not be verified. No operation will be retried automatically.";
                break;
            case System.ComponentModel.Win32Exception native when native.NativeErrorCode == 5:
                status = 403; response.Code = "access_denied"; response.Message = "You do not have permission to modify this entry.";
                break;
            case IOException io when (io.HResult & 0xFFFF) is 32 or 33:
                status = 423; response.Code = "busy"; response.Message = "Another process is using the file. Retry when it is available.";
                break;
            case IOException io when (io.HResult & 0xFFFF) is 39 or 112:
                status = 507; response.Code = "disk_full"; response.Message = "There is not enough free space to save the file.";
                break;
        }
        return Results.Json(response, AppJsonContext.Default.FileDocumentErrorResponse, statusCode: status);
    }

    private static async Task<IResult> ServeFileAsync(
        HttpContext context,
        string path,
        bool inline,
        string? sessionId,
        FileService fileService)
    {
        var (resolved, error) = await ResolveFileAccessAsync(path, sessionId, fileService);
        if (error is not null) return error;
        var fullPath = resolved!;

        if (!File.Exists(fullPath))
        {
            return Results.NotFound("File not found");
        }

        try
        {
            return CreateFileResponse(context, fullPath, Path.GetFileName(path), inline);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.StatusCode(403);
        }
        catch (IOException ex)
        {
            return Results.Problem(ex.Message);
        }
    }

    internal static IResult CreateFileResponse(HttpContext context, string fullPath, string fileName, bool inline)
    {
        var mimeType = FileService.GetMimeType(fileName);
        if (inline && mimeType is "text/html" or "application/xhtml+xml" or "image/svg+xml"
            or "text/xml" or "application/xml")
        {
            // User files are documents, never trusted application pages. Sandboxing
            // blocks scripts and gives an embedded active document an opaque origin.
            context.Response.Headers.ContentSecurityPolicy = "sandbox";
            context.Response.Headers.XContentTypeOptions = "nosniff";
        }

        return Results.File(fullPath, mimeType,
            fileDownloadName: inline ? null : fileName, enableRangeProcessing: true);
    }

    private static IEnumerable<LauncherDirectoryEntry> GetLauncherRootEntries()
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsFileDrives.Enumerate()
                .Select(static drive => new LauncherDirectoryEntry
                {
                    Name = drive.Name,
                    FullPath = drive.RootDirectory.FullName,
                    IsRoot = true
                })
                .OrderBy(static entry => entry.FullPath, StringComparer.OrdinalIgnoreCase);
        }

        return new[]
        {
            new LauncherDirectoryEntry
            {
                Name = "/",
                FullPath = "/",
                IsRoot = true
            }
        };
    }

    private static bool TryNormalizeExistingDirectory(
        string path,
        out string fullPath,
        out IResult? errorResult)
    {
        fullPath = string.Empty;
        errorResult = null;

        path = FileService.NormalizeRequestedPath(Environment.ExpandEnvironmentVariables(path));
        if (string.IsNullOrWhiteSpace(path))
        {
            errorResult = Results.BadRequest("Path is required");
            return false;
        }

        try
        {
            fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            if (OperatingSystem.IsWindows())
            {
                var hierarchy = new List<(string Logical, string Physical)>();
                FileDocumentService.ResolveHierarchy(fullPath, hierarchy);
                fullPath = hierarchy[^1].Logical;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException or UnauthorizedAccessException)
        {
            errorResult = Results.BadRequest("Invalid path");
            return false;
        }

        if (!Directory.Exists(fullPath))
        {
            errorResult = Results.NotFound("Directory not found");
            return false;
        }

        return true;
    }

    internal static bool IsLauncherDirectoryWritable(string path)
    {
        try
        {
            var probePath = Path.Combine(path, $".tlbx-write-test-{Guid.NewGuid():N}.tmp");
            using (var stream = new FileStream(
                       probePath,
                       new FileStreamOptions
                       {
                           Mode = FileMode.CreateNew,
                           Access = FileAccess.Write,
                           Share = FileShare.None,
                           Options = FileOptions.DeleteOnClose
                       }))
            {
                stream.WriteByte(0);
            }

            if (File.Exists(probePath))
            {
                File.Delete(probePath);
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryValidateLauncherDirectoryName(
        string? name,
        out string normalizedName,
        out string error)
    {
        normalizedName = (name ?? string.Empty).Trim();
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(normalizedName))
        {
            error = "Folder name is required";
            return false;
        }

        if (normalizedName is "." or ".." ||
            Path.IsPathRooted(normalizedName) ||
            normalizedName.Contains(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal) ||
            normalizedName.Contains(Path.AltDirectorySeparatorChar.ToString(), StringComparison.Ordinal))
        {
            error = "Use a single folder name without path separators";
            return false;
        }

        if (normalizedName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            error = "Folder name contains invalid characters";
            return false;
        }

        return true;
    }

    internal static bool TryResolveCloneDirectoryName(string? repositoryUrl, out string directoryName)
    {
        directoryName = string.Empty;
        var trimmed = (repositoryUrl ?? string.Empty).Trim().TrimEnd('/', '\\');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return false;
        }

        string candidate;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            candidate = Path.GetFileName(uri.AbsolutePath.TrimEnd('/'));
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return false;
            }
        }
        else
        {
            var separatorIndex = Math.Max(
                trimmed.LastIndexOf('/', StringComparison.Ordinal),
                trimmed.LastIndexOf(':', StringComparison.Ordinal));
            candidate = separatorIndex >= 0 ? trimmed[(separatorIndex + 1)..] : trimmed;
        }

        if (candidate.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            candidate = candidate[..^4];
        }

        return TryValidateLauncherDirectoryName(candidate, out directoryName, out _);
    }
}
