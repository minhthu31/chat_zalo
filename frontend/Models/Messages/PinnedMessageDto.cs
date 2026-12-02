namespace Chat.Client.Models;

// Một tin đã ghim trong hội thoại (GET /api/conversations/{id}/pins).
// Chỉ MessageId và PreviewText là bắt buộc; các trường còn lại có thì nhận, không có thì để null.
public sealed record PinnedMessageDto(
    Guid MessageId,
    string PreviewText,
    Guid? ConversationId = null,
    Guid? PinnedByUserId = null,
    DateTimeOffset? PinnedAt = null);
