using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Channels;
using Chat.Application.DTOs.Auth;
using Chat.Domain.Entities;
using Chat.Infrastructure.Data;
using chat_zalo.Hubs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Database.Tests;

// Reuse the existing PostgreSQL 18 fixture, Identity cookie and real SignalR client.
public sealed partial class ChatHubSignalRTests
{
    [Fact]
    public async Task Presence_Tracker_ConcurrentTabs_OnlyFirstAndLastChangeStatus()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var tracker = new ChatConnectionTracker(cache);
        var user = Guid.NewGuid();
        var conversation = Guid.NewGuid();
        var ids = Enumerable.Range(0, 24).Select(i => $"tab-{i}").ToArray();
        Assert.False(Assert.Single(tracker.GetPresence([user])).IsOnline);
        Assert.Null(Assert.Single(tracker.GetPresence([user])).LastSeenAt);

        var opened = await Task.WhenAll(ids.Select(id => Task.Run(() => tracker.AddConnection(id, user))));
        Assert.True(Assert.Single(opened.OfType<PresenceStatus>()).IsOnline);
        Assert.Null(tracker.AddConnection(ids[0], user));
        Assert.Equal(ids.Length, tracker.GetActiveConnectionsForUsers([user]).Count);
        tracker.AddSubscription(ids[0], user, conversation);
        tracker.RemoveSubscription(ids[0], conversation);
        Assert.Empty(tracker.GetActiveConnectionsForConversation(conversation, [user]));
        Assert.True(Assert.Single(tracker.GetPresence([user])).IsOnline);

