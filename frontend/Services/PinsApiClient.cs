using Chat.Client.Models;

namespace Chat.Client.Services;

// Ba endpoint ghim tin nhắn. ApiRequestSender đã lo cookie + X-CSRF-TOKEN cho PUT/DELETE và trả lỗi dạng ApiException;
// mã 204 là thành công nên SendAsync (bản không có kiểu trả về) không cần đọc body.
// GET danh sách ghim: backend nhánh deploy/render-free mới có PUT/DELETE (PinnedMessageCommandsController); GET cùng gốc /pins theo hợp đồng chung, cần kiểm tra lại khi BE có
public class PinsApiClient
{
    private readonly ApiRequestSender _api;

    public PinsApiClient(ApiRequestSender api)
    {
        _api = api;
    }

    public Task<List<PinnedMessageDto>> GetAsync(Guid conversationId) =>
        _api.SendAsync<List<PinnedMessageDto>>(HttpMethod.Get, $"api/conversations/{conversationId}/pins");

    public Task PinAsync(Guid conversationId, Guid messageId) =>
        _api.SendAsync(HttpMethod.Put, $"api/conversations/{conversationId}/pins/{messageId}");

    public Task UnpinAsync(Guid conversationId, Guid messageId) =>
        _api.SendAsync(HttpMethod.Delete, $"api/conversations/{conversationId}/pins/{messageId}");
}
