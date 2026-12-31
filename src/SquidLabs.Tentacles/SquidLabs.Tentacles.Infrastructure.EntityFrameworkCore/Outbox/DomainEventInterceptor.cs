using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>
///     On every SaveChanges: bumps the version of each changed aggregate (optimistic concurrency) and stores its
///     domain events as <typeparamref name="TRecord" /> rows, all inside the same transaction as the aggregate's own
///     changes. Events are cleared from the aggregates only after the save succeeds; if it fails, the rows are
///     discarded and the events stay on the aggregates.
/// </summary>
public abstract class DomainEventInterceptor<TRecord> : SaveChangesInterceptor where TRecord : class
{
    /// <summary>Builds the row for one event.</summary>
    protected abstract TRecord CreateRecord(EntityEntry<IAggregateRoot> aggregate, IDomainEvent domainEvent);

    /// <summary>The id of the event a row was made from.</summary>
    protected abstract Guid GetEventId(TRecord record);

    /// <summary>Called before an aggregate's events are stored. Throw to reject the save.</summary>
    protected virtual void Validate(EntityEntry<IAggregateRoot> aggregate)
    {
    }

    /// <summary>Called after a successful save.</summary>
    protected virtual void OnSaved()
    {
    }

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is not null) BeforeSave(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null) BeforeSave(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is not null) AfterSave(eventData.Context);
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null) AfterSave(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is not null) OnFailed(eventData.Context);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null) OnFailed(eventData.Context);
        return Task.CompletedTask;
    }

    // EF Core reports optimistic-concurrency failures here rather than through SaveChangesFailed.
    public override InterceptionResult ThrowingConcurrencyException(ConcurrencyExceptionEventData eventData,
        InterceptionResult result)
    {
        if (eventData.Context is not null) OnFailed(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult> ThrowingConcurrencyExceptionAsync(
        ConcurrencyExceptionEventData eventData, InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null) OnFailed(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void BeforeSave(DbContext context)
    {
        try
        {
            StoreEvents(context);
        }
        catch
        {
            // EF Core doesn't report a failure from here through SaveChangesFailed.
            OnFailed(context);
            throw;
        }
    }

    private void StoreEvents(DbContext context)
    {
        // Detect changes first so a root that was only mutated in memory shows up as Modified.
        context.ChangeTracker.DetectChanges();

        foreach (var entry in context.ChangeTracker.Entries<IAggregateRoot>().ToList())
        {
            var aggregate = entry.Entity;
            var changed = entry.State == EntityState.Modified || aggregate.DomainEvents.Count > 0 ||
                          HasChangedOwnedData(entry);

            if (entry.State is EntityState.Modified or EntityState.Unchanged && changed)
                BumpVersion(entry);

            if (entry.State == EntityState.Deleted) continue;

            if (aggregate.DomainEvents.Count > 0) Validate(entry);
            foreach (var domainEvent in aggregate.DomainEvents)
            {
                var id = domainEvent.EventId;
                // SaveChanges may be retried after a failure we didn't see; never add the same event twice.
                if (context.ChangeTracker.Entries<TRecord>().Any(e => GetEventId(e.Entity) == id)) continue;

                context.Set<TRecord>().Add(CreateRecord(entry, domainEvent));
            }
        }
    }

    /// <summary>
    ///     True when an owned type of the aggregate (for example a jsonb document mapped with <c>ToJson</c>) was
    ///     added, changed or removed, even though the root row itself is unchanged.
    /// </summary>
    private static bool HasChangedOwnedData(EntityEntry entry)
    {
        foreach (var navigation in entry.Navigations)
        {
            if (navigation.Metadata is not INavigation { ForeignKey.IsOwnership: true, IsOnDependent: false })
                continue;

            IEnumerable<object> targets = navigation switch
            {
                ReferenceEntry { CurrentValue: { } value } => [value],
                CollectionEntry { CurrentValue: { } values } => values.Cast<object>(),
                _ => []
            };

            foreach (var target in targets)
            {
                var targetEntry = entry.Context.Entry(target);
                if (targetEntry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted ||
                    HasChangedOwnedData(targetEntry))
                    return true;
            }
        }

        return false;
    }

    private static void BumpVersion(EntityEntry<IAggregateRoot> entry)
    {
        var version = entry.Property(nameof(IAggregateRoot.Version));
        // Always derive the new version from the original, never from IsModified or the current value.
        // That bumps once per save even if SavingChanges runs again on retry, and it still bumps after a
        // conflict is resolved by refreshing the original values (Version then looks modified, because the
        // stale current value differs from the new original, but it has not been bumped).
        version.CurrentValue = (int)version.OriginalValue! + 1;
        version.IsModified = true;
    }

    private void AfterSave(DbContext context)
    {
        OnSaved();
        foreach (var entry in context.ChangeTracker.Entries<IAggregateRoot>())
            entry.Entity.ClearDomainEvents();
    }

    private void OnFailed(DbContext context)
    {
        // Discard the rows made from aggregates' domain events: the events stay on the aggregates and are written
        // again by the next save. Rows added directly (IEventPublisher, IEventStore) are kept, or a retry would
        // lose them.
        var pendingDomainEvents = context.ChangeTracker.Entries<IAggregateRoot>()
            .SelectMany(e => e.Entity.DomainEvents).Select(e => e.EventId).ToHashSet();
        foreach (var entry in context.ChangeTracker.Entries<TRecord>().ToList())
            if (entry.State == EntityState.Added && pendingDomainEvents.Contains(GetEventId(entry.Entity)))
                entry.State = EntityState.Detached;

        // Put versions back so a retry after reloading or resolving the conflict starts clean.
        foreach (var entry in context.ChangeTracker.Entries<IAggregateRoot>())
        {
            var version = entry.Property(nameof(IAggregateRoot.Version));
            if (entry.State != EntityState.Added && version.IsModified)
            {
                version.CurrentValue = version.OriginalValue;
                version.IsModified = false;
            }
        }
    }
}
