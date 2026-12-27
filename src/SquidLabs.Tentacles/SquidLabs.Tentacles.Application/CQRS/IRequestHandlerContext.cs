namespace SquidLabs.Tentacles.Application.CQRS;

public interface IRequestHandlerContext : IMessageContext
{
    /// <summary>Cancelled when the caller cancels or the request times out.</summary>
    CancellationToken CancellationToken { get; }

    /// <summary>True once a response has been sent.</summary>
    bool HasResponded { get; }

    /// <summary>
    ///     Sends the response back to the waiting <see cref="IRequestClient{TRequest}" />. Call it once; the response
    ///     type must be one the client asked for.
    /// </summary>
    Task RespondAsync<TResponse>(TResponse response) where TResponse : class;
}

public interface IRequestHandlerContext<out T> :
    IRequestHandlerContext
    where T : class
{
    T Message { get; }
}
