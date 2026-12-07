namespace SquidLabs.Tentacles.Application.CQRS.DependencyInjection;

/// <summary>The context a handler and its pipeline see for one in-process request.</summary>
internal sealed class RequestHandlerContext<TRequest> : IRequestHandlerContext<TRequest> where TRequest : class
{
    private readonly MessageContext _headers;
    private readonly Type[] _acceptedResponseTypes;
    private IResponse? _response;

    public RequestHandlerContext(TRequest message, MessageContext headers, Type[] acceptedResponseTypes,
        CancellationToken cancellationToken)
    {
        Message = message;
        _headers = headers;
        _acceptedResponseTypes = acceptedResponseTypes;
        CancellationToken = cancellationToken;
    }

    public TRequest Message { get; }
    public CancellationToken CancellationToken { get; }
    public bool HasResponded => _response is not null;
    public IResponse? Response => _response;

    public Guid? MessageId => _headers.MessageId;
    public Guid? RequestId => _headers.RequestId;
    public Guid? CorrelationId => _headers.CorrelationId;
    public Guid? ConversationId => _headers.ConversationId;
    public Guid? InitiatorId => _headers.InitiatorId;
    public DateTime? ExpirationTime => _headers.ExpirationTime;
    public Uri SourceAddress => _headers.SourceAddress;
    public Uri DestinationAddress => _headers.DestinationAddress;
    public Uri ResponseAddress => _headers.ResponseAddress;
    public Uri FaultAddress => _headers.FaultAddress;
    public DateTime? SentTime => _headers.SentTime;

    public Task RespondAsync<TResponse>(TResponse response) where TResponse : class
    {
        ArgumentNullException.ThrowIfNull(response);
        if (_response is not null)
            throw new InvalidOperationException($"Request '{typeof(TRequest).Name}' has already been responded to.");

        // Accept the response if the client asked for its type or a base type/interface of it.
        var responseType = response.GetType();
        var accepted = _acceptedResponseTypes.FirstOrDefault(t => t.IsAssignableFrom(responseType))
                       ?? throw new RequestFaultException(
                           $"Request '{typeof(TRequest).Name}' responded with '{responseType.Name}', but the client " +
                           $"expected {string.Join(" or ", _acceptedResponseTypes.Select(t => $"'{t.Name}'"))}.");

        var wrapperType = typeof(MessageResponse<>).MakeGenericType(accepted);
        var wrapper = (MessageContext)Activator.CreateInstance(wrapperType, true)!;
        // Headers of a response mirror the request's, as a reply sent back to the caller.
        wrapper = wrapper with
        {
            MessageId = Guid.CreateVersion7(),
            RequestId = RequestId,
            CorrelationId = CorrelationId,
            ConversationId = ConversationId,
            InitiatorId = MessageId,
            SourceAddress = DestinationAddress,
            DestinationAddress = ResponseAddress,
            ResponseAddress = ResponseAddress,
            FaultAddress = FaultAddress,
            SentTime = DateTime.UtcNow
        };
        wrapperType.GetProperty(nameof(MessageResponse<object>.Message))!.SetValue(wrapper, response);
        _response = (IResponse)wrapper;
        return Task.CompletedTask;
    }
}
