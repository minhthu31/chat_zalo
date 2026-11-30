using Chat.Application.DTOs.Messages;

namespace Chat.Application.Interfaces;

public interface IPinnedMessageQueryService
{
    Task<IReadOnlyList<PinnedMessageDto>> ListAsync(
        Guid currentUserId,
        Guid conversationId,
        CancellationToken cancellationToken = default);
}
