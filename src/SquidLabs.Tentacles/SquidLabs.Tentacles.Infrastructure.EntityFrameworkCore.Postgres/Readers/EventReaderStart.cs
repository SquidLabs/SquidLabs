namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>Where a reader starts the first time it is registered. After that it carries on from its bookmark.</summary>
public enum EventReaderStart
{
    /// <summary>At the first event in the store.</summary>
    Beginning,

    /// <summary>
    ///     At the events saved from now on, including those of a save that is still open while the reader is
    ///     registered.
    /// </summary>
    Now
}
