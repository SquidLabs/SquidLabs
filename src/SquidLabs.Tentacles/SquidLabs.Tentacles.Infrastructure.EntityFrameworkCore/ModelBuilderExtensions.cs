using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore;

public static class ModelBuilderExtensions
{
    /// <summary>
    ///     Applies the aggregate conventions to every aggregate root in the model: <c>Version</c> is a
    ///     concurrency token, and <c>DomainEvents</c> is not mapped. Call this at the end of
    ///     <c>OnModelCreating</c>, after the entity types are configured.
    /// </summary>
    public static ModelBuilder ApplyAggregateConventions(this ModelBuilder modelBuilder)
    {
        foreach (var entityType in modelBuilder.Model.GetEntityTypes().ToList())
        {
            if (!typeof(IAggregateRoot).IsAssignableFrom(entityType.ClrType) || entityType.IsOwned()) continue;
            // Configure only the root of an inheritance hierarchy.
            if (entityType.BaseType is not null) continue;

            var builder = modelBuilder.Entity(entityType.ClrType);
            builder.Ignore(nameof(IAggregateRoot.DomainEvents));
            builder.Property(nameof(IAggregateRoot.Version)).IsConcurrencyToken().HasColumnName("version");
        }

        return modelBuilder;
    }

    /// <summary>
    ///     Maps <see cref="OutboxMessage" /> to the outbox table. Defaults match the PLM schema
    ///     (<c>outbox_event</c>, snake_case columns); pass a schema to keep a module's outbox in its own schema.
    /// </summary>
    public static ModelBuilder AddOutbox(this ModelBuilder modelBuilder, string table = "outbox_event",
        string? schema = null)
    {
        modelBuilder.Entity<OutboxMessage>(b =>
        {
            b.ToTable(table, schema);
            b.HasKey(m => m.Id);
            b.Property(m => m.Id).HasColumnName("id").ValueGeneratedNever();
            b.Property(m => m.Type).HasColumnName("type").HasMaxLength(200).IsRequired();
            b.Property(m => m.Payload).HasColumnName("payload").IsRequired();
            b.Property(m => m.OccurredAt).HasColumnName("occurred_at");
            b.Property(m => m.AggregateType).HasColumnName("aggregate_type").HasMaxLength(200);
            b.Property(m => m.AggregateId).HasColumnName("aggregate_id").HasMaxLength(100);
            b.Property(m => m.ProcessedAt).HasColumnName("processed_at");
            b.Property(m => m.Attempts).HasColumnName("attempts");
            b.Property(m => m.LastError).HasColumnName("last_error");
            b.HasIndex(m => new { m.ProcessedAt, m.OccurredAt }).HasDatabaseName($"ix_{table}_pending");
        });

        return modelBuilder;
    }
}
