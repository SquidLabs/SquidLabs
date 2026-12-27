namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

/// <summary>Turns domain and integration events into outbox rows and back.</summary>
public interface IEventSerializer
{
    /// <summary>The stable name stored in <see cref="OutboxMessage.Type" />.</summary>
    string GetName(Type eventType);

    string Serialize(object @event);

    /// <summary>Rebuilds an event from its stored name and payload, or returns null for an unknown name.</summary>
    object? Deserialize(string name, string payload);
}
