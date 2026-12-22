using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Services.Secrets;
using Ai.Tlbx.Ade.Server.Settings;

namespace Ai.Tlbx.Ade.Server.Services.Elevated;

public sealed class ElevatedAccessException : Exception
{
    public string ErrorCode { get; }

    public ElevatedAccessException(string errorCode, string message) : base(message)
    {
        ErrorCode = errorCode;
    }
}

public sealed class ElevatedExecutionService
{
    private const int DefaultTimeoutSeconds = 60;
    private const int MinTimeoutSeconds = 5;
    private const int MaxTimeoutSeconds = 600;
    private const int DefaultApprovalTimeoutSeconds = 300;
    private const int MinApprovalTimeoutSeconds = 15;
    private const int MaxApprovalTimeoutSeconds = 900;
    private const int MaxScriptBytes = 512 * 1024;
    private const int MaxOutputBytes = 128 * 1024;
    private const int MaxPurposeChars = 500;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly SettingsService _settingsService;
    private readonly Func<bool> _isElevatedHostProbe;
    private readonly Func<string> _privilegeLabelProbe;
    private readonly Func<ProcessStartInfo, CancellationToken, Task<ProcessRunOutcome>> _processRunner;
    private readonly ISudoElevation _sudo;
    private readonly ConcurrentDictionary<string, PendingElevatedRequest> _requests = new(StringComparer.Ordinal);
    private readonly object _auditLock = new();

    public event Action<ElevatedStateMessage>? OnStateChanged;

    public ElevatedExecutionService(SettingsService settingsService)
        : this(settingsService, DetectIsElevatedHost, DetectPrivilegeLabel, RunProcessCoreAsync, SudoElevation.Detect())
    {
    }

    internal ElevatedExecutionService(
        SettingsService settingsService,
        Func<bool> isElevatedHostProbe,
        Func<string> privilegeLabelProbe,
        Func<ProcessStartInfo, CancellationToken, Task<ProcessRunOutcome>>? processRunner = null,
        ISudoElevation? sudo = null)
    {
        _settingsService = settingsService;
        _isElevatedHostProbe = isElevatedHostProbe;
        _privilegeLabelProbe = privilegeLabelProbe;
        _processRunner = processRunner ?? RunProcessCoreAsync;
        _sudo = sudo ?? new SudoElevation(null);
    }

    internal sealed record ProcessRunOutcome(int ExitCode, string Stdout, string Stderr, bool OutputTruncated);

    private sealed class PendingElevatedRequest
    {
        public required ElevatedRequestItem Item { get; init; }
        public required string[] CommandArgs { get; init; }
        public string? SnapshotFilePath { get; init; }
        public string? ScriptContent { get; init; }
        public string? ScriptLanguage { get; init; }
        public TaskCompletionSource<UserDecision> DecisionTcs { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource ExecutionCts { get; } = new();
        public int KilledFlag;
    }

    private sealed record UserDecision(bool Approved, string? DenialReason, string? SudoPassword = null);

    public bool IsGlobalEnabled => _settingsService.Load().AllowElevatedExecution;
    public bool IsElevatedHost => _isElevatedHostProbe();
    public bool UsesSudo => !IsElevatedHost && _sudo.IsAvailable;
    public string HostPrivilegeLabel => UsesSudo ? "root via sudo" : _privilegeLabelProbe();
    private string? StoredSudoPassword => _settingsService.SecretStorage.GetSecret(SecretKeys.SudoPassword);
    public static string CurrentPlatform =>
        OperatingSystem.IsWindows() ? "windows" :
        OperatingSystem.IsMacOS() ? "macos" : "linux";

    public void NotifyGlobalSettingChanged()
    {
        if (!IsGlobalEnabled)
        {
            foreach (var pair in _requests)
            {
                pair.Value.DecisionTcs.TrySetResult(new UserDecision(false, "Elevated execution was disabled in tlbx settings."));
                TryCancel(pair.Value.ExecutionCts);
            }
        }

        EmitState(new ElevatedStateMessage
        {
            GlobalEnabled = IsGlobalEnabled,
            IsElevatedHost = IsElevatedHost,
        });
    }

