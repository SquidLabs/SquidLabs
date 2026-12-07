namespace SquidLabs.Tentacles.Application.Messaging;

/// <summary>A request to change state that returns nothing but success or failure.</summary>
public interface ICommand;

/// <summary>A request to change state that returns a result, such as the new id or the new state.</summary>
public interface ICommand<TResult>;

/// <summary>A request to read state. Queries never change state and never load aggregates.</summary>
public interface IQuery<TResult>;
