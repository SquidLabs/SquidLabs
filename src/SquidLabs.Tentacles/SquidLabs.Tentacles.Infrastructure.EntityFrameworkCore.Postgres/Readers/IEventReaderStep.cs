using System.Data.Common;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>
///     Runs inside a reader's transaction, after the event is read and before the handlers and their DbContext are
///     created. Use it to prepare what they depend on, for example a database setting or a scoped service that holds
///     the current user.
/// </summary>
/// <remarks>It comes from the same scope as the handlers. Don't inject the DbContext: that would create it too early.</remarks>
public interface IEventReaderStep
{
    Task RunAsync(EventReaderStepContext context, CancellationToken cancellationToken);
}

/// <param name="Reader">The reader's name.</param>
/// <param name="Event">The event that is about to be handled.</param>
/// <param name="Connection">The connection the handlers will use.</param>
/// <param name="Transaction">The transaction that the work and the bookmark are committed in.</param>
public sealed record EventReaderStepContext(
    string Reader,
    StoredEvent Event,
    DbConnection Connection,
    DbTransaction Transaction);
