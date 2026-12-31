using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventLog;

/// <summary>
///     Declares the application's event types in <typeparamref name="TContext" />'s event log and checks the log's
///     settings. Runs before any other hosted service starts, so before the application takes requests; if it fails,
///     the application doesn't start. Apply migrations before starting the host.
/// </summary>
public sealed class EventLogStartup<TContext>(
    IServiceScopeFactory scopes,
    EventDeclarations declarations,
    IEventSerializer serializer) : IHostedLifecycleService where TContext : DbContext
{
    /// <summary>Does the work. Tests and tools that don't run a host can call it directly.</summary>
    public async Task DeclareAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<TContext>();
        var log = context.Model.FindEntityType(typeof(EventLogEntry)) ??
                  throw new InvalidOperationException(
                      $"{typeof(TContext).Name} has no event log. Call modelBuilder.AddEventLog() in OnModelCreating.");

        EventLogRecord.EnsureDistinctNames(context.Model);

        var schema = EventLogScripts.QuoteIdentifier(log.GetSchema() ?? "public");
        var names = declarations.Types.Select(serializer.GetName).ToArray();
        // Braces are placeholders to ExecuteSqlRaw.
        var sql = $"select {schema.Replace("{", "{{").Replace("}", "}}")}.event_declare({{0}})";
        await context.Database.ExecuteSqlRawAsync(sql, [names], cancellationToken).ConfigureAwait(false);
    }

    Task IHostedLifecycleService.StartingAsync(CancellationToken cancellationToken) => DeclareAsync(cancellationToken);

    Task IHostedService.StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedService.StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task IHostedLifecycleService.StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
