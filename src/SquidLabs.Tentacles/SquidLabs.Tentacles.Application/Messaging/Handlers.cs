namespace SquidLabs.Tentacles.Application.Messaging;

/// <summary>
///     Handles one command. A typical handler loads an aggregate through a repository, calls a method on it,
///     and saves through <see cref="Persistence.IUnitOfWork" />. Endpoints inject the handler directly;
///     there is no mediator.
/// </summary>
public interface ICommandHandler<in TCommand> where TCommand : ICommand
{
    Task HandleAsync(TCommand command, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="ICommandHandler{TCommand}" />
public interface ICommandHandler<in TCommand, TResult> where TCommand : ICommand<TResult>
{
    Task<TResult> HandleAsync(TCommand command, CancellationToken cancellationToken = default);
}

/// <summary>
///     Handles one query. Query handlers read read models directly (SQL, Dapper, EF projections) and shape the
///     result for the caller.
/// </summary>
public interface IQueryHandler<in TQuery, TResult> where TQuery : IQuery<TResult>
{
    Task<TResult> HandleAsync(TQuery query, CancellationToken cancellationToken = default);
}