    public ElevatedStatusResponse GetStatus()
    {
        var enabled = IsGlobalEnabled;
        var elevated = IsElevatedHost;
        var sudo = UsesSudo;
        string? unavailableReason = null;
        if (!elevated && !sudo)
        {
            unavailableReason = OperatingSystem.IsWindows()
                ? "tlbx is running in user mode. Install/run tlbx as a Windows service to enable human-approved elevated execution."
                : "tlbx is running without root privileges and sudo is not installed on this machine.";
        }
        else if (!enabled)
        {
            unavailableReason = "Disabled by default. Enable 'Allow human-approved elevated/sudo execution (MCP)' in tlbx Settings -> Security on this machine.";
        }

        return new ElevatedStatusResponse
        {
            GlobalEnabled = enabled,
            IsElevatedHost = elevated,
            Available = unavailableReason is null,
            UsesSudo = sudo,
            SudoPasswordStored = sudo && StoredSudoPassword is not null,
            HostPrivilegeLabel = HostPrivilegeLabel,
            Platform = CurrentPlatform,
            UnavailableReason = unavailableReason,
            ActiveRequests = GetActiveItems(),
        };
    }

    public ElevatedSnapshotMessage GetSnapshot() => new()
    {
        GlobalEnabled = IsGlobalEnabled,
        IsElevatedHost = IsElevatedHost,
        Items = GetActiveItems(),
    };

    private List<ElevatedRequestItem> GetActiveItems() =>
        _requests.Values
            .Select(r => CloneItem(r.Item))
            .OrderBy(static i => i.CreatedAt)
            .ToList();

    public ElevatedScriptResponse? GetScriptSnapshot(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !_requests.TryGetValue(requestId.Trim(), out var pending))
        {
            return null;
        }

        if (!pending.Item.HasScript || pending.ScriptContent is null)
        {
            return null;
        }

        return new ElevatedScriptResponse
        {
            RequestId = pending.Item.RequestId,
            FileName = pending.Item.ScriptFileName ?? "script",
            Sha256 = pending.Item.ScriptSha256 ?? "",
            Content = pending.ScriptContent,
            LineCount = pending.Item.ScriptLineCount,
            ByteLength = pending.Item.ScriptByteLength,
            Language = pending.ScriptLanguage ?? "text",
        };
    }

    public async Task<ElevatedRequestItem> ApproveAsync(string requestId, ElevatedApprovalRequest? approval, CancellationToken ct)
    {
        EnsureEnabledAndElevated();
        var pending = GetRequiredRequest(requestId);
        if (!string.Equals(pending.Item.State, "pending", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("This elevated request is no longer awaiting approval.");
        }

        var password = UsesSudo ? await ResolveSudoPasswordAsync(approval, ct).ConfigureAwait(false) : null;
        if (!pending.DecisionTcs.TrySetResult(new UserDecision(true, null, password)))
        {
            throw new InvalidOperationException("This elevated request has already been decided.");
        }

        return CloneItem(pending.Item);
    }

    public async Task StoreSudoPasswordAsync(string? password, CancellationToken ct)
    {
        if (!UsesSudo)
        {
            throw new InvalidOperationException("This machine does not use sudo for elevated execution.");
        }

        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("A sudo password is required.", nameof(password));
        }

        await ResolveSudoPasswordAsync(new ElevatedApprovalRequest { SudoPassword = password, RememberSudoPassword = true }, ct).ConfigureAwait(false);
    }

    public void DeleteSudoPassword()
    {
        _settingsService.SecretStorage.DeleteSecret(SecretKeys.SudoPassword);
        EmitPendingItems();
    }

