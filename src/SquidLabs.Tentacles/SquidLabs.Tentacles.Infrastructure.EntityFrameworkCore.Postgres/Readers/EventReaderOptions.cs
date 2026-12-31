namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>Settings for the readers of one event log.</summary>
public sealed class EventReaderOptions
{
    /// <summary>How often an idle reader looks for new events. Default 1 second.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>
    ///     The longest wait before a reader tries again after an error. It starts at <see cref="PollInterval" /> and
    ///     doubles. Default 1 minute.
    /// </summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromMinutes(1);
}
