namespace Chat.Client.Models;

// Matches Chat.Api.Hubs.PresenceStatus serialized by SignalR:
// { userId, isOnline, lastSeenAt }.
public sealed record PresenceChangedDto(
    Guid UserId,
    bool IsOnline,
    DateTimeOffset? LastSeenAt
);