    private async Task<string?> ResolveSudoPasswordAsync(ElevatedApprovalRequest? approval, CancellationToken ct)
    {
        var entered = string.IsNullOrEmpty(approval?.SudoPassword) ? null : approval.SudoPassword;
        if (entered?.AsSpan().ContainsAny('\n', '\r', '\0') == true)
        {
            throw new ArgumentException("The sudo password must be a single line.");
        }

        var password = entered ?? StoredSudoPassword;
        string? rejection;
        try
        {
            rejection = await _sudo.VerifyAsync(password, ct).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new ElevatedAccessException("TLBX_ELEVATED_SUDO_TIMEOUT", ex.Message);
        }

        if (rejection is not null)
        {
            if (password is null)
            {
                throw new ElevatedAccessException("TLBX_ELEVATED_SUDO_PASSWORD_REQUIRED", "Enter the sudo password of the user tlbx runs as.");
            }

            // Retrying a stale stored password on every request could lock the account.
            if (entered is null) DeleteSudoPassword();
            throw new ElevatedAccessException("TLBX_ELEVATED_SUDO_REJECTED", rejection);
        }

        if (entered is not null && approval!.RememberSudoPassword)
        {
            _settingsService.SecretStorage.SetSecret(SecretKeys.SudoPassword, entered);
            EmitPendingItems();
        }

        return password;
    }

    private void EmitPendingItems()
    {
        foreach (var pending in _requests.Values)
        {
            EmitItemState(pending.Item);
        }
    }

    public ElevatedRequestItem Deny(string requestId, string? reason)
    {
        var pending = GetRequiredRequest(requestId);
        var cleanReason = string.IsNullOrWhiteSpace(reason) ? "Denied by user." : reason.Trim();
        pending.DecisionTcs.TrySetResult(new UserDecision(false, cleanReason));
        return CloneItem(pending.Item);
    }

    public ElevatedRequestItem Kill(string requestId)
    {
        var pending = GetRequiredRequest(requestId);
        Interlocked.Exchange(ref pending.KilledFlag, 1);
        pending.DecisionTcs.TrySetResult(new UserDecision(false, "Killed by user."));
        TryCancel(pending.ExecutionCts);
        return CloneItem(pending.Item);
    }

    public async Task<ElevatedRunResponse> RequestAndExecuteAsync(
        ElevatedRunRequest request,
        string sessionId,
        string? sessionLabel,
        CancellationToken ct)
    {
        EnsureEnabledAndElevated();

        var purpose = (request.Purpose ?? string.Empty).Trim();
        if (purpose.Length == 0)
        {
            throw new ArgumentException("A non-empty 'purpose' explaining why elevated execution is needed is required.", nameof(request));
        }
        if (purpose.Length > MaxPurposeChars)
        {
            purpose = purpose[..MaxPurposeChars];
        }

        var hasScriptPath = !string.IsNullOrWhiteSpace(request.ScriptPath);
        var hasScriptContent = !string.IsNullOrWhiteSpace(request.ScriptContent);
        var hasExecutable = !string.IsNullOrWhiteSpace(request.Executable);

        if ((hasScriptPath ? 1 : 0) + (hasScriptContent ? 1 : 0) + (hasExecutable ? 1 : 0) == 0)
        {
            throw new ArgumentException("Specify either 'executable' (with optional 'args') or 'scriptPath' / 'scriptContent'.", nameof(request));
        }

        if (hasScriptPath && hasScriptContent)
        {
            throw new ArgumentException("Specify either 'scriptPath' or 'scriptContent', not both.", nameof(request));
        }

        var timeoutSeconds = Math.Clamp(request.TimeoutSeconds ?? DefaultTimeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds);
        var approvalTimeoutSeconds = Math.Clamp(request.ApprovalTimeoutSeconds ?? DefaultApprovalTimeoutSeconds, MinApprovalTimeoutSeconds, MaxApprovalTimeoutSeconds);
        var workingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory) ? null : request.WorkingDirectory.Trim();
        if (workingDirectory is not null && !Directory.Exists(workingDirectory))
        {
            throw new ArgumentException($"Working directory does not exist: '{workingDirectory}'.", nameof(request));
        }

        var requestId = Guid.NewGuid().ToString("N")[..12];
        string? snapshotPath = null;
        string? scriptContent = null;
        string? scriptFileName = null;
        string? scriptSha256 = null;
        string? scriptLanguage = null;
        var scriptLineCount = 0;
        var scriptByteLength = 0;
        string displayExecutable;
        string[] displayArgs;
        string runnerExecutable;
        string[] runnerArgs;
        SudoCommand? sudoCommand = null;
        var usesSudo = UsesSudo;

