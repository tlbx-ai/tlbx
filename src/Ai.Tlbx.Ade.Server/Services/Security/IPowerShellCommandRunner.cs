namespace Ai.Tlbx.Ade.Server.Services.Security;

public interface IPowerShellCommandRunner
{
    PowerShellCommandResult Run(string script);
}
