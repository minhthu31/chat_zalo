using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Chat.Api.Controllers;
using Chat.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Chat.Database.Tests;

public sealed class PinnedMessageCommandsHttpPostgresTests
{
    private sealed class Factory : WebApplicationFactory<PinnedMessageCommandsController>
    {
        private readonly string storagePath = Path.Combine(
            Path.GetTempPath(),
            "chat18a-pin-tests-" + Guid.NewGuid().ToString("N"));

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(storagePath))
            {
                try { Directory.Delete(storagePath, recursive: true); } catch { }
            }
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var cs = Environment.GetEnvironmentVariable("CHAT_TEST_CONNECTION_STRING")
                ?? throw new InvalidOperationException("Set CHAT_TEST_CONNECTION_STRING to a migrated test database.");
            var database = new NpgsqlConnectionStringBuilder(cs).Database ?? "";
            if (!database.Contains("_test", StringComparison.OrdinalIgnoreCase)
                && !database.Contains("_review", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("A dedicated test/review database is required.");
            }

            builder.UseEnvironment("Development")
                .UseSetting("ConnectionStrings:DefaultConnection", cs)
                .UseSetting("ConnectionStrings:ChatDb", cs)
                .UseSetting("FileStorage:RootPath", storagePath);
        }
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();

    private static async Task Error(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var json = await Json(response);
        Assert.Equal(code, json.GetProperty("code").GetString());
    }

    private sealed class Session : IDisposable
    {
        private readonly HttpClient _client;
        public Uri BaseAddress => _client.BaseAddress!;

        public Session(Factory factory)
        {
            _client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            var addresses = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
            _client.BaseAddress = new UriBuilder(addresses.Addresses.Single()) { Host = "localhost" }.Uri;
        }

        public async Task<HttpResponseMessage> Send(
            HttpMethod method,
            string path,
            object? body = null,
            bool csrf = true,
            bool invalidCsrf = false)
        {
            var request = new HttpRequestMessage(method, path);
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }

            if (method != HttpMethod.Get && csrf)
            {
                var token = (await Json(await _client.GetAsync("/api/auth/csrf"))).GetProperty("token").GetString();
                request.Headers.Add("X-CSRF-TOKEN", invalidCsrf ? "invalid" : token);
            }

            return await _client.SendAsync(request);
        }

        public Task<HttpResponseMessage> Pin(Guid conversationId, Guid messageId, bool csrf = true, bool invalidCsrf = false) =>
            Send(HttpMethod.Put, $"/api/conversations/{conversationId}/pins/{messageId}", csrf: csrf, invalidCsrf: invalidCsrf);

        public Task<HttpResponseMessage> Unpin(Guid conversationId, Guid messageId, bool csrf = true, bool invalidCsrf = false) =>
            Send(HttpMethod.Delete, $"/api/conversations/{conversationId}/pins/{messageId}", csrf: csrf, invalidCsrf: invalidCsrf);

        public async Task<Guid> Register()
        {
            var name = "pin" + Guid.NewGuid().ToString("N");
            var register = await Send(HttpMethod.Post, "/api/auth/register", new
            {
                username = name,
                email = name + "@example.com",
                password = "Review123!"
            });
            Assert.Equal(HttpStatusCode.Created, register.StatusCode);
            var id = (await Json(register)).GetProperty("id").GetGuid();

            var login = await Send(HttpMethod.Post, "/api/auth/login", new
            {
                usernameOrEmail = name,
                password = "Review123!"
            });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            return id;
        }

        public async Task BeFriendWith(Session other, Guid otherId)
        {
            var req = await Send(HttpMethod.Post, "/api/friendships", new { targetUserId = otherId });
            Assert.Equal(HttpStatusCode.Created, req.StatusCode);
            var me = (await Json(await Send(HttpMethod.Get, "/api/auth/me"))).GetProperty("id").GetGuid();
            var accept = await other.Send(HttpMethod.Post, $"/api/friendships/{me}/accept");
            Assert.Equal(HttpStatusCode.NoContent, accept.StatusCode);
        }

        public async Task<Guid> SendMessage(Guid conversationId, string body)
        {
            var res = await Send(HttpMethod.Post, $"/api/conversations/{conversationId}/messages", new
            {
                clientMessageId = Guid.NewGuid(),
                body
            });
            Assert.Equal(HttpStatusCode.Created, res.StatusCode);
            return (await Json(res)).GetProperty("id").GetGuid();
        }

