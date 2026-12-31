using System.Globalization;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventLog;

/// <summary>
///     Works out which record an event belongs to. Raised and appended events both come through here, because they
///     share a series of order numbers only if they get exactly the same type and id.
/// </summary>
internal static class EventLogRecord
{
    public static EventLogEntry CreateEntry(IEventSerializer serializer, IReadOnlyEntityType aggregateType, object id,
        IDomainEvent domainEvent)
    {
        return new EventLogEntry
        {
            EventId = domainEvent.EventId,
            RecordType = NameOf(aggregateType),
            RecordId = Format(aggregateType, id),
            Type = serializer.GetName(domainEvent.GetType()),
            Payload = serializer.Serialize(domainEvent),
            // Npgsql only accepts UTC for timestamptz.
            OccurredAt = domainEvent.OccurredAt.ToUniversalTime()
        };
    }

    // The root of the hierarchy, so an event appended through a base class joins the same record.
    private static string NameOf(IReadOnlyEntityType aggregateType)
    {
        var type = aggregateType.GetRootType().ClrType;
        return type.GetCustomAttribute<RecordNameAttribute>(false)?.Name ?? type.Name;
    }

    // The database value, not ToString() on a strongly typed id: that would contain the id's class name.
    private static string Format(IReadOnlyEntityType aggregateType, object id)
    {
        var property = aggregateType.FindProperty("Id")!;
        if (!property.ClrType.IsInstanceOfType(id))
            throw new ArgumentException(
                $"The id of '{aggregateType.ClrType.Name}' is a {property.ClrType.Name}, not a {id.GetType().Name}.",
                nameof(id));

        var value = property.GetTypeMapping().Converter?.ConvertToProvider(id) ?? id;
        return Convert.ToString(value, CultureInfo.InvariantCulture)!;
    }
}
