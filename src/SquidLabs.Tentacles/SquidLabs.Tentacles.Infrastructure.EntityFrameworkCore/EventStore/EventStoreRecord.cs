using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;

/// <summary>
///     Works out which record an event belongs to. Raised and appended events both come through here, because they
///     share a series of order numbers only if they get exactly the same type and id.
/// </summary>
internal static class EventStoreRecord
{
    public static EventStoreEntry CreateEntry(IEventSerializer serializer, IReadOnlyEntityType aggregateType, object id,
        IDomainEvent domainEvent, string partitionKey)
    {
        var (recordType, recordId) = Identify(aggregateType, id);
        return new EventStoreEntry
        {
            EventId = domainEvent.EventId,
            RecordType = recordType,
            RecordId = recordId,
            PartitionKey = partitionKey,
            Type = serializer.GetName(domainEvent.GetType()),
            Payload = serializer.Serialize(domainEvent),
            // Npgsql only accepts UTC for timestamptz.
            OccurredAt = domainEvent.OccurredAt.ToUniversalTime()
        };
    }

    public static (string RecordType, string RecordId) Identify(IReadOnlyEntityType aggregateType, object id) =>
        (NameOf(aggregateType), Format(aggregateType, id));

    /// <summary>
    ///     Fails if two aggregates in the model would share a series of order numbers, or if a [RecordName] would
    ///     have no effect.
    /// </summary>
    public static void EnsureDistinctNames(IReadOnlyModel model)
    {
        var aggregates = model.GetEntityTypes()
            .Where(t => typeof(IAggregateRoot).IsAssignableFrom(t.ClrType) && !t.IsOwned()).ToList();

        foreach (var derived in aggregates.Where(t => t.BaseType is not null))
            if (AttributeOf(derived.ClrType) is not null)
                throw new InvalidOperationException(
                    $"[RecordName] on '{derived.ClrType.FullName}' has no effect, because it is mapped as a kind of " +
                    $"'{derived.GetRootType().ClrType.FullName}'. Put it on that class.");

        foreach (var same in aggregates.Where(t => t.BaseType is null).GroupBy(NameOf).Where(g => g.Count() > 1))
            throw new InvalidOperationException(
                $"Aggregates {string.Join(" and ", same.Select(t => $"'{t.ClrType.FullName}'"))} are both called " +
                $"'{same.Key}' in the event store. Give one of them a different [RecordName].");
    }

    // The root of the hierarchy, so an event appended through a base class joins the same record.
    private static string NameOf(IReadOnlyEntityType aggregateType)
    {
        var type = aggregateType.GetRootType().ClrType;
        return AttributeOf(type)?.Name ?? type.Name;
    }

    private static RecordNameAttribute? AttributeOf(Type type) =>
        type.GetCustomAttribute<RecordNameAttribute>(false);

    // The database value, not ToString() on a strongly typed id: that would contain the id's class name.
    private static string Format(IReadOnlyEntityType aggregateType, object id)
    {
        var property = aggregateType.FindProperty("Id")!;
        if (!property.ClrType.IsInstanceOfType(id))
            throw new ArgumentException(
                $"The id of '{aggregateType.ClrType.Name}' is a {property.ClrType.Name}, not a {id.GetType().Name}.",
                nameof(id));

        var value = property.GetTypeMapping().Converter?.ConvertToProvider(id) ?? id;
        return value switch
        {
            string text => text,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            // A byte[], for example, would become "System.Byte[]" for every record.
            _ => throw new NotSupportedException(
                $"The id of '{aggregateType.ClrType.Name}' is stored as {value.GetType().Name}, which the event store " +
                "can't write as text.")
        };
    }
}
