namespace SquidLabs.Tentacles.Domain.Objects;

/// <summary>
///     Marker for DDD value objects: immutable, defined only by their values, and without an identity.
/// </summary>
/// <remarks>
///     The SquidLabs.Tentacles.Domain.Analyzers package enforces that implementations are records (SL001) and that
///     their properties are values themselves (SL002), so structural equality is always correct.
/// </remarks>
public interface IValueObject
{
}
