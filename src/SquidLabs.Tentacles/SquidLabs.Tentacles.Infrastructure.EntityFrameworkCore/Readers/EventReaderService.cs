using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

/// <summary>Background service that keeps every reader of <typeparamref name="TContext" />'s event store going.</summary>
public sealed class EventReaderService<TContext>(
    EventReaderProcessor<TContext> processor,
    IEnumerable<EventReader<TContext>> readers,
    IServiceScopeFactory scopes,
    IOptionsMonitor<EventReaderOptions> options,
    ILogger<EventReaderService<TContext>> logger) : BackgroundService where TContext : DbContext
{
    private readonly EventReaderOptions _options = options.Get(OptionsName);

    internal static string OptionsName => typeof(TContext).FullName!;

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll([SayRunningAsync(stoppingToken), .. readers.SelectMany(r => Enumerable.Range(0, r.KeysAtOnce).Select(_ => RunAsync(r.Name, stoppingToken)))]);

    /// <summary>Lets an application see whether any copy runs a reader's current version.</summary>
    private async Task SayRunningAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var copy = Guid.NewGuid();
        var names = readers.Select(r => r.Name).ToArray();
        var versions = readers.Select(r => r.Version).ToArray();
        while (!stoppingToken.IsCancellationRequested)
            try
            {
                await InScopeAsync(db => processor.Database.CopySeenAsync(db, copy, names, versions, stoppingToken))
                    .ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                logger.LogWarning(e, "Could not record that this copy of the application is running");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            }

        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await InScopeAsync(db => processor.Database.CopyGoneAsync(db, copy, limit.Token)).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogDebug(e, "Could not record that this copy of the application stops");
        }
    }

    private async Task InScopeAsync(Func<TContext, Task> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<TContext>()).ConfigureAwait(false);
    }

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
