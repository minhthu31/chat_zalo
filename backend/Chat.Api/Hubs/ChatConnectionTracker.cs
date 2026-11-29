using Chat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace chat_zalo.Hubs
{
    public sealed record PresenceStatus(Guid UserId, bool IsOnline, DateTimeOffset? LastSeenAt);

    public interface IChatConnectionTracker
    {
        Task<IDisposable> AcquirePresenceGateAsync(Guid userId, CancellationToken cancellationToken = default);
        PresenceStatus? AddConnection(string connectionId, Guid userId);
        void AddSubscription(string connectionId, Guid userId, Guid conversationId);
        void RemoveSubscription(string connectionId, Guid conversationId);
        PresenceStatus? RemoveConnection(string connectionId);
        IReadOnlyCollection<string> GetActiveConnectionsForConversation(Guid conversationId, IEnumerable<Guid> activeUserIds);
        IReadOnlyCollection<string> GetActiveConnectionsForUsers(IEnumerable<Guid> userIds);
        PresenceStatus[] GetPresence(IEnumerable<Guid> userIds);
    }

    public class ChatConnectionTracker(IMemoryCache cache) : IChatConnectionTracker
    {
        private sealed record Connection(Guid UserId, HashSet<Guid> Conversations);

        private readonly object _sync = new();
        private readonly Dictionary<string, Connection> _connections = new(StringComparer.Ordinal);
        private readonly Dictionary<Guid, HashSet<string>> _userConnections = new();
        private static readonly TimeSpan LastSeenRetention = TimeSpan.FromDays(30);

        // Each user has an independent async gate. Count both holders and waiters
        // so a gate cannot be removed while another operation still references it.
        private sealed class PresenceGate
        {
            public SemaphoreSlim Semaphore { get; } = new(1, 1);
            public int References { get; set; }
        }

        private readonly object _presenceGateSync = new();
        private readonly Dictionary<Guid, PresenceGate> _presenceGates = new();

        public async Task<IDisposable> AcquirePresenceGateAsync(Guid userId,
            CancellationToken cancellationToken = default)
        {
            PresenceGate gate;
            lock (_presenceGateSync)
            {
                if (!_presenceGates.TryGetValue(userId, out var existing))
                {
                    existing = new PresenceGate();
                    _presenceGates.Add(userId, existing);
                }
                gate = existing;
                gate.References++;
            }

            try
            {
                await gate.Semaphore.WaitAsync(cancellationToken);
            }
            catch
            {
                ReleasePresenceGateReference(userId, gate);
                throw;
            }

            return new PresenceGateLease(this, userId, gate);
        }

        private void ReleasePresenceGateReference(Guid userId, PresenceGate gate)
        {
            lock (_presenceGateSync)
            {
                if (--gate.References == 0)
                {
                    _presenceGates.Remove(userId);
                    gate.Semaphore.Dispose();
                }
            }
        }

        private sealed class PresenceGateLease(ChatConnectionTracker owner, Guid userId,
            PresenceGate gate) : IDisposable
        {
            private ChatConnectionTracker? _owner = owner;

            public void Dispose()
            {
                // A lease may be disposed only once, even if Dispose is called again.
                var currentOwner = Interlocked.Exchange(ref _owner, null);
                if (currentOwner is null) return;

                gate.Semaphore.Release();
                currentOwner.ReleasePresenceGateReference(userId, gate);
            }
        }

        public PresenceStatus? AddConnection(string connectionId, Guid userId)
        {
            lock (_sync)
            {
                if (_connections.ContainsKey(connectionId)) return null;

                _connections.Add(connectionId, new Connection(userId, new HashSet<Guid>()));
                if (!_userConnections.TryGetValue(userId, out var connections))
                {
                    connections = new HashSet<string>(StringComparer.Ordinal);
                    _userConnections.Add(userId, connections);
                }
                connections.Add(connectionId);
                if (connections.Count != 1) return null;

                cache.Remove((typeof(ChatConnectionTracker), userId));
                return new PresenceStatus(userId, true, null);
            }
        }

        public void AddSubscription(string connectionId, Guid userId, Guid conversationId)
        {
            lock (_sync)
            {
                // Only a live, authenticated connection may subscribe; never resurrect a closed one.
                if (_connections.TryGetValue(connectionId, out var entry) && entry.UserId == userId)
                    entry.Conversations.Add(conversationId);
            }
        }

        public void RemoveSubscription(string connectionId, Guid conversationId)
        {
            lock (_sync)
            {
                if (_connections.TryGetValue(connectionId, out var entry))
                    entry.Conversations.Remove(conversationId);
            }
        }

        public PresenceStatus? RemoveConnection(string connectionId)
        {
            lock (_sync)
            {
                if (!_connections.Remove(connectionId, out var entry)) return null;

                var connections = _userConnections[entry.UserId];
                connections.Remove(connectionId);
                if (connections.Count != 0) return null;

                _userConnections.Remove(entry.UserId);
                var now = DateTimeOffset.UtcNow;
                cache.Set((typeof(ChatConnectionTracker), entry.UserId), now, LastSeenRetention);
                return new PresenceStatus(entry.UserId, false, now);
            }
        }

        public IReadOnlyCollection<string> GetActiveConnectionsForConversation(Guid conversationId, IEnumerable<Guid> activeUserIds)
        {
            var activeUsers = activeUserIds.ToHashSet();
            lock (_sync)
            {
                return _connections.Where(pair => activeUsers.Contains(pair.Value.UserId) &&
                        pair.Value.Conversations.Contains(conversationId))
                    .Select(pair => pair.Key).ToArray();
            }
        }

        public IReadOnlyCollection<string> GetActiveConnectionsForUsers(IEnumerable<Guid> userIds)
        {
            lock (_sync)
            {
                var result = new List<string>();
                foreach (var userId in userIds.Distinct())
                {
                    if (_userConnections.TryGetValue(userId, out var connections))
                        result.AddRange(connections);
                }
                return result.ToArray();
            }
        }

        public PresenceStatus[] GetPresence(IEnumerable<Guid> userIds)
        {
            lock (_sync)
            {
                return userIds.Distinct().Select(userId => _userConnections.ContainsKey(userId)
                    ? new PresenceStatus(userId, true, null)
                    : new PresenceStatus(userId, false,
                        cache.TryGetValue<DateTimeOffset>((typeof(ChatConnectionTracker), userId), out var lastSeen)
                            ? lastSeen : (DateTimeOffset?)null)).ToArray();
            }
        }
    }

    // One visibility rule for realtime events and the initial HTTP snapshot.
    internal static class PresenceVisibility
    {
        public static Task<Guid[]> GetFriendIdsAsync(ChatDbContext db, Guid userId,
            CancellationToken cancellationToken = default) => db.Friendships.AsNoTracking()
            .Where(f => f.Status == "Accepted" && (f.UserLowId == userId || f.UserHighId == userId))
            .Select(f => f.UserLowId == userId ? f.UserHighId : f.UserLowId)
            .Where(friend => !db.UserBlocks.Any(b =>
                (b.BlockerUserId == userId && b.BlockedUserId == friend) ||
                (b.BlockerUserId == friend && b.BlockedUserId == userId)))
            .Distinct().ToArrayAsync(cancellationToken);
    }
}
