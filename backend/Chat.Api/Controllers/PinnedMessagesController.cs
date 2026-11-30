using System.Security.Claims;
using Chat.Application.DTOs.Messages;
using Chat.Application.Interfaces;
using Chat.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Chat.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/conversations/{conversationId}/pins")]
public sealed class PinnedMessagesController(IPinnedMessageQueryService pins) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<PinnedMessageDto>>> List(
        [FromRoute] Guid conversationId,
        CancellationToken cancellationToken)
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub");
        if (!Guid.TryParse(claim, out var userId) || userId == Guid.Empty)
            return Unauthorized(new { code = "UNAUTHORIZED", message = "Unable to identify the current user." });

        try
        {
            return Ok(await pins.ListAsync(userId, conversationId, cancellationToken));
        }
        catch (PinnedMessageServiceException ex)
        {
            return StatusCode(ex.StatusCode, new { code = ex.Code, message = ex.Message });
        }
    }
}
