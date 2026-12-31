using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

/// <summary>Background service that keeps every reader of <typeparamref name="TContext" />'s event store going.</summary>
public sealed class EventReaderService<TContext>(
    EventReaderProcessor<TContext> processor,
    IEnumerable<EventReader<TContext>> readers,
    IOptionsMonitor<EventReaderOptions> options,
    ILogger<EventReaderService<TContext>> logger) : BackgroundService where TContext : DbContext
{
    private readonly EventReaderOptions _options = options.Get(OptionsName);

    internal static string OptionsName => typeof(TContext).FullName!;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(readers.Select(r => RunAsync(r.Name, stoppingToken)));

    private async Task RunAsync(string reader, CancellationToken stoppingToken)
    {
        // Don't hold up the start of the host.
        await Task.Yield();
        var errors = 0;
        while (!stoppingToken.IsCancellationRequested)
            try
            {
                if (await processor.HandleNextAsync(reader, stoppingToken).ConfigureAwait(false))
                {
                    errors = 0;
                    continue;
                }

                errors = 0;
                await Task.Delay(_options.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                // Not about one event: the processor records those. The database may be down, for example.
                var delay = ErrorDelay(errors++);
                logger.LogError(e, "Event reader {Reader} failed and tries again in {Delay}", reader, delay);
                try
                {
                    await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
    }

    private TimeSpan ErrorDelay(int errors)
    {
        var milliseconds = _options.PollInterval.TotalMilliseconds * Math.Pow(2, Math.Min(errors, 30));
        return TimeSpan.FromMilliseconds(Math.Min(milliseconds, _options.MaxErrorDelay.TotalMilliseconds));
    }
}
