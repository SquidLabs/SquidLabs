namespace SquidLabs.Tentacles.Application.CQRS;

/// <summary>
///     How long a request client waits for a response. <c>default</c> means <see cref="Default" /> (30 seconds).
/// </summary>
public readonly struct RequestTimeout
{
    private readonly TimeSpan? _timeout;

    private RequestTimeout(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero && timeout != Timeout.InfiniteTimeSpan)
            throw new ArgumentOutOfRangeException(nameof(timeout), "RequestTimeout must be greater than 0");

        _timeout = timeout;
    }

    /// <summary>Wait as long as the handler takes.</summary>
    public static RequestTimeout None => new(Timeout.InfiniteTimeSpan);

    public static RequestTimeout Default => new(TimeSpan.FromSeconds(30));

    /// <summary>The effective timeout. <see cref="Timeout.InfiniteTimeSpan" /> for <see cref="None" />.</summary>
    public TimeSpan Value => _timeout ?? Default._timeout!.Value;

    public static RequestTimeout After(TimeSpan timeout) => new(timeout);

    public static implicit operator RequestTimeout(TimeSpan timeout) => new(timeout);
}
