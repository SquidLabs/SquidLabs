namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Inbox;

/// <summary>
///     Records that a handler has processed an event. Written in the same transaction as the handler's own
///     changes, so a redelivered event is skipped. The key is (EventId, Handler).
/// </summary>
public sealed class InboxRecord
{
    public Guid EventId { get; init; }

    /// <summary>The handler's name: its full type name.</summary>
    public required string Handler { get; init; }

    public DateTimeOffset ProcessedAt { get; init; }
}
