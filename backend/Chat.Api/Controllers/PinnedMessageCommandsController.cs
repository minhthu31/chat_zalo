using System.Security.Claims;
using Chat.Api.Filters;
using Chat.Application.Interfaces;
using Chat.Application.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Chat.Api.Controllers;

[Authorize]
[ApiController]
[Route("api/conversations/{conversationId}/pins/{messageId}")]
public sealed class PinnedMessageCommandsController : ControllerBase
{
    private readonly IPinnedMessageCommandService _pinnedMessageCommandService;

    public PinnedMessageCommandsController(IPinnedMessageCommandService pinnedMessageCommandService)
    {
        _pinnedMessageCommandService = pinnedMessageCommandService;
    }

    [HttpPut]
    [ValidateAntiforgeryJson]
    public Task<IActionResult> Pin(
        [FromRoute] Guid conversationId,
        [FromRoute] Guid messageId,
        CancellationToken cancellationToken) =>
        ExecuteAsync(
            userId => _pinnedMessageCommandService.PinAsync(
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
            userId => _pinnedMessageCommandService.UnpinAsync(
                userId,
                conversationId,
                messageId,
                cancellationToken));

    private async Task<IActionResult> ExecuteAsync(Func<Guid, Task> operation)
    {
        if (!TryGetCurrentUserId(out var userId))
        {
            return Unauthorized(new
            {
                code = "UNAUTHORIZED",
                message = "Unable to identify the current user."
            });
        }

        try
        {
            await operation(userId);
            return NoContent();
        }
        catch (PinnedMessageServiceException ex)
        {
            return StatusCode(ex.StatusCode, new { code = ex.Code, message = ex.Message });
        }
    }

    private bool TryGetCurrentUserId(out Guid userId)
    {
        var claim = User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? User.FindFirstValue("sub");

        return Guid.TryParse(claim, out userId)
            && userId != Guid.Empty;
    }
}
