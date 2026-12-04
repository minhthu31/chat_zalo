using System.Security.Claims;
using Chat.Api.Filters;
using Chat.Application.Interfaces;
using Chat.Application.Services;
using chat_zalo.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Chat.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/conversations/{conversationId}/pins/{messageId}")]
public sealed class PinnedMessageCommandsController(
    IPinnedMessageCommandService pins,
    IChatNotificationService notifications,
    ILogger<PinnedMessageCommandsController> logger) : ControllerBase
{
    [HttpPut]
    [ValidateAntiforgeryJson]
    public Task<IActionResult> Pin(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            conversationId,
            userId => pins.PinAsync(
                userId,
                conversationId,
                messageId,
                cancellationToken));

    [HttpDelete]
    [ValidateAntiforgeryJson]
    public Task<IActionResult> Unpin(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            conversationId,
            userId => pins.UnpinAsync(
                userId,
                conversationId,
                messageId,
                cancellationToken));

    private async Task<IActionResult> ExecuteAsync(Guid conversationId, Func<Guid, Task<bool>> operation)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(new
            {
                code = "UNAUTHORIZED",
                message = "Unable to identify the current user."
            });
        }

        bool changed;
        try
        {
            changed = await operation(userId);
        }
        catch (PinnedMessageServiceException ex)
        {
            return StatusCode(ex.StatusCode, new { code = ex.Code, message = ex.Message });
        }

        if (changed)
        {
            try
            {
                await notifications.NotifyPinnedMessagesChangedAsync(conversationId);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Unable to publish the pin change for conversation {ConversationId}.", conversationId);
            }
        }

        return NoContent();
    }

    private bool TryGetCurrentUserId(out Guid userId)
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        return Guid.TryParse(claim, out userId)
            && userId != Guid.Empty;
    }
}
