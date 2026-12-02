using Chat.Client.Models;

namespace Chat.Client.Services;

public interface IPinnedMessages
{
    Task<List<PinnedMessageDto>> GetAsync(Guid conversationId);
    Task PinAsync(Guid conversationId, Guid messageId);
    Task UnpinAsync(Guid conversationId, Guid messageId);
}

// Ba endpoint của hợp đồng ghim tin. Nếu hợp đồng chung đặt đường dẫn khác, chỉ cần sửa hai hàm Route bên dưới.
// PUT/DELETE đi qua ApiRequestSender nên tự gắn cookie + X-CSRF-TOKEN; 204 là thành công (không có body).
public sealed class PinsApiClient(ApiRequestSender api) : IPinnedMessages
{
    private static string ListRoute(Guid conversationId) => $"api/conversations/{conversationId}/pins";
    private static string ItemRoute(Guid conversationId, Guid messageId) => $"api/conversations/{conversationId}/pins/{messageId}";

    public Task<List<PinnedMessageDto>> GetAsync(Guid conversationId) =>
        api.SendAsync<List<PinnedMessageDto>>(HttpMethod.Get, ListRoute(conversationId));

    public Task PinAsync(Guid conversationId, Guid messageId) =>
        api.SendAsync(HttpMethod.Put, ItemRoute(conversationId, messageId));

    public Task UnpinAsync(Guid conversationId, Guid messageId) =>
        api.SendAsync(HttpMethod.Delete, ItemRoute(conversationId, messageId));
}
