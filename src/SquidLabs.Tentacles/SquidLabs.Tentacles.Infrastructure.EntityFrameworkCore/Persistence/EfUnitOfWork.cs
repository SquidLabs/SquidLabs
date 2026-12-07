using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Application.Persistence;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Persistence;

/// <summary>
///     <see cref="IUnitOfWork" /> over a DbContext. EF Core wraps one SaveChanges in a transaction, so aggregate
///     changes and outbox rows commit together.
/// </summary>
public class EfUnitOfWork<TContext>(TContext context) : IUnitOfWork where TContext : DbContext
{
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DbUpdateConcurrencyException e)
        {
            throw new ConcurrencyConflictException(
                "The data was changed by someone else after it was loaded. Reload and try again.", e)
            {
                AggregateTypes = e.Entries.Select(x => x.Metadata.ClrType).Distinct().ToList()
            };
        }
    }
}
