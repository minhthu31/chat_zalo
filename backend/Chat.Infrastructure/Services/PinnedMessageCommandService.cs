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

    public async Task<bool> PinAsync(
        Guid currentUserId,
        Guid conversationId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var conversationKind = await EnsureAccessAndMessageAsync(
            currentUserId,
            conversationId,
            messageId,
            cancellationToken);

        var now = DateTimeOffset.UtcNow;
        int rowsAffected;

        try
        {
            if (conversationKind == "Group")
            {
                rowsAffected = await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO "PinnedMessages" ("ConversationId", "MessageId", "PinnedAt")
                    SELECT {conversationId}, {messageId}, {now}
                    WHERE EXISTS (
                        SELECT 1
                        FROM "ConversationMembers" cm
                        INNER JOIN "GroupConversations" gc
                            ON gc."ConversationId" = cm."ConversationId"
                        INNER JOIN "Messages" m
                            ON m."ConversationId" = cm."ConversationId"
                           AND m."Id" = {messageId}
                        WHERE cm."ConversationId" = {conversationId}
                          AND cm."UserId" = {currentUserId}
                          AND cm."LeftAt" IS NULL
                          AND gc."DeletedAt" IS NULL
                          AND m."Seq" >= cm."JoinedSeq"
                          AND NOT EXISTS (
                              SELECT 1
                              FROM "UserBlocks" ub
                              WHERE (ub."BlockerUserId" = m."SenderUserId" AND ub."BlockedUserId" = {currentUserId})
                                 OR (ub."BlockerUserId" = {currentUserId} AND ub."BlockedUserId" = m."SenderUserId")
                          )
                    )
                    ON CONFLICT ("ConversationId", "MessageId") DO NOTHING
                    """,
                    cancellationToken);
            }
            else if (conversationKind == "Direct")
            {
                rowsAffected = await _db.Database.ExecuteSqlInterpolatedAsync(
                    $"""
                    INSERT INTO "PinnedMessages" ("ConversationId", "MessageId", "PinnedAt")
                    SELECT {conversationId}, {messageId}, {now}
                    WHERE EXISTS (
                        SELECT 1
                        FROM "ConversationMembers" cm
                        INNER JOIN "DirectConversations" dc
                            ON dc."ConversationId" = cm."ConversationId"
                        INNER JOIN "Messages" m
                            ON m."ConversationId" = cm."ConversationId"
                           AND m."Id" = {messageId}
                        WHERE cm."ConversationId" = {conversationId}
                          AND cm."UserId" = {currentUserId}
                          AND cm."LeftAt" IS NULL
                          AND (dc."UserLowId" = {currentUserId} OR dc."UserHighId" = {currentUserId})
                          AND m."Seq" >= cm."JoinedSeq"
                          AND NOT EXISTS (
                              SELECT 1
                              FROM "UserBlocks" ub
                              WHERE ub."BlockerUserId" = CASE
                                      WHEN dc."UserLowId" = {currentUserId} THEN dc."UserHighId"
                                      ELSE dc."UserLowId"
                                  END
                                AND ub."BlockedUserId" = {currentUserId}
                          )
                    )
                    ON CONFLICT ("ConversationId", "MessageId") DO NOTHING
                    """,
                    cancellationToken);
            }
            else
            {
                throw AccessDenied();
            }
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw MessageNotFound();
        }

        if (rowsAffected == 0)
        {
            await EnsureAccessAndMessageAsync(
                currentUserId,
                conversationId,
                messageId,
                cancellationToken);
        }

        return rowsAffected > 0;
    }

    public async Task<bool> UnpinAsync(
        Guid currentUserId,
        Guid conversationId,
        Guid messageId,
        CancellationToken cancellationToken = default)
    {
        var conversationKind = await EnsureAccessAndMessageAsync(
            currentUserId,
            conversationId,
            messageId,
            cancellationToken);

        int rowsAffected;

        if (conversationKind == "Group")
        {
            rowsAffected = await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "PinnedMessages"
                WHERE "ConversationId" = {conversationId}
                  AND "MessageId" = {messageId}
                  AND EXISTS (
                      SELECT 1
                      FROM "ConversationMembers" cm
                      INNER JOIN "GroupConversations" gc
                          ON gc."ConversationId" = cm."ConversationId"
                      INNER JOIN "Messages" m
                          ON m."ConversationId" = cm."ConversationId"
                         AND m."Id" = {messageId}
                      WHERE cm."ConversationId" = {conversationId}
                        AND cm."UserId" = {currentUserId}
                        AND cm."LeftAt" IS NULL
                        AND gc."DeletedAt" IS NULL
                        AND m."Seq" >= cm."JoinedSeq"
                        AND NOT EXISTS (
                            SELECT 1
                            FROM "UserBlocks" ub
                            WHERE (ub."BlockerUserId" = m."SenderUserId" AND ub."BlockedUserId" = {currentUserId})
                               OR (ub."BlockerUserId" = {currentUserId} AND ub."BlockedUserId" = m."SenderUserId")
                        )
                  )
                """,
                cancellationToken);
        }
        else if (conversationKind == "Direct")
        {
            rowsAffected = await _db.Database.ExecuteSqlInterpolatedAsync(
                $"""
                DELETE FROM "PinnedMessages"
                WHERE "ConversationId" = {conversationId}
                  AND "MessageId" = {messageId}
                  AND EXISTS (
                      SELECT 1
                      FROM "ConversationMembers" cm
                      INNER JOIN "DirectConversations" dc
                          ON dc."ConversationId" = cm."ConversationId"
                      INNER JOIN "Messages" m
                          ON m."ConversationId" = cm."ConversationId"
                         AND m."Id" = {messageId}
                      WHERE cm."ConversationId" = {conversationId}
                        AND cm."UserId" = {currentUserId}
                        AND cm."LeftAt" IS NULL
                        AND (dc."UserLowId" = {currentUserId} OR dc."UserHighId" = {currentUserId})
                        AND m."Seq" >= cm."JoinedSeq"
                        AND NOT EXISTS (
                            SELECT 1
                            FROM "UserBlocks" ub
                            WHERE ub."BlockerUserId" = CASE
                                    WHEN dc."UserLowId" = {currentUserId} THEN dc."UserHighId"
                                    ELSE dc."UserLowId"
                                END
                              AND ub."BlockedUserId" = {currentUserId}
                        )
                  )
                """,
                cancellationToken);
        }
        else
        {
            throw AccessDenied();
        }

        if (rowsAffected == 0)
        {
            await EnsureAccessAndMessageAsync(
                currentUserId,
                conversationId,
                messageId,
                cancellationToken);
        }

        return rowsAffected > 0;
    }

    private async Task<string> EnsureAccessAndMessageAsync(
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

        return conversation.Kind;
    }

    private static PinnedMessageServiceException AccessDenied() =>
        new(403, "CONVERSATION_ACCESS_DENIED", "You do not have access to this conversation.");

    private static PinnedMessageServiceException MessageNotFound() =>
        new(404, "NOT_FOUND", "Message not found.");
}
