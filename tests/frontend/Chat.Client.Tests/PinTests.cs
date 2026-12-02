using System.Net;
using System.Text;
using Chat.Client.Models;
using Chat.Client.Services;
using Chat.Client.State;
using Xunit;

namespace Chat.Client.Tests;

public sealed class PinTests
{
    [Fact]
    public async Task PutAndDeleteSendCsrfAndAccept204ThenGetReadsPreviewText()
    {
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var seen = new List<(HttpMethod Method, string Path, string? Csrf)>();
        var handler = new FakeHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/auth/csrf")
                return Json(HttpStatusCode.OK, "{\"token\":\"t1\"}");
            request.Headers.TryGetValues("X-CSRF-TOKEN", out var values);
            seen.Add((request.Method, request.RequestUri.AbsolutePath, values?.SingleOrDefault()));
            return request.Method == HttpMethod.Get
                ? Json(HttpStatusCode.OK, $"[{{\"messageId\":\"{message}\",\"previewText\":\"Xin chào\"}}]")
                : new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        var api = new PinsApiClient(new ApiRequestSender(new HttpClient(handler) { BaseAddress = new("http://localhost:5080/") }));

        await api.PinAsync(conversation, message);
        await api.UnpinAsync(conversation, message);
        var pins = await api.GetAsync(conversation);

        Assert.Equal("Xin chào", Assert.Single(pins).PreviewText);
        Assert.Equal(new[] { HttpMethod.Put, HttpMethod.Delete, HttpMethod.Get }, seen.Select(s => s.Method));
        Assert.All(seen.Take(2), s => Assert.Equal("t1", s.Csrf));
        Assert.All(seen, s => Assert.Equal($"/api/conversations/{conversation}/pins" + (s.Method == HttpMethod.Get ? "" : $"/{message}"), s.Path));
    }

    [Fact]
    public async Task PinningReloadsListAndUnpinningRemovesIt()
    {
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var fake = new FakePins();
        var coordinator = new PinCoordinator(fake);

        await coordinator.ToggleAsync(conversation, message);
        Assert.True(coordinator.IsPinned(conversation, message));
        Assert.Equal(1, fake.GetCalls);

        await coordinator.ToggleAsync(conversation, message);
        Assert.False(coordinator.IsPinned(conversation, message));
        Assert.Empty(coordinator.For(conversation));
    }

    [Fact]
    public async Task FailureShowsErrorAndKeepsPreviousList()
    {
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var fake = new FakePins();
        var coordinator = new PinCoordinator(fake);
        await coordinator.ToggleAsync(conversation, message);

        fake.FailNext = new ApiException(403, "GROUP_ACCESS_DENIED", "denied");
        await coordinator.ToggleAsync(conversation, message);

        Assert.NotNull(coordinator.ErrorFor(conversation));
        Assert.True(coordinator.IsPinned(conversation, message));
        Assert.False(coordinator.IsBusy(conversation, message));
    }

    [Fact]
    public async Task SlowResponseOfPreviousConversationNeverShowsInTheNewOne()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var fake = new FakePins();
        fake.Stored[a] = [new PinnedMessageDto(Guid.NewGuid(), "tin của A")];
        fake.Stored[b] = [new PinnedMessageDto(Guid.NewGuid(), "tin của B")];
        var gate = new TaskCompletionSource();
        fake.GateFor = a;
        fake.Gate = gate.Task;
        var coordinator = new PinCoordinator(fake);

        var slowA = coordinator.LoadAsync(a);   // người dùng mở A, phản hồi chậm
        await coordinator.LoadAsync(b);         // rồi chuyển sang B
        gate.SetResult();
        await slowA;

        Assert.Equal("tin của B", Assert.Single(coordinator.For(b)).PreviewText);
        Assert.Equal("tin của A", Assert.Single(coordinator.For(a)).PreviewText);   // chỉ lưu theo hội thoại A, trang vẽ For(selectedId)
    }

    [Fact]
    public async Task OlderLoadOfSameConversationDoesNotOverwriteNewerOne()
    {
        var a = Guid.NewGuid();
        var fake = new FakePins();
        fake.Stored[a] = [new PinnedMessageDto(Guid.NewGuid(), "cũ")];
        var gate = new TaskCompletionSource();
        fake.GateFor = a;
        fake.Gate = gate.Task;
        var coordinator = new PinCoordinator(fake);

        var slow = coordinator.LoadAsync(a);
        fake.Gate = null;
        fake.Stored[a] = [new PinnedMessageDto(Guid.NewGuid(), "mới")];
        await coordinator.LoadAsync(a);
        gate.SetResult();
        await slow;

        Assert.Equal("mới", Assert.Single(coordinator.For(a)).PreviewText);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }

    private sealed class FakePins : IPinnedMessages
    {
        public Dictionary<Guid, List<PinnedMessageDto>> Stored { get; } = [];
        public int GetCalls;
        public ApiException? FailNext;
        public Guid? GateFor;
        public Task? Gate;

        public async Task<List<PinnedMessageDto>> GetAsync(Guid conversationId)
        {
            GetCalls++;
            var snapshot = Stored.GetValueOrDefault(conversationId)?.ToList() ?? [];
            if (Gate is not null && GateFor == conversationId) await Gate;
            return snapshot;
        }

        public Task PinAsync(Guid conversationId, Guid messageId)
        {
            Fail();
            if (!Stored.TryGetValue(conversationId, out var list)) Stored[conversationId] = list = [];
            list.Add(new PinnedMessageDto(messageId, "preview"));
            return Task.CompletedTask;
        }

        public Task UnpinAsync(Guid conversationId, Guid messageId)
        {
            Fail();
            Stored[conversationId].RemoveAll(p => p.MessageId == messageId);
            return Task.CompletedTask;
        }

        private void Fail()
        {
            if (FailNext is null) return;
            var error = FailNext;
            FailNext = null;
            throw error;
        }
    }
}
