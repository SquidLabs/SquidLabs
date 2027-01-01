using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;

/// <summary>An event store on Postgres. The rest of the setup is in <see cref="EventStoreExtensions" />.</summary>
public static class PostgresEventStoreExtensions
{
    /// <summary>
    ///     Registers the event store of <typeparamref name="TContext" />: declares its event types when the host starts,
    ///     and provides <see cref="IEventStore" />. Also call <see cref="EventStoreExtensions.UseEventStore" /> on the DbContext's options and
    ///     <see cref="AddEventStore(ModelBuilder, string?)" /> in its model, and run the scripts
    ///     of <see cref="EventStoreScripts" /> in a migration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="declare">Declares every event type that is saved to this store.</param>
    /// <param name="serviceKey">
    ///     Optional key for <see cref="IEventStore" />. With several stores in one host, give each a key and inject it with
    ///     <c>[FromKeyedServices(key)] IEventStore</c>.
    /// </param>
    public static IServiceCollection AddEventStore<TContext>(this IServiceCollection services,
        Action<EventDeclarations> declare, object? serviceKey = null) where TContext : DbContext =>
        services.AddEventStore<TContext, PostgresEventStoreDatabase>(declare, serviceKey);

    /// <summary>
    ///     Maps <see cref="EventStoreEntry" /> to the table that <see cref="EventStoreScripts.Create" /> creates. The table
    ///     is left out of generated migrations.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="schema">The store's schema. By default the model's default schema, or else <c>public</c>.</param>
    public static ModelBuilder AddEventStore(this ModelBuilder modelBuilder, string? schema = null)
    {
        modelBuilder.Entity<EventStoreEntry>(b =>
        {
            b.ToTable("event_store", schema, t => t.ExcludeFromMigrations());
            // EF Core inserts in key order, and event ids increase in the order events are created.
            b.HasKey(e => e.EventId);
            b.Property(e => e.EventId).HasColumnName("event_id").ValueGeneratedNever();
            b.Property(e => e.RecordType).HasColumnName("record_type");
            b.Property(e => e.RecordId).HasColumnName("record_id");
            b.Property(e => e.PartitionKey).HasColumnName("partition_key");
            b.Property(e => e.Type).HasColumnName("type");
            b.Property(e => e.Payload).HasColumnName("payload");
            b.Property(e => e.OccurredAt).HasColumnName("occurred_at");
            // Not sent and not read back. "Generated on add" would use RETURNING, which needs permission to read.
            b.Property(e => e.Position).HasColumnName("position")
                .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            b.Property(e => e.OrderNumber).HasColumnName("order_number")
                .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        });
        return modelBuilder;
    }
}
