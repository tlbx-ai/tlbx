using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ai.Tlbx.Ade.Common.Logging;
using Ai.Tlbx.Ade.Server.Services.Browser;

namespace Ai.Tlbx.Ade.Server.Services;

public static class TlbxDirectory
{
    public const string DirectoryName = ".tlbx";
    public const string LegacyDirectoryName = ".midterm";
    private static readonly object DirectoryGate = new();

    private static int _port;
    private static string _cliHost = "localhost";
    private static AuthService? _authService;
    private static string? _mcpCertificateSha256;

    public static void Initialize(int port, AuthService authService, string bindAddress, string? mcpCertificateSha256 = null)
    {
        _port = port;
        _cliHost = ResolveCliHost(bindAddress);
        _authService = authService;
        _mcpCertificateSha256 = mcpCertificateSha256;
    }

    public static string? TryEnsureForCwd(string? cwd)
    {
        if (string.IsNullOrWhiteSpace(cwd) || !Directory.Exists(cwd))
        {
            return null;
        }

        return Ensure(cwd);
    }

    public static string Ensure(string cwd)
    {
        lock (DirectoryGate)
        {
            var tlbxDir = MigrateLegacyDirectory(cwd);
            Directory.CreateDirectory(tlbxDir);
            EnsureGitIgnore(tlbxDir);
            WriteGuidanceIfOutdated(tlbxDir);
            WriteTlbxCliScripts(tlbxDir);
            return tlbxDir;
        }
    }

    public static string EnsureSubdirectory(string cwd, string subPath)
    {
        var tlbxDir = Ensure(cwd);
        var subDir = Path.Combine(tlbxDir, subPath);
        Directory.CreateDirectory(subDir);
        return subDir;
    }

    private static string MigrateLegacyDirectory(string cwd)
    {
        var tlbxDir = Path.Combine(cwd, DirectoryName);
        var legacyDir = Path.Combine(cwd, LegacyDirectoryName);
        if (!Directory.Exists(legacyDir))
            return tlbxDir;

        // ~/.midterm is also the legacy user-mode settings directory. It can be
        // actively used by this process and is not a workspace artifact. Moving
        // it while launching a session both fails on Windows and risks mixing
        // settings, secrets, and logs into the generated workspace directory.
        if (File.Exists(Path.Combine(legacyDir, "settings.json")))
            return tlbxDir;

        try
        {
            if (!Directory.Exists(tlbxDir))
            {
                Directory.Move(legacyDir, tlbxDir);
                return tlbxDir;
            }

            MergeLegacyDirectory(legacyDir, tlbxDir);
            return tlbxDir;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Workspace metadata migration is best-effort. A locked legacy file
            // must never prevent the terminal session itself from being created.
            Log.Warn(() => $"Could not migrate '{legacyDir}' to '{tlbxDir}': {ex.Message}");
            return tlbxDir;
        }
    }

    private static void MergeLegacyDirectory(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (var sourcePath in Directory.EnumerateFileSystemEntries(sourceDir).ToArray())
        {
            var destinationPath = Path.Combine(destinationDir, Path.GetFileName(sourcePath));
            var attributes = File.GetAttributes(sourcePath);
            var isDirectory = attributes.HasFlag(FileAttributes.Directory);
            var isReparsePoint = attributes.HasFlag(FileAttributes.ReparsePoint);

            if (isDirectory && !isReparsePoint && Directory.Exists(destinationPath))
            {
                MergeLegacyDirectory(sourcePath, destinationPath);
                continue;
            }

            if (!File.Exists(destinationPath) && !Directory.Exists(destinationPath))
            {
                if (isDirectory)
                    Directory.Move(sourcePath, destinationPath);
                else
                    File.Move(sourcePath, destinationPath);
                continue;
            }

            var preservedPath = GetLegacyConflictPath(destinationPath);
            if (isDirectory)
                Directory.Move(sourcePath, preservedPath);
            else
                File.Move(sourcePath, preservedPath);
        }

        if (!Directory.EnumerateFileSystemEntries(sourceDir).Any())
            Directory.Delete(sourceDir);
    }

    private static string GetLegacyConflictPath(string destinationPath)
    {
        var candidate = destinationPath + ".legacy-midterm";
        for (var suffix = 2; File.Exists(candidate) || Directory.Exists(candidate); suffix++)
            candidate = destinationPath + ".legacy-midterm-" + suffix.ToString(CultureInfo.InvariantCulture);
        return candidate;
    }

    private static void EnsureGitIgnore(string tlbxDir)
    {
        var gitignorePath = Path.Combine(tlbxDir, ".gitignore");

        try
        {
            if (File.Exists(gitignorePath))
            {
                var content = File.ReadAllText(gitignorePath);
                if (content.Split('\n', StringSplitOptions.RemoveEmptyEntries).Contains("*"))
                    return;
            }

            File.WriteAllText(gitignorePath, "# All .tlbx/ content is auto-generated by tlbx\n*\n");
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Could not write '{gitignorePath}': {ex.Message}");
        }
    }

    private static void WriteGuidanceIfOutdated(string tlbxDir)
    {
        try
        {
            WriteIfOutdated(Path.Combine(tlbxDir, "CLAUDE.md"), GuidanceContent, GuidanceMarker);
            WriteIfOutdated(Path.Combine(tlbxDir, "AGENTS.md"), GuidanceContent, GuidanceMarker);
            WriteIfOutdated(Path.Combine(tlbxDir, "CLI-FALLBACK.md"), CliFallbackContent, CliFallbackMarker);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Could not write agent guidance in '{tlbxDir}': {ex.Message}");
        }
    }

    private static void WriteTlbxCliScripts(string tlbxDir)
    {
        if (_authService is null)
            return;

        try
        {
            var token = _authService.CreateSessionToken();
            WriteInstanceCliScripts(tlbxDir, _port, token,
                Environment.GetEnvironmentVariable("MIDTERM_LAUNCH_MODE") == "source-dev", _cliHost, _mcpCertificateSha256);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Could not write tlbx CLI helpers in '{tlbxDir}': {ex.Message}");
        }
    }

