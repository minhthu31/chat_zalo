namespace Chat.Application.Interfaces;

public interface IPinnedMessageCommandService
{
    Task<bool> PinAsync(
        Guid currentUserId,
        Guid conversationId,
        Guid messageId,
        CancellationToken cancellationToken = default);

    Task<bool> UnpinAsync(
        Guid currentUserId,
        Guid conversationId,
        Guid messageId,
        CancellationToken cancellationToken = default);
}
