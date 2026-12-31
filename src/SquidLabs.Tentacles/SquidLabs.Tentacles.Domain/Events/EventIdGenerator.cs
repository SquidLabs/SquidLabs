namespace SquidLabs.Tentacles.Domain.Events;

/// <summary>
///     Creates event ids: UUIDv7 values that always increase within this process, also for events created in the
///     same millisecond.
/// </summary>
/// <remarks>
///     <see cref="Guid.CreateVersion7()" /> fills everything after the millisecond with random bits, so two events
///     raised by one method could sort either way. EF Core inserts rows in key order, which would then store them in
///     the wrong order. Here the 12 bits after the timestamp are a counter instead (RFC 9562, section 6.2).
/// </remarks>
public static class EventIdGenerator
{
    private const int MaxCounter = 0xFFF;
    private static readonly Lock Gate = new();
    private static long _milliseconds;
    private static int _counter;

    /// <summary>Returns an id greater than every id returned before it in this process.</summary>
    public static Guid Next()
    {
        long milliseconds;
        int counter;
        lock (Gate)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now > _milliseconds)
            {
                _milliseconds = now;
                _counter = 0;
            }
            // The same millisecond, or the clock was set back: carry on from the last id.
            else if (++_counter > MaxCounter)
            {
                _milliseconds++;
                _counter = 0;
            }

            milliseconds = _milliseconds;
            counter = _counter;
        }

        Span<byte> bytes = stackalloc byte[16];
        Guid.CreateVersion7(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds))
            .TryWriteBytes(bytes, bigEndian: true, out _);
        bytes[6] = (byte)(0x70 | (counter >> 8));
        bytes[7] = (byte)counter;
        return new Guid(bytes, bigEndian: true);
    }
}
