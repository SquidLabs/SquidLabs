namespace SquidLabs.Tentacles.Domain.Events;

/// <summary>
///     Gives an aggregate a stable name in the event store, so its class can be renamed without starting a second
///     series of order numbers. Without it the class name is used. In a mapped class
///     hierarchy it belongs on the base class.
/// </summary>
/// <example><c>[RecordName("order")]</c></example>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RecordNameAttribute(string name) : Attribute
{
    public string Name { get; } = string.IsNullOrWhiteSpace(name)
        ? throw new ArgumentException("Record name must not be empty.", nameof(name))
        : name;
}
