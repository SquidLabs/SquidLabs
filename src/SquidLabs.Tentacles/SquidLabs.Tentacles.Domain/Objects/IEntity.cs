namespace SquidLabs.Tentacles.Domain.Objects;

/// <summary>
///     A DDD entity: an object defined by its identity rather than its attributes.
/// </summary>
/// <typeparam name="TId">The identifier type, usually a strongly typed id or a <see cref="Guid" />.</typeparam>
public interface IEntity<out TId> where TId : notnull, IEquatable<TId>
{
    /// <summary>The identity of the entity. It never changes after construction.</summary>
    TId Id { get; }
}