        try
        {
            var snapshotDir = Path.Combine(_settingsService.SettingsDirectory, "elevated-snapshots");
            Directory.CreateDirectory(snapshotDir);

            if (hasScriptPath || hasScriptContent)
            {
                byte[] scriptBytes;
                if (hasScriptPath)
                {
                    var sourcePath = Path.GetFullPath(request.ScriptPath!.Trim());
                    if (!File.Exists(sourcePath))
                    {
                        throw new ArgumentException($"Script file not found: '{sourcePath}'.", nameof(request));
                    }

                    var info = new FileInfo(sourcePath);
                    if (info.Length > MaxScriptBytes)
                    {
                        throw new ArgumentException(
                            string.Create(CultureInfo.InvariantCulture, $"Script exceeds maximum size of {MaxScriptBytes / 1024} KB."),
                            nameof(request));
                    }

                    scriptBytes = await File.ReadAllBytesAsync(sourcePath, ct).ConfigureAwait(false);
                    scriptFileName = Path.GetFileName(sourcePath);
                }
                else
                {
                    scriptBytes = Utf8NoBom.GetBytes(request.ScriptContent!);
                    if (scriptBytes.Length > MaxScriptBytes)
                    {
                        throw new ArgumentException(
                            string.Create(CultureInfo.InvariantCulture, $"Script exceeds maximum size of {MaxScriptBytes / 1024} KB."),
                            nameof(request));
                    }

                    scriptFileName = DefaultScriptFileName(request.Interpreter);
                }

                scriptByteLength = scriptBytes.Length;
                scriptSha256 = Convert.ToHexString(SHA256.HashData(scriptBytes)).ToLowerInvariant();
                scriptContent = Encoding.UTF8.GetString(scriptBytes);
                scriptLineCount = CountLines(scriptContent);
                scriptLanguage = InferLanguage(scriptFileName, request.Interpreter);

                var safeExt = NormalizeSnapshotExtension(Path.GetExtension(scriptFileName), request.Interpreter);
                if (!usesSudo)
                {
                    snapshotPath = Path.Combine(snapshotDir, requestId + safeExt);
                    await File.WriteAllBytesAsync(snapshotPath, scriptBytes, ct).ConfigureAwait(false);
                }

                (runnerExecutable, runnerArgs) = BuildScriptInvocation(request.Interpreter, snapshotPath ?? scriptFileName, safeExt);
                displayExecutable = runnerExecutable;
                displayArgs = runnerArgs;
                if (usesSudo)
                {
                    sudoCommand = new SudoCommand(runnerExecutable, runnerArgs[..^1], scriptBytes, safeExt, workingDirectory);
                }
                else if (workingDirectory is not null)
                {
                    var cwdWrapperExt = OperatingSystem.IsWindows() ? ".ps1" : ".sh";
                    var cwdWrapperPath = Path.Combine(snapshotDir, requestId + "-cwd" + cwdWrapperExt);
                    var cwdWrapperContent = BuildCommandWrapperScript(runnerExecutable, runnerArgs, workingDirectory);
                    await File.WriteAllBytesAsync(cwdWrapperPath, Utf8NoBom.GetBytes(cwdWrapperContent), ct).ConfigureAwait(false);
                    (runnerExecutable, runnerArgs) = BuildScriptInvocation(
                        OperatingSystem.IsWindows() ? "pwsh" : "sh",
                        cwdWrapperPath,
                        cwdWrapperExt);
                }
            }
            else
            {
                displayExecutable = request.Executable!.Trim();
                displayArgs = request.Args ?? [];
                var wrapperScript = BuildCommandWrapperScript(displayExecutable, displayArgs, workingDirectory);
                var wrapperBytes = Utf8NoBom.GetBytes(wrapperScript);
                scriptSha256 = Convert.ToHexString(SHA256.HashData(wrapperBytes)).ToLowerInvariant();
                var safeExt = OperatingSystem.IsWindows() ? ".ps1" : ".sh";
                if (!usesSudo)
                {
                    snapshotPath = Path.Combine(snapshotDir, requestId + safeExt);
                    await File.WriteAllBytesAsync(snapshotPath, wrapperBytes, ct).ConfigureAwait(false);
                }

                (runnerExecutable, runnerArgs) = BuildScriptInvocation(
                    OperatingSystem.IsWindows() ? "pwsh" : "sh",
                    snapshotPath ?? string.Empty,
                    safeExt);
                if (usesSudo)
                {
                    sudoCommand = new SudoCommand(runnerExecutable, runnerArgs[..^1], wrapperBytes, safeExt, null);
                }
            }

            var item = new ElevatedRequestItem
            {
                RequestId = requestId,
                SessionId = sessionId,
                SessionLabel = string.IsNullOrWhiteSpace(sessionLabel) ? sessionId : sessionLabel,
                Purpose = purpose,
                State = "pending",
                HostPrivilegeLabel = HostPrivilegeLabel,
                Platform = CurrentPlatform,
                Executable = displayExecutable,
                Args = displayArgs,
                WorkingDirectory = workingDirectory,
                HasScript = hasScriptPath || hasScriptContent,
                ScriptFileName = scriptFileName,
                ScriptSha256 = scriptSha256,
                ScriptLineCount = scriptLineCount,
                ScriptByteLength = scriptByteLength,
                TimeoutSeconds = timeoutSeconds,
                CreatedAt = DateTimeOffset.UtcNow,
            };

            var pending = new PendingElevatedRequest
            {
                Item = item,
                CommandArgs = runnerArgs,
                SnapshotFilePath = snapshotPath,
                ScriptContent = scriptContent,
                ScriptLanguage = scriptLanguage,
            };

            _requests[requestId] = pending;
            EmitItemState(item);

            UserDecision decision;
            using (var approvalCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                approvalCts.CancelAfter(TimeSpan.FromSeconds(approvalTimeoutSeconds));
                try
                {
                    decision = await pending.DecisionTcs.Task.WaitAsync(approvalCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    var resp = new ElevatedRunResponse
                    {
                        RequestId = requestId,
                        Status = "approval_timed_out",
                        DenialReason = "Approval request timed out waiting for user confirmation.",
                        ScriptSha256 = scriptSha256,
                        HostLabel = HostPrivilegeLabel,
                    };
                    WriteAudit(item, resp);
                    return resp;
                }
            }

            if (!decision.Approved)
            {
                var wasKilled = Volatile.Read(ref pending.KilledFlag) != 0;
                var resp = new ElevatedRunResponse
                {
                    RequestId = requestId,
                    Status = wasKilled ? "killed" : "denied",
                    DenialReason = decision.DenialReason,
                    ScriptSha256 = scriptSha256,
                    HostLabel = HostPrivilegeLabel,
                };
                WriteAudit(item, resp);
                return resp;
            }

            // Re-verify opt-in right before spawning elevated process.
            EnsureEnabledAndElevated();

            // Re-verify snapshot integrity before execution (TOCTOU guard).
            if (snapshotPath is not null && scriptSha256 is not null)
            {
                var verifyBytes = await File.ReadAllBytesAsync(snapshotPath, ct).ConfigureAwait(false);
                var verifyHash = Convert.ToHexString(SHA256.HashData(verifyBytes)).ToLowerInvariant();
                if (!string.Equals(verifyHash, scriptSha256, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Script snapshot integrity check failed before execution.");
                }
            }

            item.State = "running";
            item.StartedAt = DateTimeOffset.UtcNow;
            EmitItemState(item);

            var psi = new ProcessStartInfo
            {
                FileName = runnerExecutable,
                WorkingDirectory = snapshotDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            foreach (var arg in runnerArgs)
            {
                psi.ArgumentList.Add(arg);
            }

            var sw = Stopwatch.StartNew();
            using var execCts = CancellationTokenSource.CreateLinkedTokenSource(ct, pending.ExecutionCts.Token);
            execCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

            try
            {
                var outcome = sudoCommand is null
                    ? await _processRunner(psi, execCts.Token).ConfigureAwait(false)
                    : await _sudo.RunAsync(decision.SudoPassword, sudoCommand, execCts.Token).ConfigureAwait(false);
                sw.Stop();
                var resp = new ElevatedRunResponse
                {
                    RequestId = requestId,
                    Status = "completed",
                    ExitCode = outcome.ExitCode,
                    Stdout = outcome.Stdout,
                    Stderr = outcome.Stderr,
                    OutputTruncated = outcome.OutputTruncated,
                    DurationMs = sw.ElapsedMilliseconds,
                    ScriptSha256 = scriptSha256,
                    HostLabel = HostPrivilegeLabel,
                };
                WriteAudit(item, resp);
                return resp;
            }
            catch (OperationCanceledException) when (Volatile.Read(ref pending.KilledFlag) != 0)
            {
                sw.Stop();
                var resp = new ElevatedRunResponse
                {
                    RequestId = requestId,
                    Status = "killed",
                    DenialReason = "Killed by user.",
                    DurationMs = sw.ElapsedMilliseconds,
                    ScriptSha256 = scriptSha256,
                    HostLabel = HostPrivilegeLabel,
                };
                WriteAudit(item, resp);
                return resp;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                sw.Stop();
                var resp = new ElevatedRunResponse
                {
                    RequestId = requestId,
                    Status = "timed_out",
                    Error = string.Create(CultureInfo.InvariantCulture, $"Elevated command timed out after {timeoutSeconds}s."),
                    DurationMs = sw.ElapsedMilliseconds,
                    ScriptSha256 = scriptSha256,
                    HostLabel = HostPrivilegeLabel,
                };
                WriteAudit(item, resp);
                return resp;
            }
            catch (Exception ex)
            {
                sw.Stop();
                var resp = new ElevatedRunResponse
                {
                    RequestId = requestId,
                    Status = "failed",
                    Error = ex.Message,
                    DurationMs = sw.ElapsedMilliseconds,
                    ScriptSha256 = scriptSha256,
                    HostLabel = HostPrivilegeLabel,
                };
                WriteAudit(item, resp);
                return resp;
            }
        }
        finally
        {
            if (_requests.TryRemove(requestId, out var removed))
            {
                removed.ExecutionCts.Dispose();
                EmitState(new ElevatedStateMessage
                {
                    GlobalEnabled = IsGlobalEnabled,
                    IsElevatedHost = IsElevatedHost,
                    RequestId = requestId,
                    Removed = true,
                });
            }

            if (snapshotPath is not null)
            {
                TryDeleteSnapshotFile(snapshotPath);
                var cwdExt = OperatingSystem.IsWindows() ? ".ps1" : ".sh";
                TryDeleteSnapshotFile(Path.Combine(_settingsService.SettingsDirectory, "elevated-snapshots", requestId + "-cwd" + cwdExt));
            }
        }
    }

    private void EnsureEnabledAndElevated()
    {
        if (!IsElevatedHost && !UsesSudo)
        {
            throw new ElevatedAccessException(
                "TLBX_ELEVATED_HOST_NOT_PRIVILEGED",
                OperatingSystem.IsWindows()
                    ? "tlbx is running in user mode (not as a Windows service) and cannot run elevated commands."
                    : "tlbx is running without root privileges and sudo is not installed on this machine.");
        }

        if (!IsGlobalEnabled)
        {
            throw new ElevatedAccessException(
                "TLBX_ELEVATED_DISABLED",
                "Elevated execution is disabled on this machine. Enable 'Allow human-approved elevated/sudo execution (MCP)' in tlbx Settings -> Security.");
        }
    }

    private PendingElevatedRequest GetRequiredRequest(string requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !_requests.TryGetValue(requestId.Trim(), out var pending))
        {
            throw new KeyNotFoundException($"Elevated request '{requestId}' was not found or has already completed.");
        }
        return pending;
    }

    private void EmitItemState(ElevatedRequestItem item) => EmitState(new ElevatedStateMessage
    {
        GlobalEnabled = IsGlobalEnabled,
        IsElevatedHost = IsElevatedHost,
        RequestId = item.RequestId,
        Item = CloneItem(item),
    });

    private void EmitState(ElevatedStateMessage msg)
    {
        try
        {
            OnStateChanged?.Invoke(msg);
        }
        catch
        {
        }
    }

    private void WriteAudit(ElevatedRequestItem item, ElevatedRunResponse response)
    {
        try
        {
            var entry = new ElevatedAuditEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                RequestId = item.RequestId,
                SessionId = item.SessionId,
                Purpose = item.Purpose,
                Executable = item.Executable,
                Args = item.Args,
                WorkingDirectory = item.WorkingDirectory,
                ScriptFileName = item.ScriptFileName,
                ScriptSha256 = item.ScriptSha256,
                Status = response.Status,
                ExitCode = response.ExitCode,
                DurationMs = response.DurationMs,
                DenialReason = response.DenialReason,
            };
            var line = JsonSerializer.Serialize(entry, AppJsonContext.Default.ElevatedAuditEntry) + "\n";
            var path = Path.Combine(_settingsService.SettingsDirectory, "elevated-audit.jsonl");
            lock (_auditLock)
            {
                File.AppendAllText(path, line, Utf8NoBom);
            }
        }
        catch (Exception ex)
        {
            Log.Verbose(() => $"[Elevated] Failed to write audit log: {ex.Message}");
        }
    }

