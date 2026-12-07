using System.Text;
using System.Text.RegularExpressions;

using Ai.Tlbx.Ade.Server.Services.Sessions;
using System.Globalization;

namespace Ai.Tlbx.Ade.Server.Services.Tmux.Commands;

/// <summary>
/// Handles: send-keys, display-message, capture-pane
/// </summary>
public sealed partial class IoCommands
{
    private readonly TtyHostSessionManager _sessionManager;
    private readonly TmuxTargetResolver _targetResolver;
    private readonly TmuxFormatter _formatter;

    public IoCommands(
        TtyHostSessionManager sessionManager,
        TmuxTargetResolver targetResolver,
        TmuxFormatter formatter)
    {
        _sessionManager = sessionManager;
        _targetResolver = targetResolver;
        _formatter = formatter;
    }

    /// <summary>
    /// Send key input to a pane. Supports named keys, control keys, and literal text.
    /// </summary>
    public async Task<TmuxResult> SendKeysAsync(
        TmuxCommandParser.ParsedCommand cmd,
        string? callerPaneId,
        CancellationToken ct)
    {
        var target = cmd.GetFlag("-t");
        var literal = cmd.HasFlag("-l");
        var sessionId = _targetResolver.ResolveToSessionId(target, callerPaneId);

        if (sessionId is null)
        {
            return TmuxResult.Fail("can't find pane\n");
        }

        if (cmd.Positional.Count == 0)
        {
            return TmuxResult.Ok();
        }

        var keys = cmd.Positional;

        if (!literal && keys.Count >= 2)
        {
            var text = keys[0];
            if (BashEnvVarPattern().IsMatch(text))
            {
                var shellType = _sessionManager.GetSession(sessionId)?.ShellType;
                var translated = TranslateBashEnvVars(text, shellType);
                if (translated is not null)
                {
                    TmuxLog.Info($"bash→{shellType}: {translated}");
                    keys = new List<string>(keys) { [0] = translated };
                }
            }
        }

        var data = TmuxKeyTranslator.TranslateKeys(keys, literal);
        await _sessionManager.SendInputAsync(sessionId, data, ct).ConfigureAwait(false);
        return TmuxResult.Ok();
    }

    [GeneratedRegex(@"(?:^|&&\s*)(?:env\s+)?[A-Z_][A-Z0-9_]*=\S+", RegexOptions.None, 1000)]
    private static partial Regex BashEnvVarPattern();

    [GeneratedRegex(@"^([A-Z_][A-Z0-9_]*)=(\S+)\s*", RegexOptions.None, 1000)]
    private static partial Regex LeadingEnvVarPattern();

    internal static string? TranslateBashEnvVars(string commandLine, string? shellType)
    {
        return shellType switch
        {
            "Pwsh" or "PowerShell" => TranslateForPowerShell(commandLine),
            "Cmd" => TranslateForCmd(commandLine),
            _ => null // Bash/Zsh: no translation needed
        };
    }

    internal static string TranslateForPowerShell(string commandLine)
    {
        var segments = commandLine.Split(" && ");
        var result = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            result.Add(TranslateSegmentForPowerShell(segment));
        }

