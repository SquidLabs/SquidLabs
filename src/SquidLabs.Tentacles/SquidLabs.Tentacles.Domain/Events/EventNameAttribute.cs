namespace SquidLabs.Tentacles.Domain.Events;

/// <summary>
///     Gives a domain or integration event a stable name for storage (for example in the outbox), so classes can be renamed or
///     moved without breaking stored events. Without it the type's full name is used.
/// </summary>
/// <example><c>[EventName("sourcing.supplier-request-sent.v1")]</c></example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class EventNameAttribute(string name) : Attribute
{
    public string Name { get; } = string.IsNullOrWhiteSpace(name)
        ? throw new ArgumentException("Event name must not be empty.", nameof(name))
        : name;
}
