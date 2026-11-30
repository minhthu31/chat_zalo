namespace Chat.Application.DTOs.Messages;

public sealed record PinnedMessageDto(Guid MessageId, DateTimeOffset PinnedAt, string PreviewText);
