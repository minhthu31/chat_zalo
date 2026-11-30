namespace Chat.Client.Models;

// Một tin đã ghim của hội thoại (GET .../pinned-messages). previewText là đoạn xem trước do backend rút gọn
public sealed record PinnedMessageDto(Guid MessageId, string PreviewText);