        public void Dispose() => _client.Dispose();
    }

    [Fact]
    public async Task AuthCsrfAndRouteValidation_EnforceContract()
    {
        using var factory = new Factory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

        using var a = new Session(factory);
        using var anonymous = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        anonymous.BaseAddress = a.BaseAddress;

        await a.Register();
        var cid = Guid.NewGuid();
        var mid = Guid.NewGuid();

        // 1. Chưa đăng nhập -> 401 UNAUTHORIZED
        await Error(await anonymous.PutAsync($"/api/conversations/{cid}/pins/{mid}", null), HttpStatusCode.Unauthorized, "UNAUTHORIZED");
        await Error(await anonymous.DeleteAsync($"/api/conversations/{cid}/pins/{mid}"), HttpStatusCode.Unauthorized, "UNAUTHORIZED");

        // 2. Thiếu hoặc sai X-CSRF-TOKEN -> 400 INVALID_CSRF_TOKEN
        await Error(await a.Pin(cid, mid, csrf: false), HttpStatusCode.BadRequest, "INVALID_CSRF_TOKEN");
        await Error(await a.Pin(cid, mid, invalidCsrf: true), HttpStatusCode.BadRequest, "INVALID_CSRF_TOKEN");
        await Error(await a.Unpin(cid, mid, csrf: false), HttpStatusCode.BadRequest, "INVALID_CSRF_TOKEN");
        await Error(await a.Unpin(cid, mid, invalidCsrf: true), HttpStatusCode.BadRequest, "INVALID_CSRF_TOKEN");

        // 3. Tham số route không phải Guid -> 400 VALIDATION_ERROR; Guid.Empty -> 400 VALIDATION_ERROR
        await Error(await a.Send(HttpMethod.Put, $"/api/conversations/not-a-guid/pins/{mid}"), HttpStatusCode.BadRequest, "VALIDATION_ERROR");
        await Error(await a.Send(HttpMethod.Delete, $"/api/conversations/{cid}/pins/not-a-guid"), HttpStatusCode.BadRequest, "VALIDATION_ERROR");
        await Error(await a.Pin(Guid.Empty, mid), HttpStatusCode.BadRequest, "VALIDATION_ERROR");
        await Error(await a.Unpin(cid, Guid.Empty), HttpStatusCode.BadRequest, "VALIDATION_ERROR");
    }

    [Fact]
    public async Task GroupPinAndUnpin_Idempotency_Timestamps_AndConcurrency_FollowContract()
    {
        using var factory = new Factory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

        using var admin = new Session(factory);
        using var member = new Session(factory);
        using var member2 = new Session(factory);

        var adminId = await admin.Register();
        var memberId = await member.Register();
        var member2Id = await member2.Register();

        await admin.BeFriendWith(member, memberId);
        await admin.BeFriendWith(member2, member2Id);

        var createGroup = await admin.Send(HttpMethod.Post, "/api/conversations/groups", new
        {
            name = "Pin Group",
            memberIds = new[] { memberId, member2Id }
        });
        Assert.Equal(HttpStatusCode.Created, createGroup.StatusCode);
        var groupId = (await Json(createGroup)).GetProperty("id").GetGuid();

        var msgId = await admin.SendMessage(groupId, "Important announcement");
        var concurrentMsgId = await member.SendMessage(groupId, "Concurrent pin target");

        // 1. Member ghim tin -> 204, DB có đúng 1 dòng PinnedMessages
        Assert.Equal(HttpStatusCode.NoContent, (await member.Pin(groupId, msgId)).StatusCode);

        DateTimeOffset firstPinnedAt;
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            var pin = await db.PinnedMessages.SingleAsync(p => p.ConversationId == groupId && p.MessageId == msgId);
            firstPinnedAt = pin.PinnedAt;
        }

        // 2. Chờ 50ms rồi ghim lặp cùng tin -> 204, DB vẫn chỉ 1 dòng và PinnedAt không đổi
        await Task.Delay(50);
        Assert.Equal(HttpStatusCode.NoContent, (await member2.Pin(groupId, msgId)).StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            var pins = await db.PinnedMessages.Where(p => p.ConversationId == groupId && p.MessageId == msgId).ToListAsync();
            var single = Assert.Single(pins);
            Assert.Equal(firstPinnedAt, single.PinnedAt);
        }

        // 3. Thành viên khác (Admin) bỏ ghim tin đó -> 204, xóa bản ghi PinnedMessages nhưng tin trong Messages còn nguyên
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Unpin(groupId, msgId)).StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            Assert.False(await db.PinnedMessages.AnyAsync(p => p.ConversationId == groupId && p.MessageId == msgId));
            Assert.True(await db.Messages.AnyAsync(m => m.Id == msgId && m.ConversationId == groupId));
        }

        // 4. Bỏ ghim lần 2 cho tin hợp lệ -> vẫn trả 204
        Assert.Equal(HttpStatusCode.NoContent, (await member.Unpin(groupId, msgId)).StatusCode);

        // 5. Ghim lại sau khi bỏ ghim -> 204, có PinnedAt mới lớn hơn PinnedAt cũ
        await Task.Delay(20);
        Assert.Equal(HttpStatusCode.NoContent, (await member.Pin(groupId, msgId)).StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            var repinned = await db.PinnedMessages.SingleAsync(p => p.ConversationId == groupId && p.MessageId == msgId);
            Assert.True(repinned.PinnedAt > firstPinnedAt);
        }

        // 6. Concurrency: dùng Task.WhenAll gửi đồng thời 2 request PUT cho cùng (conversationId, messageId)
        var concurrentResults = await Task.WhenAll(
            admin.Pin(groupId, concurrentMsgId),
            member2.Pin(groupId, concurrentMsgId));
        Assert.All(concurrentResults, res => Assert.Equal(HttpStatusCode.NoContent, res.StatusCode));

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            Assert.Equal(1, await db.PinnedMessages.CountAsync(p => p.ConversationId == groupId && p.MessageId == concurrentMsgId));
        }
    }

    [Fact]
    public async Task GroupAccessScopeJoinedSeqAndBlocks_EnforcePermissionsAndVisibility()
    {
        using var factory = new Factory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

        using var admin = new Session(factory);
        using var a = new Session(factory);
        using var b = new Session(factory);
        using var c = new Session(factory);
        using var lateJoiner = new Session(factory);
        using var leaver = new Session(factory);
        using var outsider = new Session(factory);

        var adminId = await admin.Register();
        var aid = await a.Register();
        var bid = await b.Register();
        var cid = await c.Register();
        var lateJoinerId = await lateJoiner.Register();
        var leaverId = await leaver.Register();
        await outsider.Register();

        foreach (var (user, uid) in new[] { (a, aid), (b, bid), (c, cid), (lateJoiner, lateJoinerId), (leaver, leaverId) })
        {
            await admin.BeFriendWith(user, uid);
        }

        // Tạo 2 nhóm để test nhầm hội thoại
        var group1Res = await admin.Send(HttpMethod.Post, "/api/conversations/groups", new
        {
            name = "Group 1",
            memberIds = new[] { aid, bid, cid, leaverId }
        });
        Assert.Equal(HttpStatusCode.Created, group1Res.StatusCode);
        var group1Id = (await Json(group1Res)).GetProperty("id").GetGuid();

        var group2Res = await admin.Send(HttpMethod.Post, "/api/conversations/groups", new
        {
            name = "Group 2",
            memberIds = new[] { aid }
        });
        Assert.Equal(HttpStatusCode.Created, group2Res.StatusCode);
        var group2Id = (await Json(group2Res)).GetProperty("id").GetGuid();

        // Gửi tin trước khi lateJoiner tham gia
        var msgByA = await a.SendMessage(group1Id, "Message from A (seq 1)");
        var msgByB = await b.SendMessage(group1Id, "Message from B (seq 2)");
        var msgByC = await c.SendMessage(group1Id, "Message from C (seq 3)");
        var otherGroupMsg = await a.SendMessage(group2Id, "Message in Group 2");

        // C ghim tin của A và tin của chính C
        Assert.Equal(HttpStatusCode.NoContent, (await c.Pin(group1Id, msgByA)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.Pin(group1Id, msgByC)).StatusCode);

        // Thêm lateJoiner vào Group 1 sau khi đã có 3 tin (JoinedSeq = 3) -> không được thấy msgByA (seq 1) & msgByB (seq 2)
        var addLateRes = await admin.Send(HttpMethod.Post, $"/api/conversations/{group1Id}/members", new { userId = lateJoinerId });
        Assert.Equal(HttpStatusCode.Created, addLateRes.StatusCode);

        // Leaver rời nhóm
        Assert.Equal(HttpStatusCode.NoContent, (await leaver.Send(HttpMethod.Post, $"/api/conversations/{group1Id}/leave")).StatusCode);

        // 1. Người ngoài nhóm hoặc thành viên đã rời nhóm gọi PUT/DELETE -> 403 CONVERSATION_ACCESS_DENIED
        await Error(await outsider.Pin(group1Id, msgByC), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");
        await Error(await outsider.Unpin(group1Id, msgByC), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");
        await Error(await leaver.Pin(group1Id, msgByC), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");
        await Error(await leaver.Unpin(group1Id, msgByC), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");

        // 2. conversationId không tồn tại -> 404 NOT_FOUND
        await Error(await a.Pin(Guid.NewGuid(), msgByA), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await a.Unpin(Guid.NewGuid(), msgByA), HttpStatusCode.NotFound, "NOT_FOUND");

        // 3. messageId không tồn tại hoặc thuộc hội thoại khác -> 404 NOT_FOUND
        await Error(await a.Pin(group1Id, Guid.NewGuid()), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await a.Unpin(group1Id, Guid.NewGuid()), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await a.Pin(group1Id, otherGroupMsg), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await a.Unpin(group1Id, otherGroupMsg), HttpStatusCode.NotFound, "NOT_FOUND");

        // 4. Thành viên mới vào nhóm (message.Seq < JoinedSeq) gọi PUT/DELETE (kể cả khi đã được ghim) -> 404 NOT_FOUND và không xóa bản ghi ghim
        await Error(await lateJoiner.Pin(group1Id, msgByB), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await lateJoiner.Unpin(group1Id, msgByA), HttpStatusCode.NotFound, "NOT_FOUND");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            Assert.True(await db.PinnedMessages.AnyAsync(p => p.ConversationId == group1Id && p.MessageId == msgByA));
        }

        // 5. Trong Group: A chặn B -> cả A và B gọi PUT/DELETE lên tin của đối phương đều trả 404 NOT_FOUND (không xóa ghim do C tạo), nhưng vẫn ghim/bỏ ghim được tin của C
        Assert.Equal(HttpStatusCode.NoContent, (await a.Send(HttpMethod.Put, $"/api/blocks/{bid}")).StatusCode);

        await Error(await a.Pin(group1Id, msgByB), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await a.Unpin(group1Id, msgByB), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await b.Pin(group1Id, msgByA), HttpStatusCode.NotFound, "NOT_FOUND");
        await Error(await b.Unpin(group1Id, msgByA), HttpStatusCode.NotFound, "NOT_FOUND");

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ChatDbContext>();
            Assert.True(await db.PinnedMessages.AnyAsync(p => p.ConversationId == group1Id && p.MessageId == msgByA));
        }

        // A và B vẫn ghim/bỏ ghim được tin của C
        Assert.Equal(HttpStatusCode.NoContent, (await a.Unpin(group1Id, msgByC)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await b.Pin(group1Id, msgByC)).StatusCode);

        // 6. Nhóm đã giải tán gọi PUT/DELETE -> 403 CONVERSATION_ACCESS_DENIED
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Send(HttpMethod.Delete, $"/api/conversations/{group1Id}")).StatusCode);
        await Error(await a.Pin(group1Id, msgByC), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");
        await Error(await a.Unpin(group1Id, msgByC), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");
    }

    [Fact]
    public async Task DirectPinAndUnpin_AllowsFriendsAndUnfriended_EnforcesBlockRules()
    {
        using var factory = new Factory();
        factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

        using var a = new Session(factory);
        using var b = new Session(factory);
        using var outsider = new Session(factory);

        var aid = await a.Register();
        var bid = await b.Register();
        await outsider.Register();

        await a.BeFriendWith(b, bid);

        var createDirect = await a.Send(HttpMethod.Post, "/api/conversations/direct", new { targetUserId = bid });
        Assert.Equal(HttpStatusCode.Created, createDirect.StatusCode);
        var directId = (await Json(createDirect)).GetProperty("id").GetGuid();

        var msgId = await a.SendMessage(directId, "Direct hello");

        // Outsider bị 403 CONVERSATION_ACCESS_DENIED
        await Error(await outsider.Pin(directId, msgId), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");

        // 1. Hai bạn bè đều ghim và bỏ ghim được (204)
        Assert.Equal(HttpStatusCode.NoContent, (await a.Pin(directId, msgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await b.Unpin(directId, msgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await b.Pin(directId, msgId)).StatusCode);

        // 2. Sau khi hủy kết bạn vẫn xem được lịch sử nên vẫn ghim/bỏ ghim được (204)
        Assert.Equal(HttpStatusCode.NoContent, (await a.Send(HttpMethod.Delete, $"/api/friendships/{bid}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await b.Unpin(directId, msgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.Pin(directId, msgId)).StatusCode);

        // 3. A chặn B trong Direct: A (người chặn) vẫn ghim/bỏ ghim được (204); B (người bị chặn) bị 403 CONVERSATION_ACCESS_DENIED
        Assert.Equal(HttpStatusCode.NoContent, (await a.Send(HttpMethod.Put, $"/api/blocks/{bid}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await a.Unpin(directId, msgId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.Pin(directId, msgId)).StatusCode);

        await Error(await b.Pin(directId, msgId), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");
        await Error(await b.Unpin(directId, msgId), HttpStatusCode.Forbidden, "CONVERSATION_ACCESS_DENIED");
    }
}
