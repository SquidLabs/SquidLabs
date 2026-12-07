namespace SquidLabs.Tentacles.Application.Persistence;

/// <summary>
///     Thrown when a save fails because an aggregate's version changed since it was loaded. APIs usually map this
///     to HTTP 409 (or 412 when the client sent an If-Match version).
/// </summary>
public sealed class ConcurrencyConflictException : Exception
{
    public ConcurrencyConflictException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    /// <summary>The aggregate types involved in the conflict, when known.</summary>
    public IReadOnlyList<Type> AggregateTypes { get; init; } = [];
}
