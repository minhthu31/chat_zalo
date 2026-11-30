using Chat.Application.DTOs.Messages;
using Chat.Application.Interfaces;
using Chat.Application.Services;
using Chat.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Chat.Infrastructure.Services;

public sealed class PinnedMessageQueryService(
    ChatDbContext db,
    IGroupPermissionService groupPermissions,
    IBlockService blocks) : IPinnedMessageQueryService
{
    public async Task<IReadOnlyList<PinnedMessageDto>> ListAsync(
        Guid currentUserId,
        Guid conversationId,
        CancellationToken cancellationToken = default)
    {
        if (conversationId == Guid.Empty)
            throw new PinnedMessageServiceException(400, "VALIDATION_ERROR", "conversationId must not be empty.");

        var kind = await db.Conversations.Where(c => c.Id == conversationId)
            .Select(c => c.Kind)
            .SingleOrDefaultAsync(cancellationToken)
            ?? throw new PinnedMessageServiceException(404, "NOT_FOUND", "Conversation not found.");

        var member = await db.ConversationMembers.AsNoTracking().SingleOrDefaultAsync(
            m => m.ConversationId == conversationId && m.UserId == currentUserId && m.LeftAt == null,
            cancellationToken) ?? throw AccessDenied();

        var messages = db.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.Seq >= member.JoinedSeq);

        if (kind == "Group")
        {
            var access = await groupPermissions.CanViewMessagesAsync(conversationId, currentUserId, cancellationToken);
            if (!access.Allowed)
                throw AccessDenied();

            messages = messages.Where(m => !db.UserBlocks.Any(b =>
                (b.BlockerUserId == m.SenderUserId && b.BlockedUserId == currentUserId) ||
                (b.BlockerUserId == currentUserId && b.BlockedUserId == m.SenderUserId)));
        }
        else if (kind == "Direct")
        {
            var peerId = await db.DirectConversations
                .Where(d => d.ConversationId == conversationId &&
                    (d.UserLowId == currentUserId || d.UserHighId == currentUserId))
                .Select(d => (Guid?)(d.UserLowId == currentUserId ? d.UserHighId : d.UserLowId))
                .SingleOrDefaultAsync(cancellationToken);

            if (peerId is null || await blocks.HasBlockedAsync(peerId.Value, currentUserId))
                throw AccessDenied();
        }
        else
        {
            throw AccessDenied();
        }

        return await (
            from pin in db.PinnedMessages.AsNoTracking()
            where pin.ConversationId == conversationId
            join message in messages on new { pin.ConversationId, pin.MessageId }
                equals new { message.ConversationId, MessageId = message.Id }
            orderby pin.PinnedAt descending, pin.MessageId
            select new PinnedMessageDto(
                pin.MessageId,
                pin.PinnedAt,
                string.IsNullOrWhiteSpace(message.Body)
                    ? db.MessageAttachments.Where(a => a.MessageId == message.Id)
                        .OrderBy(a => a.StoredFileId)
                        .Select(a => a.StoredFile.FileName)
                        .FirstOrDefault() ?? string.Empty
                    : message.Body))
            .ToListAsync(cancellationToken);
    }

    private static PinnedMessageServiceException AccessDenied() =>
        new(403, "CONVERSATION_ACCESS_DENIED", "You do not have access to this conversation.");
}
