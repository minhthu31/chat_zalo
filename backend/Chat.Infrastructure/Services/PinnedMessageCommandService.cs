using Chat.Application.Interfaces;
using Chat.Application.Services;
using Chat.Domain.Entities;
using Chat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Chat.Infrastructure.Services;

public sealed class PinnedMessageCommandService : IPinnedMessageCommandService
{
    private readonly ChatDbContext _db;
    private readonly IGroupPermissionService _groupPermissions;
    private readonly IBlockService _blockService;

    public PinnedMessageCommandService(
        ChatDbContext db,
        IGroupPermissionService groupPermissions,
        IBlockService blockService)
    {
        _db = db;
        _groupPermissions = groupPermissions;
        _blockService = blockService;
    }

    public async Task PinAsync(
        Guid currentUserId,
        Guid conversationId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await EnsureCanAccessMessageAsync(currentUserId, conversationId, messageId, cancellationToken);

        var now = DateTimeOffset.UtcNow;

        try
        {
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                INSERT INTO "PinnedMessages" ("ConversationId", "MessageId", "PinnedAt")
                VALUES ({conversationId}, {messageId}, {now})
                ON CONFLICT ("ConversationId", "MessageId") DO NOTHING
                """,
                cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw MessageNotFound();
        }
    }

    public async Task UnpinAsync(
        Guid currentUserId,
        Guid conversationId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        await EnsureCanAccessMessageAsync(currentUserId, conversationId, messageId, cancellationToken);

        await _db.PinnedMessages
            .Where(p => p.ConversationId == conversationId && p.MessageId == messageId)
            .ExecuteDeleteAsync(cancellationToken);
    }

    private async Task EnsureCanAccessMessageAsync(
        Guid currentUserId,
        Guid conversationId,
        Guid messageId,
        CancellationToken cancellationToken)
    {
        if (currentUserId == Guid.Empty)
        {
            throw new PinnedMessageServiceException(
                401,
                "UNAUTHORIZED",
                "Unable to identify the current user.");
        }

        if (conversationId == Guid.Empty || messageId == Guid.Empty)
        {
            throw new PinnedMessageServiceException(
                400,
                "VALIDATION_ERROR",
                "conversationId and messageId must not be empty.");
        }

        var conversation = await _db.Conversations
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == conversationId, cancellationToken)
            ?? throw new PinnedMessageServiceException(
                404,
                "NOT_FOUND",
                "Conversation not found.");

        ConversationMember? member;

        if (conversation.Kind == "Group")
        {
            var access = await _groupPermissions.CanViewMessagesAsync(
                conversationId,
                currentUserId,
                cancellationToken);

            member = await _db.ConversationMembers
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    m => m.ConversationId == conversationId
                      && m.UserId == currentUserId
                      && m.LeftAt == null,
                    cancellationToken);

            if (!access.Allowed || member is null)
            {
                throw AccessDenied();
            }
        }
        else if (conversation.Kind == "Direct")
        {
            member = await _db.ConversationMembers
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    m => m.ConversationId == conversationId
                      && m.UserId == currentUserId
                      && m.LeftAt == null,
                    cancellationToken);

            var direct = await _db.DirectConversations
                .AsNoTracking()
                .FirstOrDefaultAsync(
                    d => d.ConversationId == conversationId,
                    cancellationToken);

            if (member is null ||
                direct is null ||
                (direct.UserLowId != currentUserId && direct.UserHighId != currentUserId))
            {
                throw AccessDenied();
            }

            var peerId = direct.UserLowId == currentUserId
                ? direct.UserHighId
                : direct.UserLowId;

            if (await _blockService.HasBlockedAsync(peerId, currentUserId))
            {
                throw AccessDenied();
            }
        }
        else
        {
            throw AccessDenied();
        }

        var message = await _db.Messages
            .AsNoTracking()
            .FirstOrDefaultAsync(
                m => m.Id == messageId && m.ConversationId == conversationId,
                cancellationToken)
            ?? throw MessageNotFound();

        if (message.Seq < member.JoinedSeq)
        {
            throw MessageNotFound();
        }

        if (conversation.Kind == "Group")
        {
            var isBlocked = await _db.UserBlocks
                .AsNoTracking()
                .AnyAsync(
                    b => (b.BlockerUserId == message.SenderUserId && b.BlockedUserId == currentUserId)
                      || (b.BlockerUserId == currentUserId && b.BlockedUserId == message.SenderUserId),
                    cancellationToken);

            if (isBlocked)
            {
                throw MessageNotFound();
            }
        }
    }

    private static PinnedMessageServiceException AccessDenied() =>
        new(403, "CONVERSATION_ACCESS_DENIED", "You do not have access to this conversation.");

    private static PinnedMessageServiceException MessageNotFound() =>
        new(404, "NOT_FOUND", "Message not found.");
}
