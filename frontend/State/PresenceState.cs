using Chat.Client.Models;
using Chat.Client.Services;

namespace Chat.Client.State;

public sealed class PresenceState(ApiRequestSender api)
{
    private Dictionary<Guid, FriendPresence> _friends = [];
    private readonly Dictionary<Guid, (long Revision, FriendPresence Presence)> _realtimeChanges = [];
    private Guid? _viewer;
    private long _viewerGeneration;
    private long _eventRevision;
    private long _snapshotRequestRevision;

    public event Action? Changed;

    public FriendPresence? Find(Guid userId) => _friends.GetValueOrDefault(userId);

    // Apply a realtime transition immediately. Keep its revision so an in-flight
    // snapshot cannot overwrite this user's newer state when the response arrives.
    public void ApplyPresenceChanged(PresenceChangedDto change)
    {
        if (_viewer is null) return;

        var presence = new FriendPresence(
            change.UserId,
            change.IsOnline,
            change.LastSeenAt
        );

        var revision = ++_eventRevision;
        _realtimeChanges[change.UserId] = (revision, presence);
        _friends[change.UserId] = presence;
        Changed?.Invoke();
    }

    public bool SetViewer(Guid? viewer)
    {
        if (_viewer == viewer) return false;

        _viewer = viewer;
        _viewerGeneration++;
        _snapshotRequestRevision++;
        _eventRevision = 0;
        _realtimeChanges.Clear();
        _friends.Clear();
        Changed?.Invoke();
        return true;
    }

    public async Task RefreshAsync()
    {
        var viewer = _viewer;
        if (viewer is null) return;

        // Only the latest snapshot request may replace the collection. Events received
        // after this request starts are overlaid on its response, per user.
        var requestRevision = ++_snapshotRequestRevision;
        var viewerGeneration = _viewerGeneration;
        var eventRevisionAtStart = _eventRevision;

        try
        {
            var friends = await api.SendAsync<FriendPresence[]>(HttpMethod.Get, "api/presence");

            if (_viewer != viewer ||
                viewerGeneration != _viewerGeneration ||
                requestRevision != _snapshotRequestRevision)
                return;

            var snapshot = friends.ToDictionary(friend => friend.UserId);

            foreach (var (userId, change) in _realtimeChanges)
            {
                if (change.Revision > eventRevisionAtStart)
                    snapshot[userId] = change.Presence;
            }

            _friends = snapshot;

            // Changes at or before the request's start are represented by this
            // authoritative snapshot; retain only events that arrived while it loaded.
            foreach (var userId in _realtimeChanges
                         .Where(pair => pair.Value.Revision <= eventRevisionAtStart)
                         .Select(pair => pair.Key)
                         .ToArray())
            {
                _realtimeChanges.Remove(userId);
            }

            Changed?.Invoke();
        }
        catch (ApiException)
        {
            // A failed refresh must not erase already displayed or realtime state.
            // A later reconnect/retry can request a fresh authoritative snapshot.
        }
    }

    public sealed record FriendPresence(Guid UserId, bool IsOnline, DateTimeOffset? LastSeenAt)
    {
        public string? Label
        {
            get
            {
                if (IsOnline) return "Đang hoạt động";
                if (LastSeenAt is not { } lastSeen) return null;

                var elapsed = DateTimeOffset.UtcNow - lastSeen;
                if (elapsed.TotalDays >= 1) return $"Hoạt động {(int)elapsed.TotalDays} ngày trước";
                if (elapsed.TotalHours >= 1) return $"Hoạt động {(int)elapsed.TotalHours} giờ trước";
                if (elapsed.TotalMinutes >= 1) return $"Hoạt động {(int)elapsed.TotalMinutes} phút trước";
                return "Vừa hoạt động";
            }
        }
    }
}
