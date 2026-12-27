using SquidLabs.Tentacles.Application.CQRS;

namespace SquidLabs.Tentacles.Application.Messaging;

// Commands and queries are requests, so they can be sent through IRequestClient<T> (the mediator) to an
// IRequestHandler<T>, or handled directly by an ICommandHandler/IQueryHandler injected into the endpoint.

/// <summary>A request to change state that returns nothing but success or failure.</summary>
public interface ICommand : IRequest;

/// <summary>A request to change state that returns a result, such as the new id or the new state.</summary>
public interface ICommand<TResult> : IRequest<TResult>;

/// <summary>A request to read state. Queries never change state and never load aggregates.</summary>
public interface IQuery<TResult> : IRequest<TResult>;