    internal static void WriteInstanceCliScripts(string tlbxDir, int port, string token, bool sourceDev, string host = "localhost", string? mcpCertificateSha256 = null)
    {
        if (sourceDev)
        {
            // A source test may use the same cwd as the installed supervisor.
            // Keep its fallback URL/credential pair together without replacing the supervisor's.
            var instanceDir = Path.Combine(tlbxDir, "instances", port.ToString(CultureInfo.InvariantCulture));
            Directory.CreateDirectory(instanceDir);
            WriteMcpSetupScripts(instanceDir, port, token, mcpCertificateSha256);
            TlbxCliScriptWriter.WriteScripts(instanceDir, port, token, host);
            TlbxGraphsScriptWriter.WriteScripts(instanceDir, port, token, host);
            if (File.Exists(Path.Combine(tlbxDir, "tlbx_cli.ps1")) ||
                File.Exists(Path.Combine(tlbxDir, "tlbx_cli.sh")))
                return;
        }

        WriteMcpSetupScripts(tlbxDir, port, token, mcpCertificateSha256);
        TlbxCliScriptWriter.WriteScripts(tlbxDir, port, token, host);
        TlbxGraphsScriptWriter.WriteScripts(tlbxDir, port, token, host);
        if (!sourceDev)
        {
            TryDeleteLegacyCli(Path.Combine(tlbxDir, "mtcli.sh"));
            TryDeleteLegacyCli(Path.Combine(tlbxDir, "mtcli.ps1"));
        }
    }

    private static void WriteMcpSetupScripts(string directory, int port, string token, string? fingerprint)
    {
        var processPath = Environment.ProcessPath;
        if (processPath is null) return;
        var command = Mcp.TlbxMcpInstallation.ResolveStableLauncherCommand(processPath);
        string[] prefix = string.Equals(Path.GetFileNameWithoutExtension(command), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? [Path.GetFullPath(Environment.GetCommandLineArgs()[0])] : [];
        Mcp.TlbxMcpInstallation.WriteSetupScripts(directory, port, token, fingerprint, command, prefix);
    }

    internal static string ResolveCliHost(string bindAddress) => bindAddress switch
    {
        "0.0.0.0" or "::" or "[::]" or "*" or "+" => "localhost",
        _ => new UriBuilder("https", bindAddress).Uri.Host
    };

    private static void TryDeleteLegacyCli(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Warn(() => $"Could not delete legacy CLI script '{path}': {ex.Message}");
        }
    }

    private static void WriteIfOutdated(string path, string content, string marker)
    {
        if (File.Exists(path))
        {
            var existing = File.ReadAllText(path);
            if (existing.Contains(marker, StringComparison.Ordinal))
                return;
        }

        File.WriteAllText(path, marker + "\n" + content);
    }

    // The stamp is derived from the content itself so any guidance edit
    // refreshes previously written files without a hand-bumped version.
    private static readonly string GuidanceMarker =
        $"<!-- tlbx-guidance: {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(GuidanceContent)))[..16]} -->";
    private static readonly string CliFallbackMarker =
        $"<!-- tlbx-guidance: {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(CliFallbackContent)))[..16]} -->";

