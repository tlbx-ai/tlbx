namespace Ai.Tlbx.Ade.Server.Services.Elevated;

internal interface ISudoElevation
{
    bool IsAvailable { get; }

    /// <summary>Returns null when sudo accepts the credentials, otherwise sudo's own reason.</summary>
    Task<string?> VerifyAsync(string? password, CancellationToken ct);

    Task<ElevatedExecutionService.ProcessRunOutcome> RunAsync(string? password, SudoCommand command, CancellationToken ct);
}

/// <summary>The snapshot is always the last interpreter argument and is supplied by the root-side runner.</summary>
internal sealed record SudoCommand(
    string Interpreter,
    string[] InterpreterArgs,
    byte[] Script,
    string ScriptExtension,
    string? WorkingDirectory);
