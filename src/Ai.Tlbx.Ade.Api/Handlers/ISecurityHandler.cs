using Ai.Tlbx.Ade.Server.Models.Auth;
using Ai.Tlbx.Ade.Server.Models.Security;
using Microsoft.AspNetCore.Http;

namespace Ai.Tlbx.Ade.Api.Handlers;

public interface ISecurityHandler
{
    IResult GetSecurityStatus();
    IResult GetApiKeys();
    IResult CreateApiKey(CreateApiKeyRequest request);
    IResult DeleteApiKey(string id);
    IResult GetFirewallStatus();
    IResult AddFirewallRule();
    IResult RemoveFirewallRule();
}