    private const string GuidanceContent =
        """
        # .tlbx/ — tlbx Agent Guide

        Auto-generated by [tlbx](https://tlbx.ai) (terminal browser multiplexer).
        Safe to delete — tlbx recreates and refreshes it automatically for active session working directories.
        Gitignored via `.tlbx/.gitignore`. `CLAUDE.md` and `AGENTS.md` carry identical content so every agent framework reads the same guidance.

        ## Default interface: tlbx MCP

        Use native tlbx MCP tools as the primary interface for tlbx operations. Call `context_get` first, then use structured JSON arguments. Discover tools by their operation name; the provider may prefix it with a server name. Do not source a CLI helper when the required MCP tool is available.
        Use the verified session returned by `context_get`; cwd, titles and inherited IDs never prove ownership. Explicit operator mode has no implicit self and requires `targetSessionId` for scoped work. Select `previewName` per browser call and never claim another browser owner silently.
        A timed-out or disconnected mutation may already have executed. Inspect the resulting state before retrying; switching to the CLI does not make a replay safe. Use `context_repair` for a binding failure and report its diagnostic if repair fails. Child MCP connections require their own verified binding.
        The generated Bash/PowerShell CLI is a deprecated transitional fallback, planned for removal soon. Use it only when MCP is not exposed by the client, cannot connect, or a required operation is missing or broken; report the concrete MCP gap. An explicit user request for a CLI workflow also takes precedence. Keep new workflows on MCP. A failed or uncertain MCP mutation must be inspected before any fallback replay.

        ### If native MCP tools are missing: install them first

        Reading this guide does not register a server in Codex or Claude Code. Agent Controller sessions receive MCP automatically; an agent started manually in a terminal needs the client configuration below.
        Run the matching command from the project root. No CLI helper needs to be sourced:

        **Every other agent/client (for example OpenCode or Grok Build): run `pwsh -NoProfile -File .tlbx/install-mcp.ps1` or `sh .tlbx/install-mcp.sh` without a client argument.** The native equivalent is `mt mcp bootstrap` when the adapter/authentication are already available. This vendor-neutral command emits one JSON descriptor (`name`, `transport`, `command`, `args`, `env`, recommended startup/tool timeouts) and prepares owner-only credentials outside the repository. Authentication stays in the private file referenced by `args`; the descriptor contains no token.
        Use that descriptor to execute **your own client's documented native MCP add/install command or configuration procedure**. Map the executable, literal argument array, environment and timeouts to your client's actual schema. Do not guess vendor-specific flags, paste secrets, or fall back to operational CLI helpers just because your vendor is not listed. This bootstrap does not register an unknown client for you. Reload/restart your client as required, discover its native MCP tools, and verify `context_get` then `sessions_list`. If discovery still fails, report the actual installation/startup diagnostic. The two direct shortcuts below are conveniences; other agents should implement their own native registration from the generic descriptor.

        | Client | PowerShell | Bash/sh |
        |--------|------------|---------|
        | Codex | `pwsh -NoProfile -File .tlbx/install-mcp.ps1 codex` | `sh .tlbx/install-mcp.sh codex` |
        | Claude Code | `pwsh -NoProfile -File .tlbx/install-mcp.ps1 claude` | `sh .tlbx/install-mcp.sh claude` |

        The setup configures only this project (`.codex/config.toml` for Codex; `.mcp.json` for Claude), preserves other servers/settings, and keeps authentication in an owner-only file outside the repository. Client configs contain a machine-local file path, never the token; keep those generated local entries out of commits. Existing custom tlbx entries require review instead of being silently overwritten.
        Start a new client session or resume after restarting. Accept the client's project-trust / MCP approval prompt if shown. Discover native `context_get`, call it, then verify `sessions_list` before scoped operations. A successful installer or shell protocol probe does not prove that tools are exposed to the current model. Do not claim MCP works until a native tool call succeeds.
        If tools remain absent, report the client/version, generated config path, project trust/approval state and MCP startup diagnostic with secrets removed. A running agent may need a new session to load its MCP configuration. Authentication errors require rerunning setup from an active tlbx terminal; never copy credentials into chat or Git. When investigating this gap, repair setup before settling for the CLI fallback.

        ### MCP quick reference

        tlbx uses a two-tier MCP surface to keep base context under 5,000 tokens. Tier-1 tools are directly declared (`tools_discover`, `tool_call`, `workflow_run`, `context_get`, `sessions_list`, `session_set_topic`, `repos_list`, `repo_bind`, `agent_session_create`, `agent_history`, `agent_turn`, `terminal_prompt`). Every other capability is listed by domain inside `tools_discover`: call `tools_discover` (by `domain`, `query`, or `tools`) for its exact input schema, then invoke it via `tool_call` or `workflow_run`. Read each discovered tool's input schema instead of translating CLI flags literally.

        | Work | MCP tools |
        |------|-----------|
        | Verify/repair caller context | `context_get`, `context_repair` |
        | Keep the session topic current | `session_set_topic` |
        | List/create sessions | `sessions_list`, `session_create` |
        | Read/send terminal content | `terminal_tail`, `terminal_buffer`, `terminal_send_text`, `terminal_prompt` |
        | Monitor every repository used | `repos_list`, `repo_bind`, `repo_refresh`, `repo_remove` |
        | Open and check a named browser preview | `browser_open`, `browser_status`, `browser_previews` |
        | Inspect and interact with the page | `browser_outline`, `browser_query`, `browser_evaluate`, `browser_click`, `browser_fill`, `browser_wait` |
        | Capture and diagnose | `browser_screenshot`, `browser_snapshot`, `artifact_save`, `browser_console`, `browser_proxylog` |
        | Run an isolated background process | `process_run_isolated`, `process_wait` |
        | Compose calls and handle complete files | `workflow_run`, `tool_call_from_file`, `tool_call_to_file` |

        Keep a concise topic through `session_set_topic`. Use `repo_bind` for each additional repository inspected or edited and `repo_refresh` to verify the watch set. For browser work, start with `browser_outline`, verify actions with `browser_wait` or `browser_query`, and inspect `browser_console` after unexpected behavior.

        ## Contents

        | Path | Purpose |
        |------|---------|
        | `uploads/` | Files uploaded via drag-drop or paste into a terminal session |
        | `screenshots/` | Web preview screenshots saved through MCP |
        | `snapshot_*/` | Saved DOM snapshots with downloaded CSS |
        | `runs/<run-id>/` | Isolated background-process stdout/stderr logs (`process_run_isolated`) |
        | `*.ps1`, `*.sh` | Saved command scripts and deprecated CLI fallback helpers |
        | `CLAUDE.md`, `AGENTS.md` | This guide — identical AI agent guidance |
        | `CLI-FALLBACK.md` | Full deprecated CLI reference; read only for a concrete fallback need |

        ## CLI fallback only

        Read [CLI-FALLBACK.md](CLI-FALLBACK.md) only when the MCP fallback conditions above are met. Existing helpers remain functional during this transition. Do not load the full CLI reference for normal MCP work.

        Source the fallback once per shell session when needed:
        - bash/zsh: `. .tlbx/tlbx_cli.sh`
        - PowerShell: `. .tlbx/tlbx_cli.ps1`
        """;

