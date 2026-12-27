namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;

/// <summary>Settings for one outbox's dispatcher. Configure them per DbContext in <c>AddOutboxDispatcher</c>.</summary>
public sealed class OutboxDispatcherOptions
{
    /// <summary>How often to look for new messages when nothing wakes the dispatcher. Default 1 second.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Messages claimed per round. Default 50.</summary>
    public int BatchSize { get; set; } = 50;

    /// <summary>
    ///     How long a claim lasts. If a dispatcher dies mid-batch, another one picks the messages up after this.
    ///     Keep it longer than a batch takes. Default 5 minutes.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Attempts before a message is marked failed and left alone. Default 10.</summary>
    public int MaxAttempts { get; set; } = 10;

    /// <summary>Wait before attempt n + 1 after n failures. Default: 2^n seconds, at most 10 minutes.</summary>
    public Func<int, TimeSpan> RetryDelay { get; set; } =
        attempts => TimeSpan.FromSeconds(Math.Min(Math.Pow(2, attempts), 600));

    /// <summary>How long processed messages are kept before cleanup deletes them. Default 7 days.</summary>
    public TimeSpan ProcessedRetention { get; set; } = TimeSpan.FromDays(7);

    /// <summary>
    ///     How long inbox records are kept. Keep it longer than a message can stay unprocessed, or a very late
    ///     redelivery could run a handler twice. Default 30 days.
    /// </summary>
    public TimeSpan InboxRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How often cleanup runs. Default 1 hour.</summary>
    public TimeSpan CleanupInterval { get; set; } = TimeSpan.FromHours(1);
}