        var closed = await Task.WhenAll(ids.Select(id => Task.Run(() => tracker.RemoveConnection(id))));
        var offline = Assert.Single(closed.OfType<PresenceStatus>());
        Assert.False(offline.IsOnline);
        Assert.NotNull(offline.LastSeenAt);
        Assert.Equal(offline, Assert.Single(tracker.GetPresence([user])));
        Assert.Null(tracker.RemoveConnection(ids[0]));
        tracker.AddSubscription(ids[0], user, conversation);
        Assert.Empty(tracker.GetActiveConnectionsForConversation(conversation, [user]));
        Assert.Empty(tracker.GetActiveConnectionsForUsers([user]));
        Assert.True(tracker.AddConnection("new-connection", user)!.IsOnline);
        Assert.Null(tracker.RemoveConnection(ids[0]));
        Assert.True(Assert.Single(tracker.GetPresence([user])).IsOnline);
    }

    [Fact]
    public async Task Presence_Tracker_GatesAreIndependentForUsersWithSameOldBucket()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var tracker = new ChatConnectionTracker(cache);
        // These distinct IDs have the same bucket in the previous 64-gate implementation.
        var a = Guid.Parse("00000001-0000-0000-0000-000000000000");
        var b = Guid.Parse("00000041-0000-0000-0000-000000000000");
        Assert.NotEqual(a, b);
        Assert.Equal((uint)a.GetHashCode() % 64u, (uint)b.GetHashCode() % 64u);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var first = await tracker.AcquirePresenceGateAsync(a, timeout.Token);
        var sameUser = tracker.AcquirePresenceGateAsync(a, timeout.Token);
        Assert.False(sameUser.IsCompleted);

        // B must finish acquiring its own gate while A still holds its gate.
        using (await tracker.AcquirePresenceGateAsync(b, timeout.Token))
        {
            Assert.False(sameUser.IsCompleted);
        }

        first.Dispose();
        Task<IDisposable> queued;
        using (await sameUser)
        {
            queued = tracker.AcquirePresenceGateAsync(a, timeout.Token);
            Assert.False(queued.IsCompleted);
            // Cancelling another waiter must not unlock A or invalidate the queued waiter.
            using var cancelled = new CancellationTokenSource();
            var cancelledWaiter = tracker.AcquirePresenceGateAsync(a, cancelled.Token);
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                using var unexpected = await cancelledWaiter;
            });
            Assert.False(queued.IsCompleted);
        }

        using (await queued) { }
        // All prior references have been released; a fresh acquire must work.
        using var again = await tracker.AcquirePresenceGateAsync(a, timeout.Token);
    }

    [Fact]
    public async Task Presence_FriendsReceiveFirstAndLastTransition_MultipleTabsAndReconnect()
    {
        await using var seed = await TestDatabase.CreateAsync();
        var a = await seed.AddUserAsync();
        var b = await seed.AddUserAsync();
        var outsider = await seed.AddUserAsync();
        var pending = await seed.AddUserAsync();
        var blockedByB = await seed.AddUserAsync();
        var blocksB = await seed.AddUserAsync();
        var lateFriend = await seed.AddUserAsync();
        using var factory = CreateFactory();
        await SeedPresenceRelationshipsAsync(factory, b, a, pending, blockedByB, blocksB, lateFriend);

        await using var aTab1 = CreateConnection(factory, a);
        await using var aTab2 = CreateConnection(factory, a);
        await using var bTab1 = CreateConnection(factory, b);
        await using var bTab2 = CreateConnection(factory, b);
        await using var outsideConnection = CreateConnection(factory, outsider);
        await using var pendingConnection = CreateConnection(factory, pending);
        await using var blockedConnection = CreateConnection(factory, blockedByB);
        await using var blockerConnection = CreateConnection(factory, blocksB);
        await using var lateConnection = CreateConnection(factory, lateFriend);

        var aEvents = Channel.CreateUnbounded<JsonElement>();
        var aSecondEvents = Channel.CreateUnbounded<JsonElement>();
        var forbiddenEvents = new ConcurrentQueue<JsonElement>();
        aTab1.On<JsonElement>("PresenceChanged", payload =>
        {
            if (payload.GetProperty("userId").GetGuid() == b) aEvents.Writer.TryWrite(payload);
        });
        aTab2.On<JsonElement>("PresenceChanged", payload =>
        {
            if (payload.GetProperty("userId").GetGuid() == b) aSecondEvents.Writer.TryWrite(payload);
        });
        foreach (var connection in new[] { outsideConnection, pendingConnection, blockedConnection, blockerConnection })
        {
            connection.On<JsonElement>("PresenceChanged", payload =>
            {
                if (payload.GetProperty("userId").GetGuid() == b) forbiddenEvents.Enqueue(payload);
            });
            await connection.StartAsync();
        }
        await aTab1.StartAsync();
        await aTab2.StartAsync();
        var tracker = factory.Services.GetRequiredService<IChatConnectionTracker>();
        await WaitForPresenceCountAsync(tracker, a, 2);
        foreach (var id in new[] { outsider, pending, blockedByB, blocksB })
            await WaitForPresenceCountAsync(tracker, id, 1);

        using var aHttp = PresenceHttpClient(factory, a);
        using var lateHttp = PresenceHttpClient(factory, lateFriend);
        var initial = Assert.Single(await ReadPresenceAsync(aHttp));
        Assert.Equal(b, initial.GetProperty("userId").GetGuid());
        Assert.False(initial.GetProperty("isOnline").GetBoolean());
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("lastSeenAt").ValueKind);

        // No JoinConversation invocation is needed to become online or receive presence.
        await bTab1.StartAsync();
        AssertPresenceEvent(await NextPresenceAsync(aEvents), b, true);
        AssertPresenceEvent(await NextPresenceAsync(aSecondEvents), b, true);
        await bTab2.StartAsync();
        await WaitForPresenceCountAsync(tracker, b, 2);
        await AssertNoPresenceAsync(aEvents, aSecondEvents);

        // A friend opening the app later still gets B's current state via GET.
        await lateConnection.StartAsync();
        await WaitForPresenceCountAsync(tracker, lateFriend, 1);
        var lateSnapshot = Assert.Single(await ReadPresenceAsync(lateHttp));
        AssertPresenceEvent(lateSnapshot, b, true);
        foreach (var id in new[] { outsider, pending, blockedByB, blocksB })
        {
            using var http = PresenceHttpClient(factory, id);
            Assert.DoesNotContain(await ReadPresenceAsync(http), p => p.GetProperty("userId").GetGuid() == b);
        }

        // One tab closes; the remaining tab and a reconnect keep the user online.
        var oldConnection = bTab1.ConnectionId;
        await bTab1.StopAsync();
        await WaitForPresenceCountAsync(tracker, b, 1);
        AssertPresenceEvent(Assert.Single(await ReadPresenceAsync(aHttp)), b, true);
        await AssertNoPresenceAsync(aEvents, aSecondEvents);
        await bTab1.StartAsync();
        await WaitForPresenceCountAsync(tracker, b, 2);
        Assert.NotEqual(oldConnection, bTab1.ConnectionId);
        await AssertNoPresenceAsync(aEvents, aSecondEvents);
        await bTab2.StopAsync();
        await WaitForPresenceCountAsync(tracker, b, 1);
        await AssertNoPresenceAsync(aEvents, aSecondEvents);
        await bTab1.StopAsync();
        var offline = await NextPresenceAsync(aEvents);
        AssertPresenceEvent(offline, b, false);
        AssertPresenceEvent(await NextPresenceAsync(aSecondEvents), b, false);
        var snapshot = Assert.Single(await ReadPresenceAsync(aHttp));
        AssertPresenceEvent(snapshot, b, false);
        Assert.Equal(offline.GetProperty("lastSeenAt").GetDateTimeOffset(), snapshot.GetProperty("lastSeenAt").GetDateTimeOffset());

        // Compatibility heartbeat is a snapshot only, not a fake online signal.
        using var bHttp = PresenceHttpClient(factory, b);
        var csrf = await bHttp.GetFromJsonAsync<CsrfTokenResponse>("/api/auth/csrf");
        Assert.NotNull(csrf);
        bHttp.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf!.Token);
        using var heartbeat = await bHttp.PostAsync("/api/presence/heartbeat", null);
        Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
        Assert.False(Assert.Single(tracker.GetPresence([b])).IsOnline);
        await AssertNoPresenceAsync(aEvents, aSecondEvents);

        await bTab1.StartAsync();
        AssertPresenceEvent(await NextPresenceAsync(aEvents), b, true);
        AssertPresenceEvent(await NextPresenceAsync(aSecondEvents), b, true);
        await bTab1.StopAsync();
        AssertPresenceEvent(await NextPresenceAsync(aEvents), b, false);
        AssertPresenceEvent(await NextPresenceAsync(aSecondEvents), b, false);
        await AssertNoPresenceAsync(aEvents, aSecondEvents);
        Assert.Empty(forbiddenEvents);
        using var anonymous = factory.CreateClient();
        using var response = await anonymous.GetAsync("/api/presence");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Presence_RechecksPermissionsAfterBlockAndUnblock_WithoutReconnectingFriend()
    {
        await using var seed = await TestDatabase.CreateAsync();
        var a = await seed.AddUserAsync();
        var b = await seed.AddUserAsync();
        using var factory = CreateFactory();
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            db.Friendships.Add(PresenceFriendship(a, b, "Accepted"));
            await db.SaveChangesAsync();
        }
        await using var aConnection = CreateConnection(factory, a);
        await using var bConnection = CreateConnection(factory, b);
        var events = Channel.CreateUnbounded<JsonElement>();
        aConnection.On<JsonElement>("PresenceChanged", p =>
        {
            if (p.GetProperty("userId").GetGuid() == b) events.Writer.TryWrite(p);
        });
        await aConnection.StartAsync();
        var tracker = factory.Services.GetRequiredService<IChatConnectionTracker>();
        await WaitForPresenceCountAsync(tracker, a, 1);
        await bConnection.StartAsync();
        AssertPresenceEvent(await NextPresenceAsync(events), b, true);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            db.UserBlocks.Add(new UserBlock { BlockerUserId = a, BlockedUserId = b });
            await db.SaveChangesAsync();
        }
        await bConnection.StopAsync();
        await WaitForPresenceCountAsync(tracker, b, 0);
        // Acquiring the same gate waits for the disconnect publication to finish.
        using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        using (await tracker.AcquirePresenceGateAsync(b, timeout.Token))
        {
            // The previous publication has finished; release before reconnecting B.
        }
        await AssertNoPresenceAsync(events);
        using var http = PresenceHttpClient(factory, a);
        Assert.Empty(await ReadPresenceAsync(http));
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            db.UserBlocks.Remove(new UserBlock { BlockerUserId = a, BlockedUserId = b });
            await db.SaveChangesAsync();
        }
        await bConnection.StartAsync();
        AssertPresenceEvent(await NextPresenceAsync(events), b, true);
    }

    private static Friendship PresenceFriendship(Guid first, Guid second, string status)
    {
        var (low, high) = string.CompareOrdinal(first.ToString("D"), second.ToString("D")) < 0
            ? (first, second) : (second, first);
        return new Friendship { UserLowId = low, UserHighId = high, RequesterUserId = first, Status = status };
    }

    private static async Task SeedPresenceRelationshipsAsync(WebApplicationFactory<Program> factory,
        Guid b, Guid a, Guid pending, Guid blockedByB, Guid blocksB, Guid lateFriend)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
        db.Friendships.AddRange(PresenceFriendship(b, a, "Accepted"), PresenceFriendship(b, pending, "Pending"),
            PresenceFriendship(b, blockedByB, "Accepted"), PresenceFriendship(b, blocksB, "Accepted"),
            PresenceFriendship(b, lateFriend, "Accepted"));
        db.UserBlocks.AddRange(new UserBlock { BlockerUserId = b, BlockedUserId = blockedByB },
            new UserBlock { BlockerUserId = blocksB, BlockedUserId = b });
        await db.SaveChangesAsync();
    }

    private static HttpClient PresenceHttpClient(WebApplicationFactory<Program> factory, Guid userId)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false
        });
        client.DefaultRequestHeaders.Add("Cookie", CreateIdentityCookie(factory, userId));
        return client;
    }

    private static async Task<JsonElement[]> ReadPresenceAsync(HttpClient client) =>
        await client.GetFromJsonAsync<JsonElement[]>("/api/presence")
            ?? throw new InvalidOperationException("Missing presence response.");

    private static async Task WaitForPresenceCountAsync(IChatConnectionTracker tracker, Guid userId, int count)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (tracker.GetActiveConnectionsForUsers([userId]).Count != count)
            await Task.Delay(25, timeout.Token);
    }

    private static async Task<JsonElement> NextPresenceAsync(Channel<JsonElement> channel)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await channel.Reader.ReadAsync(timeout.Token);
    }

    private static async Task AssertNoPresenceAsync(params Channel<JsonElement>[] channels)
    {
        await Task.Delay(350);
        foreach (var channel in channels) Assert.False(channel.Reader.TryRead(out _));
    }

    private static void AssertPresenceEvent(JsonElement payload, Guid userId, bool online)
    {
        Assert.Equal(new[] { "isOnline", "lastSeenAt", "userId" },
            payload.EnumerateObject().Select(p => p.Name).OrderBy(p => p));
        Assert.Equal(userId, payload.GetProperty("userId").GetGuid());
        Assert.Equal(online, payload.GetProperty("isOnline").GetBoolean());
        if (online) Assert.Equal(JsonValueKind.Null, payload.GetProperty("lastSeenAt").ValueKind);
        else Assert.Equal(TimeSpan.Zero, payload.GetProperty("lastSeenAt").GetDateTimeOffset().Offset);
    }
}
