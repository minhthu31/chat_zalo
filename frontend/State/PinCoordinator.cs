using Chat.Client.Models;
using Chat.Client.Services;

namespace Chat.Client.State;

// Giữ danh sách tin ghim THEO TỪNG HỘI THOẠI. Trang chỉ vẽ danh sách của hội thoại đang mở (For(selectedId)),
// và mỗi lần tải có số phiên bản riêng: phản hồi cũ về muộn (do người dùng đã chuyển hội thoại hoặc tải lại) bị bỏ.
public sealed class PinCoordinator(IPinnedMessages api)
{
    private static readonly IReadOnlyList<PinnedMessageDto> None = [];
    private readonly Dictionary<Guid, IReadOnlyList<PinnedMessageDto>> _pins = [];
    private readonly Dictionary<Guid, string> _errors = [];
    private readonly Dictionary<Guid, int> _versions = [];
    private readonly HashSet<(Guid Conversation, Guid Message)> _busy = [];
    private int _epoch;   // tăng khi Reset (đăng xuất) để mọi yêu cầu đang bay bị bỏ

    public event Action? Changed;

    public IReadOnlyList<PinnedMessageDto> For(Guid conversationId) => _pins.GetValueOrDefault(conversationId, None);
    public string? ErrorFor(Guid conversationId) => _errors.GetValueOrDefault(conversationId);
    public bool IsPinned(Guid conversationId, Guid messageId) => For(conversationId).Any(p => p.MessageId == messageId);
    public bool IsBusy(Guid conversationId, Guid messageId) => _busy.Contains((conversationId, messageId));
    public HashSet<Guid> PinnedIds(Guid conversationId) => For(conversationId).Select(p => p.MessageId).ToHashSet();
    public HashSet<Guid> BusyIds(Guid conversationId) => _busy.Where(b => b.Conversation == conversationId).Select(b => b.Message).ToHashSet();

    public void Reset()
    {
        _epoch++;
        _pins.Clear();
        _errors.Clear();
        _versions.Clear();
        _busy.Clear();
        Changed?.Invoke();
    }

    // Không ném lỗi: lỗi tải ghim chỉ hiện ở khu vực ghim, không làm hỏng chat
    public async Task LoadAsync(Guid conversationId)
    {
        var epoch = _epoch;
        var version = _versions[conversationId] = _versions.GetValueOrDefault(conversationId) + 1;
        try
        {
            var items = await api.GetAsync(conversationId);
            if (epoch != _epoch || version != _versions[conversationId]) return;
            _pins[conversationId] = items;
            _errors.Remove(conversationId);
        }
        catch (Exception ex)
        {
            if (epoch != _epoch || version != _versions[conversationId]) return;
            _errors[conversationId] = ex is ApiException api1 ? PinErrors.ToMessage(api1.Code) : "Chưa tải được tin ghim.";
        }
        Changed?.Invoke();
    }

    // Tin đang ghim thì bỏ ghim, chưa ghim thì ghim. Xong (204) tải lại danh sách ghim của hội thoại.
    public async Task ToggleAsync(Guid conversationId, Guid messageId)
    {
        if (!_busy.Add((conversationId, messageId))) return;
        var epoch = _epoch;
        var unpin = IsPinned(conversationId, messageId);
        _errors.Remove(conversationId);
        Changed?.Invoke();
        try
        {
            if (unpin) await api.UnpinAsync(conversationId, messageId);
            else await api.PinAsync(conversationId, messageId);
            if (epoch != _epoch) return;
            _busy.Remove((conversationId, messageId));
            await LoadAsync(conversationId);
        }
        catch (Exception ex)
        {
            if (epoch != _epoch) return;
            _errors[conversationId] = ex is ApiException apiError ? PinErrors.ToMessage(apiError.Code, unpin) : (unpin ? "Không bỏ ghim được tin nhắn." : "Không ghim được tin nhắn.");
        }
        finally
        {
            if (epoch == _epoch) _busy.Remove((conversationId, messageId));
        }
        if (epoch == _epoch) Changed?.Invoke();
    }
}
