using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;

/// <summary>
///     Background service that keeps delivering <typeparamref name="TContext" />'s outbox: it runs a batch
///     whenever a save in this process wakes it, and otherwise every <see cref="OutboxDispatcherOptions.PollInterval" />.
/// </summary>
public sealed class OutboxDispatcher<TContext>(
    OutboxProcessor<TContext> processor,
    OutboxSignal signal,
    ILogger<OutboxDispatcher<TContext>> logger,
    TimeProvider? time = null) : BackgroundService where TContext : DbContext
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = processor.Options;
        var nextCleanup = _time.GetUtcNow();

        while (!stoppingToken.IsCancellationRequested)
        {
            var seen = signal.Version;
            var claimed = 0;
            try
            {
                claimed = await processor.ProcessBatchAsync(stoppingToken).ConfigureAwait(false);

                if (_time.GetUtcNow() >= nextCleanup)
                {
                    await processor.CleanupAsync(stoppingToken).ConfigureAwait(false);
                    nextCleanup = _time.GetUtcNow() + options.CleanupInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // A database outage, for example. Keep the loop alive and try again after the poll interval.
                logger.LogError(e, "Outbox dispatch for {Context} failed", typeof(TContext).Name);
            }

            // A full batch means there is probably more waiting.
            if (claimed >= options.BatchSize) continue;
            try
            {
                await signal.WaitAsync(seen, options.PollInterval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