        return string.Join("; ", result);
    }

    private static string TranslateSegmentForPowerShell(string segment)
    {
        var remaining = segment.TrimStart();

        // Strip `env` prefix (bash utility for setting env vars)
        if (remaining.StartsWith("env ", StringComparison.Ordinal))
        {
            remaining = remaining[4..].TrimStart();
        }

        if (!LeadingEnvVarPattern().IsMatch(remaining))
        {
            return segment;
        }

        var sb = new StringBuilder();
        var match = LeadingEnvVarPattern().Match(remaining);

        while (match.Success)
        {
            sb.Append($"$env:{match.Groups[1].Value}='{match.Groups[2].Value}'; ");
            remaining = remaining[match.Length..].TrimStart();
            match = LeadingEnvVarPattern().Match(remaining);
        }

        if (remaining.Length > 0 && (remaining[0] is '\'' or '"'))
        {
            sb.Append("& ");
        }

        sb.Append(remaining);
        return sb.ToString();
    }

    internal static string TranslateForCmd(string commandLine)
    {
        var segments = commandLine.Split(" && ");
        var result = new List<string>(segments.Length);

        foreach (var segment in segments)
        {
            result.Add(TranslateSegmentForCmd(segment));
        }

        return string.Join("&&", result);
    }

    private static string TranslateSegmentForCmd(string segment)
    {
        var remaining = segment.TrimStart();

        // Strip `env` prefix (bash utility for setting env vars)
        if (remaining.StartsWith("env ", StringComparison.Ordinal))
        {
            remaining = remaining[4..].TrimStart();
        }

        if (!LeadingEnvVarPattern().IsMatch(remaining))
        {
            return segment;
        }

        var sb = new StringBuilder();
        var match = LeadingEnvVarPattern().Match(remaining);

        while (match.Success)
        {
            sb.Append($"set \"{match.Groups[1].Value}={match.Groups[2].Value}\"&& ");
            remaining = remaining[match.Length..].TrimStart();
            match = LeadingEnvVarPattern().Match(remaining);
        }

        sb.Append(remaining);
        return sb.ToString();
    }

    /// <summary>
    /// Evaluate and return a tmux format string against session state.
    /// </summary>
    public TmuxResult DisplayMessage(TmuxCommandParser.ParsedCommand cmd, string? callerPaneId)
    {
        var target = cmd.GetFlag("-t");
        var sessionId = _targetResolver.ResolveToSessionId(target, callerPaneId);

        var message = cmd.Positional.Count > 0 ? cmd.Positional[0] : "";

        if (string.IsNullOrEmpty(message))
        {
            return TmuxResult.Ok("\n");
        }

        var sessions = _sessionManager.GetSessionList().Sessions;
        var session = sessions.FirstOrDefault(s => s.Id == sessionId) ?? sessions.FirstOrDefault();
        if (session is null)
        {
            return TmuxResult.Ok($"{message}\n");
        }

        var isActive = session.Id == _targetResolver.ResolveCallerSessionId(callerPaneId);
        var evaluated = _formatter.Evaluate(message, session, isActive);
        return TmuxResult.Ok($"{evaluated}\n");
    }

    /// <summary>
    /// Capture the terminal buffer contents from a pane. Supports -S/-E line range.
    /// </summary>
    public async Task<TmuxResult> CapturePaneAsync(
        TmuxCommandParser.ParsedCommand cmd,
        string? callerPaneId,
        CancellationToken ct)
    {
        var target = cmd.GetFlag("-t");
        var sessionId = _targetResolver.ResolveToSessionId(target, callerPaneId);

        if (sessionId is null)
        {
            return TmuxResult.Fail("can't find pane\n");
        }

        var snapshot = await _sessionManager.GetBufferAsync(sessionId, ct: ct).ConfigureAwait(false);
        if (snapshot is null)
        {
            return TmuxResult.Fail("can't get buffer\n");
        }

        var text = Encoding.UTF8.GetString(snapshot.Data);

        var startStr = cmd.GetFlag("-S");
        var endStr = cmd.GetFlag("-E");

        if (startStr is not null || endStr is not null)
        {
            var lines = text.Split('\n');

            var startLine = 0;
            if (startStr is not null && int.TryParse(startStr, CultureInfo.InvariantCulture, out var s))
            {
                startLine = s < 0 ? Math.Max(0, lines.Length + s) : s;
            }

            var endLine = lines.Length - 1;
            if (endStr is not null && int.TryParse(endStr, CultureInfo.InvariantCulture, out var e))
            {
                endLine = e < 0 ? lines.Length + e : e;
            }

            startLine = Math.Clamp(startLine, 0, lines.Length - 1);
            endLine = Math.Clamp(endLine, startLine, lines.Length - 1);

            text = string.Join('\n', lines[startLine..(endLine + 1)]);
        }

        return TmuxResult.Ok(text);
    }
}
