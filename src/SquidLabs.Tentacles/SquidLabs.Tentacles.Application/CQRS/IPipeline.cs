namespace SquidLabs.Tentacles.Application.CQRS;

/// <summary>
///     Marker for steps that run around a request handler (logging, validation, transactions, ...).
///     See <see cref="IRequestPipeline{TRequest}" />.
/// </summary>
public interface IPipeline
{
}
