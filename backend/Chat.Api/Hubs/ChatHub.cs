using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;
using Chat.Application.Interfaces;
using Chat.Infrastructure.Data;

namespace chat_zalo.Hubs
{
    [Authorize]
    public class ChatHub : Hub
    {
        private readonly ChatDbContext _dbContext;
        private readonly IChatConnectionTracker _tracker;
        private readonly IGroupPermissionService _groupPermissions;
        private readonly ILogger<ChatHub> _logger;

        public ChatHub(
            ChatDbContext dbContext,
            IChatConnectionTracker tracker,
            IGroupPermissionService groupPermissions,
            ILogger<ChatHub> logger)
        {
            _dbContext = dbContext;
            _tracker = tracker;
            _groupPermissions = groupPermissions;
            _logger = logger;
        }

        public async Task JoinConversation(string conversationIdStr)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(conversationIdStr) ||
                    !Guid.TryParse(conversationIdStr, out var conversationId))
                {
                    throw new HubException("Invalid conversation ID format.");
                }

                var userIdStr = Context.User?.FindFirst(ClaimTypes.NameIdentifier)?.Value
                             ?? Context.User?.FindFirst("sub")?.Value;

                if (string.IsNullOrWhiteSpace(userIdStr) || !Guid.TryParse(userIdStr, out var userId))
                {
                    throw new HubException("Unauthorized user.");
                }
var mustChangePassword = await _dbContext.Users
                    .AsNoTracking()
                    .Where(u => u.Id == userId)
                    .Select(u => u.MustChangePassword)
                    .FirstOrDefaultAsync();

                if (mustChangePassword)
                {
                    throw new HubException("PASSWORD_CHANGE_REQUIRED");
                }
                var kind = await _dbContext.Conversations
                    .AsNoTracking()
                    .Where(c => c.Id == conversationId)
                    .Select(c => c.Kind)
                    .FirstOrDefaultAsync();

                if (kind == "Group")
                {
                    var permission = await _groupPermissions.CanJoinRealtimeAsync(conversationId, userId);
                    if (!permission.Allowed)
                    {
                        throw new HubException(permission.ErrorCode!);
                    }
                }
                else
                {
                    var isMember = await _dbContext.ConversationMembers
                        .AsNoTracking()
                        .AnyAsync(cm => cm.ConversationId == conversationId
                                     && cm.UserId == userId
                                     && cm.LeftAt == null);

                    if (!isMember)
                    {
                        throw new HubException("You are not a member of this conversation.");
                    }

                    var blocked = await _dbContext.UserBlocks.AsNoTracking().AnyAsync(b =>
                        b.BlockedUserId == userId && _dbContext.ConversationMembers.Any(peer =>
                            peer.ConversationId == conversationId && peer.UserId == b.BlockerUserId));
                    if (blocked)
                    {
                        throw new HubException("Conversation access denied.");
                    }
                }

                var groupName = conversationId.ToString("D");

                _tracker.AddSubscription(Context.ConnectionId, userId, conversationId);
                await Groups.AddToGroupAsync(Context.ConnectionId, groupName);

            }
            catch (HubException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to join conversation for connection {ConnectionId}", Context.ConnectionId);
                throw new HubException("Không thể tham gia hội thoại. Vui lòng thử lại sau.");
            }
        }

        public async Task LeaveConversation(string conversationIdStr)
        {
            if (string.IsNullOrWhiteSpace(conversationIdStr) ||
                !Guid.TryParse(conversationIdStr, out var conversationId))
            {
                throw new HubException("Invalid conversation ID format.");
            }

            var groupName = conversationId.ToString("D");

            _tracker.RemoveSubscription(Context.ConnectionId, conversationId);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, groupName);
        }

        public override async Task OnConnectedAsync()
        {
            if (!TryGetAuthenticatedUserId(out var userId))
            {
                Context.Abort();
                return;
            }
var mustChangePassword = await _dbContext.Users
                .AsNoTracking()
                .Where(u => u.Id == userId)
                .Select(u => u.MustChangePassword)
                .FirstOrDefaultAsync();

            if (mustChangePassword)
            {
                Context.Abort();
                return;
            }
            await base.OnConnectedAsync();
            using var gate = await _tracker.AcquirePresenceGateAsync(userId);
            var change = _tracker.AddConnection(Context.ConnectionId, userId);
            if (change is not null)
                await PublishPresenceAsync(change);
        }

        public override async Task OnDisconnectedAsync(Exception? exception)
        {
            try
            {
                if (TryGetAuthenticatedUserId(out var userId))
                {
                    // ConnectionAborted is already cancelled here. Cleanup must still run.
                    using var gate = await _tracker.AcquirePresenceGateAsync(userId);
                    var change = _tracker.RemoveConnection(Context.ConnectionId);
                    if (change is not null)
                        await PublishPresenceAsync(change);
                }
            }
            finally
            {
                await base.OnDisconnectedAsync(exception);
            }
        }

        private bool TryGetAuthenticatedUserId(out Guid userId)
        {
            userId = Guid.Empty;
            var principal = Context.User;
            return principal is not null && principal.Identity?.IsAuthenticated == true &&
                Guid.TryParse(principal.FindFirst(ClaimTypes.NameIdentifier)?.Value
                    ?? principal.FindFirst("sub")?.Value, out userId) && userId != Guid.Empty;
        }

        private async Task PublishPresenceAsync(PresenceStatus change)
        {
            try
            {
                var friends = await PresenceVisibility.GetFriendIdsAsync(_dbContext, change.UserId);
                var recipients = _tracker.GetActiveConnectionsForUsers(friends);
                if (recipients.Count > 0)
                    await Clients.Clients(recipients.ToArray()).SendAsync("PresenceChanged", change);
            }
            catch (Exception ex)
            {
                // Presence is best-effort realtime; a failed notification must not break chat.
                // The snapshot endpoint remains the source of truth for reconnect/resync.
                _logger.LogError(ex, "Failed to publish presence for user {UserId}", change.UserId);
            }
        }
    }
}
