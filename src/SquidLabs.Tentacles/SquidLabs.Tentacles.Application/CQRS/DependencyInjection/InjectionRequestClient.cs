using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace SquidLabs.Tentacles.Application.CQRS.DependencyInjection;

/// <summary>
///     In-process request client: resolves the <see cref="IRequestHandler{TMessage}" /> for
///     <typeparamref name="TRequest" /> from DI, runs every <see cref="IRequestPipeline{TRequest}" /> around it in
///     registration order, and returns the handler's response.
/// </summary>
public class InjectionRequestClient<TRequest> : IRequestClient<TRequest>
    where TRequest : class, IRequest
{
    private static readonly Uri ClientAddress = MessageContext.Address(typeof(IRequestClient<TRequest>));
    private static readonly Uri HandlerAddress = MessageContext.Address(typeof(TRequest));

    private readonly ILogger<IRequestHandler<TRequest>> _logger;
    private readonly IServiceProvider _serviceProvider;

    public InjectionRequestClient(IServiceProvider serviceProvider, ILogger<IRequestHandler<TRequest>> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public async Task<IResponse<T>> GetResponse<T>(TRequest request, CancellationToken cancellationToken = default,
        RequestTimeout timeout = default) where T : class
    {
        var response = await SendAsync(request, [typeof(T)], cancellationToken, timeout).ConfigureAwait(false);
        return (IResponse<T>)response;
    }

    public async Task<Response<T1, T2>> GetResponse<T1, T2>(TRequest request,
        CancellationToken cancellationToken = default, RequestTimeout timeout = default)
        where T1 : class where T2 : class
    {
        var response = await SendAsync(request, [typeof(T1), typeof(T2)], cancellationToken, timeout)
            .ConfigureAwait(false);

        return response is IResponse<T1> first
            ? new Response<T1, T2>(Task.FromResult(first), Task.FromCanceled<IResponse<T2>>(new CancellationToken(true)))
            : new Response<T1, T2>(Task.FromCanceled<IResponse<T1>>(new CancellationToken(true)),
                Task.FromResult((IResponse<T2>)response));
    }

    private async Task<IResponse> SendAsync(TRequest request, Type[] responseTypes,
        CancellationToken cancellationToken, RequestTimeout timeout)
    {
        ArgumentNullException.ThrowIfNull(request);

        var handler = _serviceProvider.GetService<IRequestHandler<TRequest>>()
                      ?? throw new RequestFaultException(
                          $"No IRequestHandler<{typeof(TRequest).Name}> is registered.");
        var pipeline = _serviceProvider.GetServices<IRequestPipeline<TRequest>>().ToArray();

        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout.Value != Timeout.InfiniteTimeSpan) timeoutSource.CancelAfter(timeout.Value);

        var requestId = Guid.CreateVersion7();
        var sentTime = DateTime.UtcNow;
        var headers = new MessageContext
        {
            MessageId = requestId,
            RequestId = requestId,
            CorrelationId = requestId,
            ConversationId = requestId,
            SentTime = sentTime,
            ExpirationTime = timeout.Value == Timeout.InfiniteTimeSpan ? null : sentTime + timeout.Value,
            SourceAddress = ClientAddress,
            DestinationAddress = HandlerAddress,
            ResponseAddress = ClientAddress,
            FaultAddress = ClientAddress
        };
        var context = new RequestHandlerContext<TRequest>(request, headers, responseTypes, timeoutSource.Token);

        _logger.LogDebug("Sending {RequestType} {RequestId} to {HandlerType} through {PipelineCount} pipeline steps",
            typeof(TRequest).Name, requestId, handler.GetType().Name, pipeline.Length);

        // Build the chain from the handler outwards so the first registered step runs first.
        RequestPipelineDelegate next = () => handler.Handle(context);
        for (var i = pipeline.Length - 1; i >= 0; i--)
        {
            var step = pipeline[i];
            var inner = next;
            next = () => step.InvokeAsync(context, inner);
        }

        try
        {
            await next().WaitAsync(timeoutSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutSource.IsCancellationRequested &&
                                                 !cancellationToken.IsCancellationRequested)
        {
            throw new RequestTimeoutException(typeof(TRequest).Name, timeout.Value);
        }

        return context.Response ?? throw new RequestFaultException(
            $"Handler '{handler.GetType().Name}' finished without responding to '{typeof(TRequest).Name}'.");
    }
}
