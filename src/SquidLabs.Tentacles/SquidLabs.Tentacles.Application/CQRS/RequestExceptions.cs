namespace SquidLabs.Tentacles.Application.CQRS;

/// <summary>The handler did not respond within the request's <see cref="RequestTimeout" />.</summary>
public sealed class RequestTimeoutException(string requestType, TimeSpan timeout)
    : TimeoutException($"Request '{requestType}' got no response within {timeout}.")
{
    public TimeSpan Timeout { get; } = timeout;
}

/// <summary>
///     The request could not produce a response: no handler is registered, the handler finished without
///     responding, or it responded with a type the client did not ask for.
/// </summary>
public sealed class RequestFaultException(string message, Exception? innerException = null)
    : Exception(message, innerException);
