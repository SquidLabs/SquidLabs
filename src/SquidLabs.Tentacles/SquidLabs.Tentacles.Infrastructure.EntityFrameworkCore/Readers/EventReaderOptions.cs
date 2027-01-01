namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>Settings for the readers of one event store.</summary>
public sealed class EventReaderOptions
{
    /// <summary>How often an idle reader looks for new events. Default 1 second.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     The longest wait before a reader tries again after an error that isn't about one event, for example when the
    ///     database can't be reached. It starts at <see cref="PollInterval" /> and doubles. Default 1 minute.
    /// </summary>
    public TimeSpan MaxErrorDelay { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    ///     How long the steps and handlers of one event may take together. After that they are cancelled and the event
    ///     has failed. Must be shorter than the database's own limit for a transaction that waits, which is
    ///     <c>idle_in_transaction_session_timeout</c> in Postgres. Default 30 seconds.
    /// </summary>
    public TimeSpan HandlerTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    ///     The wait before each retry of a record that was set aside. After the last one the record is stopped until
    ///     it is resent. Default: 2 s, 10 s, 30 s, 2 min, 5 min, 15 min, 30 min, 1 h, 2 h.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; set; } =
    [
        TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2),
        TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1),
        TimeSpan.FromHours(2)
    ];

    /// <summary>
    ///     The wait before each retry of an event that was cut off, for example by a lost connection or a deadlock.
    ///     Other new events of its partition key wait too. The time after the last one, the record is set aside. Default: 1 s,
    ///     2 s, 5 s, 10 s, so the fifth time.
    /// </summary>
    public IReadOnlyList<TimeSpan> InterruptedDelays { get; set; } =
        [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)];

    /// <summary>
    ///     A reader with this many failed records in one partition key pauses that key at its next failure. Without keys,
    ///     that is the whole reader. Default 1000.
    /// </summary>
    public int MaxSetAside { get; set; } = 1000;

    /// <summary>
    ///     A reader with this many failed records in all partition keys together pauses all of them at the next failure:
    ///     the handler itself is probably broken. Default 10,000.
    /// </summary>
    public int MaxSetAsideInTotal { get; set; } = 10_000;

    internal void Validate()
    {
        // Timers can't take more.
        var longest = TimeSpan.FromMilliseconds(int.MaxValue);
        if (PollInterval <= TimeSpan.Zero || PollInterval > longest) Fail(nameof(PollInterval));
        if (MaxErrorDelay <= TimeSpan.Zero || MaxErrorDelay > longest) Fail(nameof(MaxErrorDelay));
        if (HandlerTimeout <= TimeSpan.Zero || HandlerTimeout > longest) Fail(nameof(HandlerTimeout));
        if (RetryDelays.Any(d => d < TimeSpan.Zero)) Fail(nameof(RetryDelays));
        if (InterruptedDelays.Any(d => d < TimeSpan.Zero)) Fail(nameof(InterruptedDelays));
        if (MaxSetAside < 1) Fail(nameof(MaxSetAside));
        // Lower would pause every key before one of them gets to its own limit.
        if (MaxSetAsideInTotal < MaxSetAside) Fail(nameof(MaxSetAsideInTotal));
    }

    private static void Fail(string name) =>
        throw new InvalidOperationException($"{nameof(EventReaderOptions)}.{name} is not valid.");
}
