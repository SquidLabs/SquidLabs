namespace SquidLabs.Tentacles.Domain.Objects;

/// <summary>
///     Base class for entities. Two entities are equal when they have the same runtime type and the same id.
/// </summary>
/// <remarks>
///     The parameterless constructor exists for ORMs such as EF Core, which set <see cref="Id" /> through its
///     backing field. Domain code should use the constructor that takes an id.
/// </remarks>
public abstract class Entity<TId> : IEntity<TId>, IEquatable<Entity<TId>> where TId : notnull, IEquatable<TId>
{
    protected Entity(TId id)
    {
        ArgumentNullException.ThrowIfNull(id);
        Id = id;
    }

    protected Entity()
    {
        Id = default!;
    }

    /// <inheritdoc />
    public TId Id { get; protected init; }

    /// <inheritdoc />
    public bool Equals(Entity<TId>? other)
    {
        if (other is null) return false;
        if (ReferenceEquals(this, other)) return true;
        if (GetType() != other.GetType()) return false;
        // Two entities without an id yet are only equal to themselves.
        if (IsTransient() || other.IsTransient()) return false;
        return Id.Equals(other.Id);
    }

    public override bool Equals(object? obj)
    {
        return obj is Entity<TId> other && Equals(other);
    }

    public override int GetHashCode()
    {
        // A transient entity must keep a stable hash, so fall back to reference identity.
        return IsTransient()
            ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(this)
            : HashCode.Combine(GetType(), Id);
    }

    public static bool operator ==(Entity<TId>? left, Entity<TId>? right)
    {
        return Equals(left, right);
    }

    public static bool operator !=(Entity<TId>? left, Entity<TId>? right)
    {
        return !Equals(left, right);
    }

    private bool IsTransient()
    {
        return EqualityComparer<TId>.Default.Equals(Id, default!);
    }
}
