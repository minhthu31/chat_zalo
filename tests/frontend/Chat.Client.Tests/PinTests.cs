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
        await coordinator.LoadAsync(conversation);

        await coordinator.ToggleAsync(conversation, message);
        Assert.True(coordinator.IsPinned(conversation, message));
        Assert.Equal(2, fake.GetCalls);   // 1 lần tải ban đầu + 1 lần tải lại sau PUT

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
        await coordinator.LoadAsync(conversation);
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

    [Fact]
    public async Task ButtonsAreDisabledAndToggleDoesNothingUntilListIsLoaded()
    {
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var fake = new FakePins();
        fake.Stored[conversation] = [new PinnedMessageDto(message, "đã ghim từ trước")];
        var gate = new TaskCompletionSource();
        fake.GateFor = conversation;
        fake.Gate = gate.Task;
        var coordinator = new PinCoordinator(fake);

        var load = coordinator.LoadAsync(conversation);   // GET chưa trả về
        Assert.False(coordinator.IsReady(conversation));
        Assert.True(coordinator.IsLoading(conversation));
        await coordinator.ToggleAsync(conversation, message);   // không được gửi PUT nhầm
        Assert.Equal(0, fake.PinCalls);
        Assert.Equal(0, fake.UnpinCalls);

        gate.SetResult();
        await load;
        Assert.True(coordinator.IsReady(conversation));
        Assert.True(coordinator.IsPinned(conversation, message));
        await coordinator.ToggleAsync(conversation, message);   // giờ mới đúng là bỏ ghim
        Assert.Equal(1, fake.UnpinCalls);
        Assert.Equal(0, fake.PinCalls);
    }

    [Fact]
    public async Task MessageStaysBusyUntilReloadedListArrivesAfterToggle()
    {
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var fake = new FakePins();
        var coordinator = new PinCoordinator(fake);
        await coordinator.LoadAsync(conversation);

        var gate = new TaskCompletionSource();
        fake.GateFor = conversation;
        fake.Gate = gate.Task;                                   // lần tải lại sau PUT sẽ chậm
        var toggle = coordinator.ToggleAsync(conversation, message);
        await Task.Yield();

        Assert.Equal(1, fake.PinCalls);
        Assert.True(coordinator.IsBusy(conversation, message));  // PUT xong nhưng danh sách mới chưa về: vẫn bận
        Assert.False(coordinator.IsReady(conversation));
        Assert.False(coordinator.IsPinned(conversation, message));

        gate.SetResult();
        await toggle;
        Assert.False(coordinator.IsBusy(conversation, message));
        Assert.True(coordinator.IsReady(conversation));
        Assert.True(coordinator.IsPinned(conversation, message)); // nhãn đúng "Bỏ ghim" khi nút bật lại
    }

    [Fact]
    public async Task FailedLoadDisablesButtonsShowsErrorAndRetryRecovers()
    {
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var fake = new FakePins();
        fake.Stored[conversation] = [new PinnedMessageDto(message, "tin ghim")];
        fake.FailGetNext = new ApiException(0, "NETWORK_ERROR", "offline");
        var coordinator = new PinCoordinator(fake);

        await coordinator.LoadAsync(conversation);
        Assert.False(coordinator.IsReady(conversation));
        Assert.True(coordinator.LoadFailed(conversation));
        Assert.NotNull(coordinator.ErrorFor(conversation));
        await coordinator.ToggleAsync(conversation, message);
        Assert.Equal(0, fake.PinCalls + fake.UnpinCalls);

        await coordinator.LoadAsync(conversation);               // người dùng bấm "Thử lại"
        Assert.True(coordinator.IsReady(conversation));
        Assert.False(coordinator.LoadFailed(conversation));
        Assert.Null(coordinator.ErrorFor(conversation));
        Assert.True(coordinator.IsPinned(conversation, message));
    }

    [Fact]
    public async Task ReloadFailureAfterSuccessfulToggleDisablesButtonsInsteadOfShowingOldLabels()
    {
        var conversation = Guid.NewGuid();
        var message = Guid.NewGuid();
        var fake = new FakePins();
        var coordinator = new PinCoordinator(fake);
        await coordinator.LoadAsync(conversation);

        fake.FailGetNext = new ApiException(0, "NETWORK_ERROR", "offline");   // PUT ok, GET sau đó lỗi
        await coordinator.ToggleAsync(conversation, message);

        Assert.Equal(1, fake.PinCalls);
        Assert.False(coordinator.IsBusy(conversation, message));
        Assert.False(coordinator.IsReady(conversation));          // nút không bật lại với nhãn cũ
        Assert.True(coordinator.LoadFailed(conversation));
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
        public int PinCalls;
        public int UnpinCalls;
        public ApiException? FailNext;
        public ApiException? FailGetNext;
        public Guid? GateFor;
        public Task? Gate;

        public async Task<List<PinnedMessageDto>> GetAsync(Guid conversationId)
        {
            GetCalls++;
            if (FailGetNext is not null)
            {
                var error = FailGetNext;
                FailGetNext = null;
                throw error;
            }
            var snapshot = Stored.GetValueOrDefault(conversationId)?.ToList() ?? [];
            if (Gate is not null && GateFor == conversationId) await Gate;
            return snapshot;
        }

        public Task PinAsync(Guid conversationId, Guid messageId)
        {
            PinCalls++;
            Fail();
            if (!Stored.TryGetValue(conversationId, out var list)) Stored[conversationId] = list = [];
            list.Add(new PinnedMessageDto(messageId, "preview"));
            return Task.CompletedTask;
        }

        public Task UnpinAsync(Guid conversationId, Guid messageId)
        {
            UnpinCalls++;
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