    private const string CliFallbackContent =
        """
        # Deprecated tlbx CLI fallback — planned for removal

        Auto-generated fallback reference. Use native tlbx MCP first, following [AGENTS.md](AGENTS.md). Read this file only when MCP is unavailable, an operation is missing/broken, or the user explicitly requests CLI. Report the concrete MCP gap. Inspect uncertain mutations before any replay through another transport.

        ## Tmux Split Panes

        tlbx emulates tmux — the `tmux` command is on PATH automatically. Use it to spawn side-by-side terminals.

        | Command | What it does |
        |---------|-------------|
        | `tmux split-window` | Split vertically (new pane below) |
        | `tmux split-window -h` | Split horizontally (new pane right) |
        | `tmux send-keys -t %N "cmd" Enter` | Send command to pane %N |
        | `tmux send-keys -t %N -l "text"` | Send literal text (no key translation) |
        | `tmux capture-pane -t %N -p` | Read pane buffer |
        | `tmux list-panes` | List all panes with IDs (%0, %1, ...) |
        | `tmux kill-pane -t %N` | Close a pane |
        | `tmux resize-pane -t %N -x 80 -y 24` | Resize pane |

        Use cases: file browser, htop, parallel builds, prompt user for sudo, run TUI apps.
        No copy-mode or control-mode. Layout managed by tlbx web UI.

        ## Browser Control

        Requires a connected tlbx UI tab. `mt_open <url>` creates a background preview without switching the active terminal; the preview dock need not be visible.
        Execution ownership is per terminal and named preview, independent of terminal sizing after initialization. A connected size-owner tab or the sole connected UI initializes ownership. Established owners remain sticky, even offline.
        If ownership is ambiguous or the owner is offline, list exact connected tab IDs with `GET /api/browser/ui-clients`, then run `mt_claim_preview --browser <browserId>` and `mt_open <url>` to hand off explicitly.
        Handoffs advance the ownership generation; stale in-flight replies fail. A command whose response was lost may have executed: inspect state before retrying an action.
        tlbx injects `MT_SESSION_ID` automatically for this terminal session.
        CLI helpers resolve ordinary shells and dedicated Agent Controller hosts from live process ancestry. Native Codex tools carry `CODEX_SESSION_ID` and `CODEX_THREAD_ID`; with a shared daemon, ancestry and inherited `MT_SESSION_ID` cannot identify the terminal. Keep Codex's IDs unchanged. Private Codex tool ancestry resolves automatically until a shared app-server boundary is encountered. For a shared backend tlbx automatically asks the local Codex daemon to echo a fresh `TLBXCTX:...` challenge in the root thread, waits for exactly one live terminal to display it, then continues the original command. This local echo uses no model call. If automatic discovery is unavailable, the helper returns the proof and blocks the operation. For UNBOUND, the required next action is to retry the exact original command in a separate shell tool call after the error is displayed, before continuing other work. The failed operation is still pending. If tool output is hidden, print only the proof line in a separate tool call before retrying. If the proof is ambiguous, run `mt_context repair` separately. A successful repair prints `repair=verified` and the verified session; a failed repair returns a nonzero exit code with the full diagnostic and any fresh proof. Retry the original command once after correction. If the same reason repeats, stop retrying and report the complete diagnostic, including Reason, Context, Evidence and CLI lines; never remove authentication variables blindly. Input, thread/client changes and expired proofs require a fresh proof. Titles and cwd never identify ownership. Explicit target IDs remain authoritative after the calling context is verified; never guess an ID to bypass a context error.
        CLI preflight automatically renews a changed terminal proof once before any application request, with independent discovery per Codex root/thread and a bounded total deadline. During fresh discovery, typing in an unobserved sibling is tolerated; input in the observed owner and duplicate proof remain invalidating. Cached leases still require fresh evidence after any candidate input. Resumed conversations and web updates obtain new process-bound leases instead of reusing stale ones. Helpers reload changed generated code while preserving the owning server and credential, and retain normal server-issued cookie renewals in a private per-user cache keyed by exact server and original credential. Rejected credentials never fall back to another identity. Application requests are never automatically replayed.
        Explicit terminal launch commands, bookmarks and worker commands keep the arguments you supplied. tlbx does not insert Codex CLI flags; resumes retain the saved command and append the requested resume target.
        Browser helpers default to the current `MT_SESSION_ID` plus `MT_PREVIEW_NAME` (`default` unless changed).
        When spawning a nested `bash` or `pwsh`, forward that context explicitly; `mt_context --bash` and `mt_context --pwsh` export the owning server (`MT_BASE_URL`), session ID and preview. Apply these exports before loading the child shell's helper. A session ID belongs to one server; copying only the ID can cause a false-looking 404 on another instance.
        For Git commands in a shell without inherited context, run `mt_sessions` on the intended server, then `Mt-Repo add PATH -SessionId ID` (PowerShell) or `mt_repo --session ID add PATH` (Bash). Use the verified live ID; do not reuse IDs from previous sessions or select another session automatically after a failure.
        Use `mt_session` to print the current terminal session id, `mt_preview [name]` to inspect or switch the current named browser context, and `mt_previews` to list all named previews under this terminal.
        Direct execution of the generated helpers also accepts the documented `mt_*` names, so `status` and `mt_status` both resolve when you invoke `.tlbx/tlbx_cli.sh` or `.tlbx/tlbx_cli.ps1` directly.

        ## Isolated Background Processes

        Use `mt_run_isolated <executable> [arg ...]` for a browser, profiler, daemon, or other non-interactive child that may outlive the command which starts it. Pass the executable and every argument as separate argv tokens, never as one shell command string. tlbx detaches stdin, routes stdout and stderr to distinct files under `.tlbx/runs/<run-id>/`, and returns their paths with the PID as JSON. Interactive shells and TUIs belong in a normal terminal or split pane instead.

        **Rules:**
        - Start with `mt_outline` (10x smaller than `mt_query`)
        - Use `mt_query SELECTOR --text` for text-only output
        - Batch JS reads: `mt_exec "({a: expr1, b: expr2})"`. Objects and arrays return JSON; promises are awaited and rejected promises report errors.
        - Batch actions: PowerShell `mt_batch @(@{command='fill';selector='#name';value='test'},@{command='query';selector='#name'})`; bash `mt_batch '[{"command":"query","selector":"h1"},{"command":"screenshot"}]'`. Results include per-step duration and `failedIndex`. Never replay a failed batch blindly. For a click/submit that loads a new document, set `waitForNavigation=true`; use a following `wait` for SPA state changes.
        - Use DOM reads for exact text/state. Docked screenshots reconstruct the page and may differ for CSS masks, popovers, or other complex graphics; compare the actual browser before judging a visual defect.
        - After actions, verify with `mt_wait` or `mt_query`, not `mt_outline`
        - Check `mt_log error` after unexpected behavior
        - After `mt_apply_update`, the web frontend can disappear while your terminal keeps running in `mthost`; reopen tlbx from the terminal and use `mt_open` again instead of assuming the session died
        - Browser commands return plain text. Auth tokens in tlbx_cli scripts are ephemeral and machine-local.

        | Command | What it does |
        |---------|-------------|
        | `mt_outline [depth]` | Page structure tree (default depth 4) |
        | `mt_text [sel]` | Page text content (default: body) |
        | `mt_query <sel> [--text]` | DOM elements by CSS selector; `--text` = text-only |
        | `mt_attrs <sel>` | Element attributes (no children) |
        | `mt_css <sel> <props>` | Computed CSS (comma-separated property names) |
        | `mt_click <sel>` | Click element |
        | `mt_fill <sel> <val>` | Fill input field |
        | `mt_submit [sel]` | Submit form (default: first form) |
        | `mt_scroll [sel] [deltaY\|top\|bottom] [deltaX]` | Scroll page or a scrollable container |
        | `mt_wheel [sel] [up\|down\|deltaY] [steps]` | Send mouse-wheel-style input and return measured scroll position/progress |
        | `mt_exec <js>` | Execute JS in page context |
        | `mt_wait <sel> [timeout]` | Wait for element (default 15s; returns immediately when found) |
        | `mt_log [error\|warn\|all]` | Console log buffer |
        | `mt_links` | All links on page |
        | `mt_forms [sel]` | Form structure and values |
        | `mt_screenshot [-FullPage / --full-page]` | Save a viewport screenshot; full-page capture is explicit and slower |
        | `mt_batch <commands>` | Run 1–32 ordered browser commands in one HTTP request; stops on first error and returns partial results |
        | `mt_snapshot` | Save DOM snapshot to .tlbx/snapshot_*/ |
        | `mt_session` | Print the current tlbx terminal session id |
        | `mt_context [format]` | Print reusable session-context exports (`text`, `bash`, `pwsh`, or `json`) |
        | `mt_run_isolated <exe> [arg...]` | Start a non-interactive child with detached stdin and separate stdout/stderr artifacts |
        | `mt_topic <text>` | Set the current ad-hoc session topic shown in the sidebar (`mt_topic --clear` clears it) |
        | `mt_preview [name]` | Print or switch the current named preview (`default`, `user1`, `user2`, ...) |
        | `mt_previews` | List named previews for the current terminal session |
        | `mt_claim_preview [--browser <browserId>]` | Explicitly hand off this preview to an exact connected UI tab; the ID may be omitted only with one UI |
        | `mt_claim_main_browser [browserId]` | Make the selected browser the leading browser for terminal sizing |
        | `mt_navigate <url>` | Set the current named web preview target |
        | `mt_url` | Upstream page URL (not proxy URL) |
        | `mt_open <url>` | Attach or navigate the current named preview without changing the user's active tlbx session (`--activate` opts in) |
        | `mt_close_preview` | Close the current preview; named previews are removed entirely |
        | `mt_with_preview` | Run an ephemeral named preview scope and always close it after the command/block |
        | `mt_reload` | Soft-reload preview |
        | `mt_forcereload` | Force a fresh content reload with cache busting |
        | `mt_hardreload` | Clear cookies + reload (fresh session) |
        | `mt_preview_reset [url]` | Best-effort preview recovery: clear cookies + browser storage + hard reload |
        | `mt_target` | Current named preview target |
        | `mt_cookies` | All cookies in the current named preview jar |
        | `mt_clearcookies` | Clear all proxy cookies (jar + disk) |
        | `mt_clearstate` | Clear the current preview's cookies, storage, cache, and service workers |
        | `mt_proxylog [limit]` | Last N proxy requests (default 100) |
        | `mt_proxylog_summary [limit]` | Compact proxy request status/error summary |
        | `mt_repo list\|status\|add\|remove\|refresh` | Session-scoped multi-repo Git tracking for the IDE bar and `/api/git` |
        | `mt_apply_update [source]` | Apply pending update and wait for server |
        | `mt_sessions` | List terminal sessions |
        | `mt_buffer <id>` | Terminal buffer content |
        | `mt_redraw [id]` | Ask the foreground console application to repaint its current screen |
        | `mt_tail [id] [lines]` | Cleaned terminal tail with ANSI stripped |
        | `mt_sendtext [id] <text...>` | Send literal text without auto-submit |
        | `mt_paste [--bracketed] [--file] [id] <text...>` | Paste clipboard-style text through the same server path as UI paste; reads stdin when text is omitted |
        | `mt_prompt [id] <text...>` | State-aware prompt delivery: bootstrapped workers auto-resume from shell, idle prompts append, busy turns interrupt when needed |
        | `mt_prompt_now [id] <text...>` | Force interrupt-first prompt delivery |
        | `mt_slash [id] <command...>` | Send slash commands through the prompt path |
        | `mt_wake [id] <delay> <text...>` | Queue a prompt to run later (`30s`, `5m`, `2h`, `1d`; visible and cancelable in the Command Bay queue) |
        | `mt_recur [id] <interval> <text...>` | Repeat a prompt at an interval until its queue item is canceled |
        | `mt_queue [id]` | List queued one-shot and recurring prompts/actions |
        | `mt_wake_cancel <queueId>` | Cancel a queued wake/prompt/action item by queue id |
        | `mt_sendkeys [id] <keys...>` | Send named keys like `Enter`, `C-c`, `Escape`, `Up` |
        | `mt_agent_wheel [up|down|deltaY] [steps] [id]` | Wheel a visible ACP history and return measured top/bottom/progress state |
        | `mt_enter` / `mt_ctrlc` / `mt_escape` | Convenience key sends for the current or target session |
        | `mt_up` / `mt_down` / `mt_left` / `mt_right` | Convenience cursor-key sends |
        | `mt_inject [id]` | Ensure `.tlbx` + tlbx_cli helpers in the target cwd |
        | `mt_activity [id] [seconds] [bellLimit]` | Output heatmap + bell history as JSON |
        | `mt_notify [--title TITLE] [--priority normal|important] [--session ID] TEXT` | Send an immediate desktop notification; priority overrides the global setting |
        | `mt_attention [agentOnly]` | Ranked fleet view for which worker sessions need attention |
        | `mt_control_plane [machineId]` | Read local or Hub-machine agent-published work, session status, and checkpoints as JSON |
        | `mt_agent_capabilities [machineId]` | Discover exact product features and per-session prompt modes from runtime flags |
        | `mt_events [after] [limit] [machineId]` | Read ordered, exact control-plane mutation events without transcript interpretation |
        | `mt_dispatch <id,id,...> <text...>` | Fan one prompt out to an explicit session set and receive one result per target |
        | `mt_work_list` / `mt_work_add` / `mt_work_update` / `mt_work_delete` | Publish and maintain concrete todos, mail replies, coding tasks, and next steps |
        | `mt_publish_status` / `mt_status_list` / `mt_status_clear` | Publish or read explicit session meaning (`working`, `waiting`, `needsInput`, `blocked`, `done`) |
        | `mt_checkpoint` / `mt_checkpoints` | Publish and read durable, timestamped progress or verification facts |
        | `mt_input_history [id] [kind] [limit]` | List one session's authored submissions, pastes, and uploads as JSON |
        | `mt_input_history_show <entryId>` | Read one full input-history entry |
        | `mt_input_history_replay <entryId> [targetId]` | Replay an exact prompt or paste into the original or target session |
        | `mt_input_history_delete <entryId>` | Delete one input-history entry |
        | `mt_input_history_clear [id]` | Clear deterministic input history for a session |
        | `mt_bootstrap <name> <cwd> <profile> [slashCommand...]` | Create a fresh agent-controlled worker session with guidance + AI CLI bootstrap |
        | `mt_new_session [shell] [cwd]` | Create a new terminal session |
        | `mt_split [-h]` | Split terminal (adjacent pane via tmux) |
        | `mt_detach` | Detach web preview to popup window |
        | `mt_dock` | Dock web preview back from popup |
        | `mt_viewport W H` | Set iframe viewport size (0 0 to reset) |
        | `mt_mobile [action] [profile]` | Control the local Chrome device attached to the owning tlbx tab (Mobile Device Bridge; default action `status`, profile `pixel-8`) |
        | `mt_status` | Browser connection status |
        | `mt_inspect [--screenshot]` | Compact page/status/proxy diagnostic bundle |
        | `mt_capabilities [--json]` | Compact command/capability discovery for the browser bridge |

        ## Workflow

        1. **Inspect**: `mt_outline` → drill down with `mt_text` or `mt_attrs`
        2. **Act**: `mt_fill`, `mt_submit`, `mt_click`, `mt_exec`
        3. **Verify**: `mt_wait` → `mt_text`

        ## Common Workflows

        ### Split a side terminal

        tmux split-window -h → tmux send-keys -t %1 "htop" Enter → tmux capture-pane -t %1 -p → tmux kill-pane -t %1

        ### Debug a visual bug

        mt_outline → mt_css ".element" "color,background,display,margin,padding" → fix code → mt_reload → re-check mt_css

        ### Fill and submit a form

        mt_forms → mt_fill "#user" "val" → mt_fill "#pass" "val" → mt_submit → mt_wait ".dashboard"

        ### Execute JavaScript

        mt_exec "JSON.stringify({href: location.href, title: document.title})"
        echo 'complex code' | mt_exec

        ### Open web preview

        mt_open "http://localhost:3000" → mt_status → mt_outline → mt_query ".error" --text

        `mt_open` sets the target and waits until that preview is controllable. If its terminal is already active, tlbx opens the dock; a background terminal gets a hidden automation frame and does not steal focus. Use `mt_open --activate <url>` only when a visible session switch is intentional.
        Use `mt_navigate` only when the panel is already open and you just want to change the target URL.

        ### Multi-role browser sessions

        mt_session → mt_preview user1 → mt_open "http://localhost:3000" → mt_preview user2 → mt_open "http://localhost:3000"

        `mt_session` prints the current tlbx terminal session ID.
        `mt_context --bash` / `mt_context --pwsh` print re-export commands for nested shells.
        `mt_preview user1` / `mt_preview user2` switch between named browser contexts that keep separate targets, cookies, proxy logs, and detached popups.

        For retry-safe automation, reuse one stable name with `mt_open`, or use an ephemeral scope that closes even when the body fails:

        - bash/zsh: `mt_with_preview dai-e2e http://localhost:3000 command arg...`
        - PowerShell: `mt_with_preview -Name dai-e2e -Url http://localhost:3000 -ScriptBlock { ... }`

        ### Fresh session (clear cookies + reload)

        mt_hardreload → mt_wait "input[type=password]" → mt_url

        ### Create a side terminal

        mt_new_session → mt_sessions — find the new session id → tmux send-keys -t %1 "htop" Enter

        ### Start a background tool without contaminating the terminal

        mt_run_isolated chrome --headless https://example.com → read the returned JSON → inspect `.tlbx/runs/<run-id>/stdout.log` and `stderr.log`

        Pass one executable plus separate argv tokens. Use this for non-interactive browsers, profilers, daemons, and workers; use a normal terminal or split pane for interactive shells and TUIs.

        ### Remote-control another terminal

        mt_attention → mt_tail SESSION_ID 80 → mt_prompt SESSION_ID "status update?" → mt_activity SESSION_ID
        mt_bootstrap "api worker" "~/repos/api" codex approvals

        ### Reuse exact Terminal input

        mt_input_history → mt_input_history_show ENTRY_ID → mt_input_history_replay ENTRY_ID SESSION_ID

        History includes direct browser-authored terminal text committed by unmodified Enter, Terminal Automation Bar prompts, `mt_prompt`, text paste, clipboard images, and file uploads. Modified Enter and pasted newlines stay inside one submission. tlbx does not infer prompts from PTY output or screen contents.

        ### Publish operator state

        mt_publish_status working "Implementing deterministic history" "Control plane API" "Run focused tests" webshop
        mt_work_add mail "Answer rollout question" "Customer asked for the date" "Draft reply for approval" high webshop mail-thread-42
        mt_checkpoint verified "Focused tests pass" "18 backend tests" webshop
        mt_agent_capabilities → mt_dispatch a1b2c3d4,e5f6g7h8 "Run the focused verification and publish a checkpoint"

        The control plane is an outlet for agents, not another agent. Publish only facts you know. tlbx stores and displays those records verbatim; it does not infer project meaning, blocked state, or next steps from terminal output.

        ### Debug proxy issues

        mt_proxylog 10 — check status codes, upstream URLs, WebSocket connections
        mt_log error — check browser console

        ### Responsive testing

        mt_viewport 375 667 → mt_outline → mt_query ".menu" --text → mt_viewport 0 0

        ### Apply a pending update

        mt_apply_update → wait for "Current version:" → continue with the new build

        ### Detach/dock preview

        mt_detach → (preview opens in popup) → mt_dock → (back in panel)

        ## Boards

        Boards are locally persisted vector workspaces for notes, to-do lists, calendar entries,
        mail lists, long-term tasks (year/week/quarter), and interactive browser tiles.
        Use `mt boards` or `mt_board list` to discover IDs; `mt_board get BOARD_ID` reads the full board.
        `mt_board create JSON`, `update BOARD_ID JSON`, `add BOARD_ID JSON`,
        `write BOARD_ID ITEM_ID JSON`, and `remove BOARD_ID ITEM_ID REV` provide exact control.
        JSON may be inline or `@file.json`; item writes use `{ expectedRevision: N, item: { ... } }`.
        Always read the latest revision before updating; a 409 means someone else changed the item.
        Kinds: `note`, `todo`, `calendar`, `mail`, `timeline`, `browser`.
        `mt board serve BOARD_ID DIRECTORY` adds a local HTML/JS program containing `index.html`.
        Browser tiles use tlbx's preview engine with isolated content and a bounded local directory.
        `mt_board item BOARD_ID ITEM_ID` reads one item; `viewport BOARD_ID JSON` persists the camera.
        `launch BOARD_ID ITEM_ID JSON` starts a task session with a board/item deep link and initial prompt.
        Launch JSON can contain `requestId` (32 hex, reuse unchanged for safe retries), `expectedRevision`,
        `entryId`, `workingDirectory`, `launchCommand`, `profile`, `appServerControlOnly`.
        Directory/command/profile defaults come from the item, then the board; command arguments are user-owned.
        `launches BOARD_ID` reads the durable session links and prompt delivery states. Submitted means delivered,
        not task completion; never auto-complete a task from session exit. Uncertain delivery requires inspection.
        `browser BOARD_ID ITEM_ID JSON` runs existing browser commands (`exec`, `click`, etc.) in that tile.

        ## Graph boards

        tlbx persists named graphs of nodes, edges, positions, session bindings, revisions, and per-node launch actions, and renders them on a virtualized pan/zoom canvas (sidebar entry, off by default). The graph is a shared precision surface: tlbx owns exact IDs, geometry, revisions, atomic mutation, session/process facts, event order, and rendering. It never infers semantics from PTY output. Agents own meaning, attention, completion, and graph evolution.

        Every executable graph leaf must lead to a real observable/selectable tlbx terminal session. The terminal command is vendor-unbound: Claude, Codex, Grok, OpenCode, a plain shell, a script, or another terminal application are all equally valid. Helpers live in a separate self-documenting script: bash/zsh `. .tlbx/tlbx_graphs.sh`, PowerShell `. .tlbx/tlbx_graphs.ps1`. Start with `mtg_help`.

        | Command | What it does |
        |---------|-------------|
        | `mtg_scopes` | List scopes (graph partitions such as work/leisure) with graph counts |
        | `mtg_scope_new <id> [name]` | Create a scope; most users only ever use the built-in `default` scope |
        | `mtg_scope_rm <scope>` | Delete an empty scope (`default` is protected) |
        | `mtg_graphs [scope]` | List graphs with node/edge counts, optionally filtered by scope |
        | `mtg_graph_scope <graph> <scope>` | Move a graph into a scope |
        | `mtg_graph <graph>` | Dump one graph (nodes + edges) as JSON |
        | `mtg_context <graph> <node> [depth] [limit]` | Read an anchor node and bounded graph neighborhood |
        | `mtg_graph_new <id> [name]` | Create or rename a graph |
        | `mtg_graph_rm <graph> [graphRevision]` | Delete a graph without racing newer work |
        | `mtg_organize <graph> [graphRevision]` | Deterministically arrange structure while retaining pinned nodes and frames |
        | `mtg_node_add <graph> [json\|-]` | Create a node from a JSON body (stdin when omitted or `-`) |
        | `mtg_node_set <graph> <node> [json\|-]` | Partial update; include `expectedRevision` from the last read |
        | `mtg_node_rm <graph> <node> [nodeRevision] [graphRevision]` | Delete a node and its edges without racing newer structure |
        | `mtg_move <graph> <node> <x> <y> [nodeRevision]` | Set a node position without overwriting a concurrent edit |
        | `mtg_edge_add <graph> <from> <to> [label] [kind] [graphRevision]` | Connect two nodes |
        | `mtg_edge_rm <graph> <edge> [graphRevision]` | Delete an edge |
        | `mtg_session_bind <graph> <node> <session> [role] [graphRevision]` | Bind an existing observable terminal session |
        | `mtg_session_unbind <graph> <node> <session> [graphRevision]` | Remove a session binding |

        Node JSON fields: `id?`, `kind`, `title` (required), `state`, `html` (rich HTML body, rendered sandboxed), `x`, `y`, `width`, `height`, `minZoom`, `maxZoom`, `pinned`, `attention`, `hidden`, `color`, `url`, `path`, `host`, `project`, `sessionId`, `externalRef`, `date`, `actions`, `expectedRevision`, `expectedGraphRevision`. Known kinds get default styling: `email`, `appointment`, `todo`, `project`, `task`, `asset`, `plan`, `note`, `repo`, `place`, `server`, `application`, `service`, `secret`, `identity`, `frame` — unknown kinds are accepted and rendered like `identity`. For `secret` nodes, store only names and locations, never secret values.

        Group related nodes with `frame` nodes: a frame renders as a calm background region (`x`, `y`, `width`, `height`) with its title as a small chip; place member nodes on top of it. Frames are visual only — tlbx attaches no containment semantics.

        Actions are stored launch specs the user executes from the canvas: `{"label": "...", "cwd": "...", "command": "codex|claude|opencode|pwsh ./work.ps1|...", "prompt": "...", "sessionName": "..."}`. tlbx launches the command verbatim in a real agent-controlled session, injects exact graph/node context into the optional prompt, and binds the returned session ID to the node. It never interprets the command or work. The older `profile` field remains a compatibility hint only. Actions without a `cwd` launch in the user's configured action default directory.

        Graph mutations are optimistic. Read `graphRevision` and each node's `revision`, send the matching expected revision, and reload/reconcile after HTTP 409. This is what lets many graph-aware agents work safely without last-writer-wins data loss.

        Use `attention`, `hidden`, `minZoom`, `maxZoom`, and `pinned` as agent-published presentation intent. For a whack-a-mole rhythm, publish `hidden: true` when completed context should leave the working view, `attention: true` when work should pop, and zoom bounds when context should remain discoverable only at certain scales. The canvas exposes attention navigation and an explicit hidden-item reveal. tlbx follows these fields exactly; it does not decide which state means complete or urgent.

        Example (a service map — the ontology is yours):

        mtg_node_add ops '{"id":"api","kind":"service","title":"API gateway","state":"healthy","x":100,"y":80}'
        mtg_node_add ops '{"id":"db","kind":"server","title":"postgres01","host":"10.0.0.5","x":100,"y":260}'
        mtg_edge_add ops api db "reads/writes"
        mtg_move ops db 140 300 1
        mtg_context ops db

        Updates keep manual layout: a node update without `x`/`y` never moves the node the user dragged.

        ## Session Topic Hygiene

        Coding agents should keep the session topic aligned with the user's current high-level work area. Use `mt_topic` with a concise 3-6 word topic such as `webshop checkout bugfix` or `api docs cleanup`. Update it when the user shifts to a different work area, but not for every small subplot.

        ## Multi-Repo Git Tracking

        tlbx can track more than one Git repository for the current terminal session. The session cwd repo is automatic; extra repos are ad hoc session bindings and appear as additional Git blocks in the IDE bar.
        Coding agents should add every additional repo they use, inspect, or edit with `mt_repo add <path> target` when that repo is not the session working directory, then run `mt_repo refresh`.

        mt_repo list → mt_repo add "~/repos/lib" target → mt_repo refresh → check the IDE bar Git blocks

        | Command | What it does |
        |---------|-------------|
        | `mt_repo list` / `mt_repo status` | List tracked repos and cached status for the current session |
        | `mt_repo add <path> [role]` | Add another repo, for example `mt_repo add ~/repos/lib target` |
        | `mt_repo refresh [repoRoot]` | Refresh one repo or all tracked repos |
        | `mt_repo remove <repoRoot>` | Remove an extra repo binding; the primary cwd repo stays automatic |

        `mt_repo` bindings are session-scoped and ad hoc. This keeps tlbx showing both repo states side by side in the IDE bar and a compact extra repo line under the sidebar cwd. The cwd repo remains automatic; `mt_repo remove REPO_ROOT` only removes extra bindings.

        ## Tips

        - mt_outline is 10x smaller than mt_query — always start there
        - mt_text is shorter than mt_query SEL --text — use it for page text
        - mt_open attaches the preview without changing the active tlbx session; --activate is the explicit opt-in for a visible switch, and the command fails loudly if the preview never becomes controllable
        - direct execution of the generated helpers accepts both bare command names and documented `mt_*` names, so `status` and `mt_status` both resolve when you run `.tlbx/tlbx_cli.sh` or `.tlbx/tlbx_cli.ps1` directly
        - mt_status reports `state: ready`, `state: waiting`, or `state: ambiguous` so you can tell whether the browser bridge is actually usable
        - Every C# change in the local source loop restarts the source `mt`; wait for the source URL to answer again before trusting browser results from that iteration
        - mt_session prints the current tlbx terminal session ID that tlbx_cli browser commands default to
        - mt_run_isolated detaches child stdin and sends stdout/stderr to separate `.tlbx/runs/<run-id>/` artifacts; never pass it one shell command string
        - mt_context --bash / mt_context --pwsh print export commands for nested shells so child bash/pwsh processes keep the same tlbx session scope
        - mt_topic labels the current ad-hoc session in the sidebar; keep it at 3-6 words and update it when the user's high-level topic shifts
        - mt_preview user1 / mt_preview user2 let one terminal own multiple isolated browser contexts
        - When one tlbx instance is previewing another, the outer tlbx browser tab owns `/ws/state`; the nested preview target alone cannot satisfy browser-control commands
        - mt_tail strips ANSI escape sequences and compresses noisy blank-line runs so supervisor sessions can read clean terminal output
        - mt_redraw performs a temporary PTY geometry pulse when a full-screen console application needs to repaint after foreign output
        - mt_prompt uses tlbx's server-side prompt API so text plus submit happen atomically instead of as two client-side calls
        - mt_prompt is state-aware: bootstrapped workers auto-resume from shell, and shell vs idle prompt vs busy turn should be decided by tlbx, not guessed ad hoc by the supervisor
        - mt_prompt_now is the explicit takeover helper for busy AI terminals when immediate interrupt-first execution is intended
        - mt_slash routes slash commands like `/status` or `/compact` through the same prompt path instead of pasting them manually
        - mt_wake queues a future prompt through the Command Bay queue, so delayed work survives helper reloads and can be canceled from the queue
        - mt_recur uses the same persistent queue for recurring prompts; inspect it with mt_queue and stop it with mt_wake_cancel
        - mt_input_history and its show/replay/delete helpers expose the same session-scoped deterministic Terminal history available in each session's top bar; use them instead of scraping terminal output to recover prior prompts or pasted paths
        - mt_control_plane is the machine-readable operator outlet; use mt_work_add/update, mt_publish_status, and mt_checkpoint to make work and next actions visible without asking tlbx to infer them
        - mt_agent_capabilities reports product-authored feature flags and exact session runtime flags; mt_dispatch acts only on the session IDs you pass and returns a separate accepted/queued/error result for each
        - mt_events is an ordered event feed derived only from explicit control-plane mutations; use its latestSequence cursor instead of parsing terminal output for completion or attention
        - mt_attention gives you a ranked fleet view of which agent-controlled sessions need attention first
        - mt_repo list/add/remove/refresh is the discoverable CLI for session-scoped multi-repo Git tracking; add every additional repo you use that is not the cwd before falling back to ad hoc shell git checks
        - mt_bootstrap creates a fresh agent-controlled worker session, injects `.tlbx`, launches the chosen AI CLI profile, and can immediately send slash commands
        - mt_inspect bundles page, status, and proxy diagnostics into one compact first-look call; mt_proxylog_summary compresses proxy traffic the same way
        - mt_capabilities lists what the browser bridge of this tlbx build actually supports — check it before assuming a command exists
        - mt_preview_reset [url] is the fast recovery move when a named preview has the wrong logged-in user or stale browser state
        - After a tlbx web update, the browser frontend can close while your terminal keeps running in mthost; reopen tlbx from the terminal and run mt_open again for the current preview instead of recreating the session
        - mt_sendkeys plus mt_enter / mt_ctrlc / mt_escape / mt_up / mt_down / mt_left / mt_right are the direct terminal steering helpers
        - mt_submit is more reliable than mt_click on submit buttons (uses JS form.requestSubmit)
        - Chain commands: mt_fill "#a" "x" && mt_fill "#b" "y" && mt_submit
        - If mt_status still shows `state: waiting` after mt_open, treat that as a tlbx browser-attachment bug and inspect mt_proxylog plus mt_log error
        - If mt_status shows `ui clients: 0`, the owning tlbx browser tab is gone; reopen the outer tlbx UI before debugging the preview target itself
        - Browser command failures now print the server error body instead of silently returning nothing
        - Scoped browser commands and status use the same exact preview owner. Focus, visibility, global main-browser selection and newer connections never redirect them; use `mt_claim_preview --browser <browserId>` for handoff.
        - If mt_open returns "No tlbx browser UI is connected", there is no live browser tab attached to /ws/state
        - tmux list-panes shows pane IDs (%0, %1, ...) — use these with send-keys and capture-pane
        """;
}
