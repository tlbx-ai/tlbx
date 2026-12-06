using Ai.Tlbx.Ade.Server.Models.Share;
using Microsoft.AspNetCore.Http;

namespace Ai.Tlbx.Ade.Api.Handlers;

public interface IShareHandler
{
    IResult CreateShareLink(CreateShareLinkRequest request);
    IResult GetActiveShares(int? limit);
    IResult RevokeShare(string grantId);
    IResult ClaimShareLink(ClaimShareRequest request);
    IResult GetShareBootstrap();
}
