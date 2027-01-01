using System.Buffers.Binary;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using Ai.Tlbx.Inference;
using Ai.Tlbx.Ade.Server.Services.Elevated;
using Ai.Tlbx.Ade.Server.Services.Sessions;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Voice;

public static class VoiceEndpoints
{
    internal static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(3) };
    public static void MapVoiceEndpoints(WebApplication app, SettingsService settingsService)
    {
        var settings = app.Services.GetService<AiProviderSettings>() ?? new AiProviderSettings(settingsService);
        var history = app.Services.GetService<VoiceHistoryStore>() ?? new VoiceHistoryStore(settingsService);
        var recordings = new RecordingStore(settingsService);
        var group = app.MapGroup("/api/ai");
        group.AddEndpointFilter(async (context, next) => RequestAccessContext.HasFullUserAccess(context.HttpContext)
            ? await next(context) : Results.StatusCode(StatusCodes.Status403Forbidden));
        group.MapGet("/settings", () => Json(settings.Status()));

        // ---- Voice Chat History (active & recent Gemini 4 Live / OpenAI GPT-Live sessions) ----
        group.MapGet("/voice/history", (int? limit) =>
            Results.Json(history.ListSessions(limit ?? 20), AppJsonContext.Default.VoiceHistoryListResponse));

        group.MapGet("/voice/history/{id}", (string id, int? limit, int? afterSeq) =>
        {
            var detail = history.GetSession(id, limit ?? 150, afterSeq ?? 0);
            return detail is null
                ? Results.NotFound()
                : Results.Json(detail, AppJsonContext.Default.VoiceHistoryDetailResponse);
        });
        group.MapPut("/providers/{provider}", async (string provider, HttpContext context) => {
            try {
                var body = await ReadJsonAsync(context);
                if (body.ContainsKey("vaultEntry")) {
                    var vaultEntry = body["vaultEntry"]?.GetValue<string>() ?? "";
                    var vaultField = body["vaultField"]?.GetValue<string>() ?? "";
                    settings.SetVaultReference(provider, vaultEntry, vaultField);
                    return Json(settings.Status());
                }
                if (!body.ContainsKey("apiKey")) return Results.BadRequest();
                settings.SetKey(provider, body["apiKey"]?.GetValue<string>());
                return Json(settings.Status());
            } catch (UnauthorizedAccessException) { return Results.StatusCode(StatusCodes.Status403Forbidden); }
              catch (KeyNotFoundException) { return Results.NotFound(); }
              catch (ArgumentException) { return Results.BadRequest(); }
        });
        group.MapPut("/settings", async (HttpContext context) => {
            try {
                var body = await ReadJsonAsync(context);
                var updated = false;
                if (body.ContainsKey("voiceProvider")) {
                    var voiceProvider = body["voiceProvider"]?.GetValue<string>() ?? "";
                    settings.VoiceProvider = voiceProvider;
                    updated = true;
                }
                if (body.ContainsKey("workerModel")) {
                    if (!Enum.TryParse<AiModel>(body["workerModel"]?.GetValue<string>(), out var model)
                        || !AiProviderSettings.WorkerModels.Contains(model)) return Results.BadRequest();
                    settings.WorkerModel = model;
                    updated = true;
                }
                return updated ? Json(settings.Status()) : Results.BadRequest();
            } catch (ArgumentException) { return Results.BadRequest(); }
        });
        group.MapPost("/transcribe", async (HttpContext context) => {
            var key = settings.GetKey("openai");
            if (key == null) return Results.Problem("Configure an OpenAI API key in AI & Voice settings.", statusCode: 409);
            using var pcm = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0) {
                if (pcm.Length + count > 8 * 1024 * 1024) return Results.StatusCode(413);
                pcm.Write(buffer, 0, count);
            }
            if (pcm.Length == 0 || pcm.Length % 2 != 0) return Results.BadRequest();
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("gpt-4o-mini-transcribe"), "model");
            var audio = new ByteArrayContent(Wave(pcm.GetBuffer().AsSpan(0, checked((int)pcm.Length))));
            audio.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(audio, "file", "dictation.wav");
            request.Content = form;
            using var response = await Http.SendAsync(request, context.RequestAborted);
            if (!response.IsSuccessStatusCode) return Results.Problem("Transcription failed. Check OpenAI key and model access.", statusCode: 502);
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(context.RequestAborted));
            return Json(new JsonObject { ["text"] = result?["text"]?.GetValue<string>() ?? "" });
        });

        // ---- Meeting Audio Recordings (Pixel Watch / Phone / Web) ----
        group.MapGet("/recordings", () =>
            Results.Json(new RecordingListResponse(recordings.List()), AppJsonContext.Default.RecordingListResponse));

        group.MapGet("/recordings/{id}", (string id) =>
        {
            try
            {
                var item = recordings.Get(id);
                return item is null
                    ? Results.NotFound()
                    : Results.Json(item, AppJsonContext.Default.RecordingEntry);
            }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        });

        group.MapPost("/recordings/upload/start", (RecordingUploadStartRequest request) =>
        {
            try
            {
                var started = recordings.StartUpload(request);
                return Results.Json(started, AppJsonContext.Default.RecordingUploadStartResponse);
            }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        });

        group.MapPost("/recordings/upload/{uploadId}/chunk", async (string uploadId, HttpContext context) =>
        {
            try
            {
                using var ms = new MemoryStream();
                var buf = new byte[32768];
                int read;
                while ((read = await context.Request.Body.ReadAsync(buf, context.RequestAborted)) > 0)
                {
                    if (ms.Length + read > RecordingStore.MaxChunkBytes)
                        return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
                    ms.Write(buf, 0, read);
                }
                var progress = recordings.AppendChunk(uploadId, ms.GetBuffer().AsSpan(0, checked((int)ms.Length)));
                return Results.Json(progress, AppJsonContext.Default.RecordingUploadChunkResponse);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
            catch (InvalidOperationException ex) { return Results.Problem(ex.Message, statusCode: StatusCodes.Status413PayloadTooLarge); }
        });

        group.MapPost("/recordings/upload/{uploadId}/complete", (string uploadId) =>
        {
            try
            {
                var saved = recordings.CompleteUpload(uploadId);
                return Results.Json(saved, AppJsonContext.Default.RecordingEntry);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        });

        group.MapGet("/recordings/{id}/audio", (string id) =>
        {
            try
            {
                var (stream, entry) = recordings.OpenAudio(id);
                return Results.File(stream, entry.ContentType, entry.FileName, enableRangeProcessing: true);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        });

        group.MapPost("/recordings/{id}/transcribe", async (string id, HttpContext context) =>
        {
            var key = settings.GetKey("openai");
            if (key == null)
                return Results.Problem("Configure an OpenAI API key in AI & Voice settings.", statusCode: StatusCodes.Status409Conflict);

            Stream audioStream;
            RecordingEntry entry;
            try
            {
                (audioStream, entry) = recordings.OpenAudio(id);
            }
            catch (KeyNotFoundException) { return Results.NotFound(); }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }

            recordings.UpdateTranscript(entry.Id, "transcribing", transcript: null, error: null);
            try
            {
                await using (audioStream)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/transcriptions");
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
                    using var form = new MultipartFormDataContent();
                    form.Add(new StringContent("gpt-4o-mini-transcribe"), "model");
                    using var content = new StreamContent(audioStream);
                    content.Headers.ContentType = new MediaTypeHeaderValue(entry.ContentType);
                    form.Add(content, "file", entry.FileName);
                    request.Content = form;

                    using var response = await Http.SendAsync(request, context.RequestAborted);
                    if (!response.IsSuccessStatusCode)
                    {
                        recordings.UpdateTranscript(
                            entry.Id,
                            "error",
                            transcript: null,
                            error: string.Create(CultureInfo.InvariantCulture, $"HTTP {(int)response.StatusCode}"));
                        return Results.Problem("Transcription failed. Check OpenAI key and model access.", statusCode: StatusCodes.Status502BadGateway);
                    }
                    var body = await response.Content.ReadAsStringAsync(context.RequestAborted);
                    var text = JsonNode.Parse(body)?["text"]?.GetValue<string>()?.Trim() ?? "";
                    var updated = recordings.UpdateTranscript(entry.Id, "done", transcript: text, error: null);
                    return Results.Json(updated, AppJsonContext.Default.RecordingEntry);
                }
            }
            catch (OperationCanceledException)
            {
                recordings.UpdateTranscript(entry.Id, "none", transcript: null, error: null);
                throw;
            }
            catch (Exception ex)
            {
                recordings.UpdateTranscript(entry.Id, "error", transcript: null, error: ex.GetType().Name);
                return Results.Problem("Transcription failed.", statusCode: StatusCodes.Status502BadGateway);
            }
        });

        group.MapDelete("/recordings/{id}", (string id) =>
        {
            try
            {
                return recordings.Delete(id) ? Results.NoContent() : Results.NotFound();
            }
            catch (ArgumentException ex) { return Results.BadRequest(ex.Message); }
        });
    }

    internal static async Task HandleVoiceAsync(HttpContext context, SettingsService settingsService)
    {
            var settings = context.RequestServices.GetService<AiProviderSettings>() ?? new AiProviderSettings(settingsService);
            var history = context.RequestServices.GetService<VoiceHistoryStore>() ?? new VoiceHistoryStore(settingsService);
            if (!RequestAccessContext.HasFullUserAccess(context)) { context.Response.StatusCode = 403; return; }
            if (!context.WebSockets.IsWebSocketRequest) { context.Response.StatusCode = 400; return; }

            if (settings.VoiceProvider == AiProviderSettings.VoiceProviderGoogle)
            {
                if (settings.GetKey("google") == null) { context.Response.StatusCode = 409; return; }
                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                DirectVoiceToolContext? toolContext = null;
                var sessionManager = context.RequestServices.GetService<TtyHostSessionManager>();
                var supervisor = context.RequestServices.GetService<SessionSupervisorService>();
                var acpRuntime = context.RequestServices.GetService<SessionAppServerControlRuntimeService>();
                var profileService = context.RequestServices.GetService<AiCliProfileService>();
                var elevated = context.RequestServices.GetService<ElevatedExecutionService>();
                var connectV3 = context.RequestServices.GetService<Connect.ConnectV3Service>();
                var historyService = context.RequestServices.GetService<HistoryService>();
                var conversationIndex = context.RequestServices.GetService<ConversationIndexService>();
                var installations = context.RequestServices.GetService<AgentControllerInstallationService>();
                var queueService = context.RequestServices.GetService<ManagerBarQueueService>();
                var policyService = context.RequestServices.GetService<Policy.EffectivePolicyService>();
                if (sessionManager is not null && supervisor is not null && acpRuntime is not null && profileService is not null)
                {
                    toolContext = new DirectVoiceToolContext(
                        sessionManager,
                        supervisor,
                        acpRuntime,
                        profileService,
                        elevated,
                        NotifySelectSession: _ => { },
                        RequestConfirmationAsync: (_, _, _, _) => Task.FromResult(false),
                        Cancellation: context.RequestAborted,
                        ConnectV3: connectV3,
                        HistoryService: historyService,
                        ConversationIndex: conversationIndex,
                        Installations: installations,
                        SettingsService: settingsService,
                        QueueService: queueService,
                        AiSettings: settings,
                        Policy: policyService);
                }
                using var googleSession = new GoogleVoiceSession(socket, settings, toolContext, history);
                await googleSession.RunAsync(context.RequestAborted);
                return;
            }

            if (settings.GetKey("openai") == null || settings.GetKey(AiProviderSettings.ProviderFor(settings.WorkerModel)) == null) {
                context.Response.StatusCode = 409; return;
            }
            using var openAiSocket = await context.WebSockets.AcceptWebSocketAsync();
            using var session = new VoiceOrchestrationSession(openAiSocket, settings, history);
            await session.RunAsync(context.RequestAborted);
    }

    private static IResult Json(JsonObject value) => Results.Text(value.ToJsonString(), "application/json");
    private static async Task<JsonObject> ReadJsonAsync(HttpContext context)
    {
        using var data = new MemoryStream();
        var buffer = new byte[4096];
        int count;
        while ((count = await context.Request.Body.ReadAsync(buffer, context.RequestAborted)) > 0) {
            if (data.Length + count > 16384) throw new BadHttpRequestException("AI settings too large.", 413);
            data.Write(buffer, 0, count);
        }
        return JsonNode.Parse(data.GetBuffer().AsSpan(0, checked((int)data.Length))) as JsonObject ?? throw new BadHttpRequestException("Invalid AI settings.");
    }

    internal static byte[] Wave(ReadOnlySpan<byte> pcm)
    {
        var wav = new byte[44 + pcm.Length];
        "RIFF"u8.CopyTo(wav); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), wav.Length - 8);
        "WAVEfmt "u8.CopyTo(wav.AsSpan(8)); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1); BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), 24000); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), 48000);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), 2); BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36)); BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), pcm.Length);
        pcm.CopyTo(wav.AsSpan(44)); return wav;
    }
}
