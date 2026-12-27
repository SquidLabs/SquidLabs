namespace SquidLabs.Tentacles.Domain.Results;

/// <summary>
///     An expected failure, such as a broken business rule. Use exceptions only for unexpected failures.
/// </summary>
/// <param name="Code">A stable, machine-readable code, for example <c>style.not-found</c>.</param>
/// <param name="Message">A human-readable explanation.</param>
/// <param name="Kind">The broad category, which the API layer maps to an HTTP status.</param>
public sealed record Error(string Code, string Message, ErrorKind Kind = ErrorKind.Validation)
{
    public static Error NotFound(string code, string message) => new(code, message, ErrorKind.NotFound);
    public static Error Conflict(string code, string message) => new(code, message, ErrorKind.Conflict);
    public static Error Validation(string code, string message) => new(code, message);
    public static Error Forbidden(string code, string message) => new(code, message, ErrorKind.Forbidden);
}

/// <summary>Broad error categories.</summary>
public enum ErrorKind
{
    Validation,
    NotFound,
    Conflict,
    Forbidden
}
