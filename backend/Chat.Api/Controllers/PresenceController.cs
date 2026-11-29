using System.Security.Claims;
using Chat.Api.Filters;
using Chat.Infrastructure.Data;
using chat_zalo.Hubs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Chat.Api.Controllers;

[ApiController]
[Authorize]
[ValidateAntiforgeryJson]
[Route("api/presence")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PresenceController(ChatDbContext db, IChatConnectionTracker tracker) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<FriendPresence[]>> Get(CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub"),
                out var userId) || userId == Guid.Empty)
            return Unauthorized();

        var friends = await PresenceVisibility.GetFriendIdsAsync(db, userId, cancellationToken);
        return tracker.GetPresence(friends).Select(status =>
            new FriendPresence(status.UserId, status.IsOnline, status.LastSeenAt)).ToArray();
    }

    // Keep the existing frontend contract. A heartbeat no longer changes presence:
    // only the authenticated SignalR connection lifecycle determines online/offline.
    [HttpPost("heartbeat")]
    public Task<ActionResult<FriendPresence[]>> Heartbeat(CancellationToken cancellationToken) =>
        Get(cancellationToken);

    public sealed record FriendPresence(Guid UserId, bool IsOnline, DateTimeOffset? LastSeenAt);
}