    private static async Task<ProcessRunOutcome> RunProcessCoreAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start process '{psi.FileName}'.");
        try
        {
            process.StandardInput.Close();
        }
        catch
        {
        }

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        });

        var stdoutTask = ReadBoundedAsync(process.StandardOutput, ct);
        var stderrTask = ReadBoundedAsync(process.StandardError, ct);

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var (stdout, outTrunc) = await stdoutTask.ConfigureAwait(false);
        var (stderr, errTrunc) = await stderrTask.ConfigureAwait(false);

        return new ProcessRunOutcome(process.ExitCode, stdout, stderr, outTrunc || errTrunc);
    }

    internal static async Task<(string Text, bool Truncated)> ReadBoundedAsync(StreamReader reader, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        var truncated = false;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            var remaining = MaxOutputBytes - sb.Length;
            if (remaining > 0)
            {
                var toAppend = Math.Min(read, remaining);
                sb.Append(buffer, 0, toAppend);
                if (read > remaining)
                {
                    truncated = true;
                }
            }
            else
            {
                truncated = true;
            }
        }

        return (sb.ToString(), truncated);
    }

    internal static string NormalizeSnapshotExtension(string? extension, string? interpreter)
    {
        var ext = (extension ?? string.Empty).Trim().ToLowerInvariant();
        return ext switch
        {
            ".ps1" => ".ps1",
            ".cmd" => ".cmd",
            ".bat" => ".bat",
            ".sh" => ".sh",
            ".bash" => ".sh",
            ".zsh" => ".zsh",
            ".py" => ".py",
            ".js" => ".js",
            ".mjs" => ".mjs",
            _ => (interpreter ?? string.Empty).Trim().ToLowerInvariant() switch
            {
                "pwsh" or "powershell" => ".ps1",
                "cmd" => ".cmd",
                "python" or "python3" => ".py",
                "node" => ".mjs",
                "zsh" => ".zsh",
                "bash" or "sh" => ".sh",
                _ => OperatingSystem.IsWindows() ? ".ps1" : ".sh",
            },
        };
    }

    internal static string BuildCommandWrapperScript(string executable, string[] args, string? workingDirectory = null)
    {
        if (OperatingSystem.IsWindows())
        {
            static string QuotePs(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
            var parts = new List<string>(args.Length + 1) { QuotePs(executable) };
            foreach (var a in args)
            {
                parts.Add(QuotePs(a));
            }
            var cdPrefix = string.IsNullOrWhiteSpace(workingDirectory)
                ? string.Empty
                : $"Set-Location -LiteralPath {QuotePs(workingDirectory)}\n";
            return $"{cdPrefix}& {string.Join(' ', parts)}\nexit $LASTEXITCODE\n";
        }
        else
        {
            static string QuoteSh(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
            var parts = new List<string>(args.Length + 1) { QuoteSh(executable) };
            foreach (var a in args)
            {
                parts.Add(QuoteSh(a));
            }
            var cdPrefix = string.IsNullOrWhiteSpace(workingDirectory)
                ? string.Empty
                : $"cd {QuoteSh(workingDirectory)} || exit 1\n";
            return $"{cdPrefix}exec {string.Join(' ', parts)}\n";
        }
    }

    private static void TryDeleteSnapshotFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    internal static (string Executable, string[] Args) BuildScriptInvocation(
        string? interpreter,
        string snapshotPath,
        string safeExtension)
    {
        var normalized = (interpreter ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized.Length == 0)
        {
            normalized = safeExtension switch
            {
                ".ps1" => "pwsh",
                ".cmd" or ".bat" => "cmd",
                ".py" => OperatingSystem.IsWindows() ? "python" : "python3",
                ".js" or ".mjs" => "node",
                ".zsh" => "zsh",
                ".sh" => "bash",
                _ => OperatingSystem.IsWindows() ? "pwsh" : "bash",
            };
        }

        return normalized switch
        {
            "pwsh" => ("pwsh", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", snapshotPath]),
            "powershell" => ("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", snapshotPath]),
            "cmd" => ("cmd.exe", ["/d", "/c", snapshotPath]),
            "bash" => ("bash", [snapshotPath]),
            "sh" => ("sh", [snapshotPath]),
            "zsh" => ("zsh", [snapshotPath]),
            "python" => ("python", [snapshotPath]),
            "python3" => ("python3", [snapshotPath]),
            "node" => ("node", [snapshotPath]),
            _ => throw new ArgumentException($"Unsupported script interpreter '{interpreter}'. Use pwsh, powershell, cmd, bash, sh, zsh, python, python3, or node."),
        };
    }

    private static string DefaultScriptFileName(string? interpreter)
    {
        var norm = (interpreter ?? string.Empty).Trim().ToLowerInvariant();
        return norm switch
        {
            "pwsh" or "powershell" => "elevated-script.ps1",
            "cmd" => "elevated-script.cmd",
            "python" or "python3" => "elevated-script.py",
            "node" => "elevated-script.mjs",
            "bash" or "sh" or "zsh" => "elevated-script.sh",
            _ => OperatingSystem.IsWindows() ? "elevated-script.ps1" : "elevated-script.sh",
        };
    }

    private static string InferLanguage(string fileName, string? interpreter)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".ps1" => "powershell",
            ".sh" or ".bash" or ".zsh" => "bash",
            ".py" => "python",
            ".js" or ".mjs" => "javascript",
            ".cmd" or ".bat" => "batch",
            _ => string.IsNullOrWhiteSpace(interpreter) ? "text" : interpreter.Trim().ToLowerInvariant(),
        };
    }

    private static int CountLines(string text)
    {
        if (text.Length == 0) return 0;
        var count = 1;
        foreach (var ch in text)
        {
            if (ch == '\n') count++;
        }
        return count;
    }

    private ElevatedRequestItem CloneItem(ElevatedRequestItem src) => new()
    {
        RequestId = src.RequestId,
        SessionId = src.SessionId,
        SessionLabel = src.SessionLabel,
        Purpose = src.Purpose,
        State = src.State,
        RequiresPassword = string.Equals(src.State, "pending", StringComparison.Ordinal) && UsesSudo && StoredSudoPassword is null,
        HostPrivilegeLabel = src.HostPrivilegeLabel,
        Platform = src.Platform,
        Executable = src.Executable,
        Args = src.Args,
        WorkingDirectory = src.WorkingDirectory,
        HasScript = src.HasScript,
        ScriptFileName = src.ScriptFileName,
        ScriptSha256 = src.ScriptSha256,
        ScriptLineCount = src.ScriptLineCount,
        ScriptByteLength = src.ScriptByteLength,
        TimeoutSeconds = src.TimeoutSeconds,
        CreatedAt = src.CreatedAt,
        StartedAt = src.StartedAt,
        OriginPeerName = src.OriginPeerName,
        OriginPeerNodeId = src.OriginPeerNodeId,
        OriginPeerPlatform = src.OriginPeerPlatform,
    };

    private static bool DetectIsElevatedHost()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        return Environment.IsPrivilegedProcess;
    }

    private static string DetectPrivilegeLabel()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                if (identity.IsSystem) return "SYSTEM";
                var principal = new WindowsPrincipal(identity);
                if (principal.IsInRole(WindowsBuiltInRole.Administrator)) return "Administrator";
            }
            catch
            {
            }
            return "user";
        }

        return Environment.IsPrivilegedProcess ? "root" : "user";
    }

    private static void TryCancel(CancellationTokenSource cts)
    {
        try
        {
            cts.Cancel();
        }
        catch
        {
        }
    }
}
