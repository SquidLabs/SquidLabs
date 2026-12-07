namespace SquidLabs.Tentacles.Application.CQRS.DependencyInjection;

/// <summary>Message headers for an in-process request. Addresses use the <c>loopback://</c> scheme.</summary>
internal record MessageContext : IMessageContext
{
    public Guid? MessageId { get; init; }
    public Guid? RequestId { get; init; }
    public Guid? CorrelationId { get; init; }
    public Guid? ConversationId { get; init; }
    public Guid? InitiatorId { get; init; }
    public DateTime? ExpirationTime { get; init; }
    public required Uri SourceAddress { get; init; }
    public required Uri DestinationAddress { get; init; }
    public required Uri ResponseAddress { get; init; }
    public required Uri FaultAddress { get; init; }
    public DateTime? SentTime { get; init; }

    public static Uri Address(Type type) => new($"loopback://localhost/{Uri.EscapeDataString(type.Name)}");
}

internal sealed record MessageResponse<T> : MessageContext, IResponse<T> where T : class
{
    public required T Message { get; init; }
    object IResponse.Message => Message;
}
