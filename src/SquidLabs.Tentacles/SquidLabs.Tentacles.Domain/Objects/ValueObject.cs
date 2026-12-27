namespace SquidLabs.Tentacles.Domain.Objects;

/// <summary>
///     Base record for value objects. Records give value equality for free; validate in the constructor
///     (or a static factory) so an invalid value object can never exist.
/// </summary>
public abstract record ValueObject : IValueObject;
