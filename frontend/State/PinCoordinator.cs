using Chat.Client.Models;
using Chat.Client.Services;

namespace Chat.Client.State;

// Giữ danh sách tin ghim THEO TỪNG HỘI THOẠI. Trang chỉ vẽ danh sách của hội thoại đang mở (For(selectedId)).
// Nút Ghim/Bỏ ghim chỉ được bật khi IsReady: đã có danh sách hợp lệ từ GET và không còn lần tải nào đang chạy.
// Nhờ vậy tin đã ghim không bao giờ hiện nhầm nút "Ghim" (gửi PUT thay vì DELETE) khi GET chậm hoặc thất bại.
public sealed class PinCoordinator(IPinnedMessages api)
{
    private static readonly IReadOnlyList<PinnedMessageDto> None = [];
    private readonly Dictionary<Guid, IReadOnlyList<PinnedMessageDto>> _pins = [];
    private readonly Dictionary<Guid, string> _errors = [];
    private readonly Dictionary<Guid, int> _versions = [];
    private readonly HashSet<Guid> _loaded = [];       // hội thoại đã có danh sách hợp lệ
    private readonly HashSet<Guid> _loading = [];      // hội thoại đang có lần tải chạy
    private readonly HashSet<Guid> _loadFailed = [];   // lần tải gần nhất thất bại -> cho thử lại
    private readonly HashSet<(Guid Conversation, Guid Message)> _busy = [];
    private int _epoch;   // tăng khi Reset (đăng xuất) để mọi yêu cầu đang bay bị bỏ

    public event Action? Changed;

    public IReadOnlyList<PinnedMessageDto> For(Guid conversationId) => _pins.GetValueOrDefault(conversationId, None);
    public string? ErrorFor(Guid conversationId) => _errors.GetValueOrDefault(conversationId);
    public bool IsPinned(Guid conversationId, Guid messageId) => For(conversationId).Any(p => p.MessageId == messageId);
    public bool IsBusy(Guid conversationId, Guid messageId) => _busy.Contains((conversationId, messageId));
    public bool IsLoading(Guid conversationId) => _loading.Contains(conversationId);
    public bool LoadFailed(Guid conversationId) => _loadFailed.Contains(conversationId);
    public bool IsReady(Guid conversationId) => _loaded.Contains(conversationId) && !_loading.Contains(conversationId);
    public HashSet<Guid> PinnedIds(Guid conversationId) => For(conversationId).Select(p => p.MessageId).ToHashSet();
    public HashSet<Guid> BusyIds(Guid conversationId) => _busy.Where(b => b.Conversation == conversationId).Select(b => b.Message).ToHashSet();

    public void Reset()
    {
        _epoch++;
        _pins.Clear();
        _errors.Clear();
        _versions.Clear();
        _loaded.Clear();
        _loading.Clear();
        _loadFailed.Clear();
        _busy.Clear();
        Changed?.Invoke();
    }

    // Không ném lỗi: lỗi tải ghim chỉ hiện ở khu vực ghim, không làm hỏng chat.
    // Tải thất bại thì danh sách coi như không hợp lệ (nút tắt) và người dùng bấm "Thử lại" để gọi lại hàm này.
    public async Task LoadAsync(Guid conversationId)
    {
        var epoch = _epoch;
        var version = _versions[conversationId] = _versions.GetValueOrDefault(conversationId) + 1;
        _loading.Add(conversationId);
        _loadFailed.Remove(conversationId);
        Changed?.Invoke();
        try
        {
            var items = await api.GetAsync(conversationId);
            if (epoch != _epoch || version != _versions[conversationId]) return;
            _pins[conversationId] = items;
            _loaded.Add(conversationId);
            _errors.Remove(conversationId);
        }
        catch (Exception ex)
        {
            if (epoch != _epoch || version != _versions[conversationId]) return;
            _loaded.Remove(conversationId);
            _pins.Remove(conversationId);
            _loadFailed.Add(conversationId);
            _errors[conversationId] = ex is ApiException apiError ? PinErrors.ToMessage(apiError.Code) : "Chưa tải được tin ghim.";
        }
        _loading.Remove(conversationId);
        Changed?.Invoke();
    }

    // Tin đang ghim thì bỏ ghim, chưa ghim thì ghim. Chỉ chạy khi danh sách đã sẵn sàng.
    // Xong (204) thì tải lại danh sách ghim và GIỮ trạng thái bận của tin đó cho tới khi danh sách mới về.
    public async Task ToggleAsync(Guid conversationId, Guid messageId)
    {
        if (!IsReady(conversationId)) return;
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
