using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

/// <summary>
///     A small application with two event readers, that tests run as separate processes so that they can kill it.
/// </summary>
public static class Worker
{
    /// <summary>The first reader's handler crashes the process on this event.</summary>
    public const int Crash = 666;

    /// <summary>Records whose events always fail in the first reader.</summary>
    public static bool AlwaysFails(int n) => n / 10000 is 3 or 4;

    public static async Task Main(string[] args)
    {
        if (args is ["speed-test", ..])
        {
            await SpeedTest.RunAsync(args.Length > 1 ? int.Parse(args[1]) : 5_000_000);
            return;
        }

        if (args is not ["event-worker", var connection, var number, var keys]) return;
        var version = int.Parse(number);

        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(connection).UseEventStore(sp));
        builder.Services.AddEventStore<SalesDbContext>(e =>
        {
            e.Add<OrderChanged>();
            if (version > 1) e.Add<OrderNoted>();
        });
        builder.Services.AddSingleton(new Version(version));
        builder.Services.AddEventReader<SalesDbContext>("one", EventReaderStart.Beginning, r =>
        {
            r.Handle<First>();
            // Version 2 of the first reader also handles notes.
            if (version > 1) r.Handle<FirstNoted>();
            r.HandleKeysAtOnce(int.Parse(keys));
        }, version);
        builder.Services.AddEventReader<SalesDbContext>("two", EventReaderStart.Beginning, r =>
            r.Handle<Second>().HandleKeysAtOnce(int.Parse(keys)));
        builder.Services.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.PollInterval = TimeSpan.FromMilliseconds(10);
            o.MaxErrorDelay = TimeSpan.FromMilliseconds(100);
            o.RetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(50), 1000)];
            o.InterruptedDelays = [.. Enumerable.Range(1, 4).Select(i => TimeSpan.FromMilliseconds(10 * i))];
        });
        await builder.Build().RunAsync();
    }

    public static Process Start(string connection, int version = 1, int keysAtOnce = 1)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in new[]
                     { typeof(Worker).Assembly.Location, "event-worker", connection, $"{version}", $"{keysAtOnce}" })
            start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        // Nobody reads the output, and a full pipe would stop the process.
        process.BeginErrorReadLine();
        process.BeginOutputReadLine();
        return process;
    }

    public sealed record Version(int Number);

    private static Task WriteAsync(SalesDbContext db, string reader, Version version, int n,
        CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync(
            $"insert into public.handled (n, reader, version) values ({n}, {reader}, {version.Number})",
            cancellationToken);

    public sealed class FirstNoted(SalesDbContext db, Version version) : IEventHandler<OrderNoted>
    {
        public async Task HandleAsync(OrderNoted e, CancellationToken cancellationToken)
        {
            await WriteAsync(db, "one", version, e.N, cancellationToken);
            if (AlwaysFails(e.N)) throw new InvalidOperationException("This record always fails.");
            if (Random.Shared.Next(10) == 0) throw new InvalidOperationException("One in ten fails.");
        }
    }

    public sealed class First(SalesDbContext db, Version version) : IEventHandler<OrderChanged>
    {
        public async Task HandleAsync(OrderChanged e, CancellationToken cancellationToken)
        {
            await WriteAsync(db, "one", version, e.N, cancellationToken);
            if (e.N == Crash) Environment.Exit(1);
            if (AlwaysFails(e.N)) throw new InvalidOperationException("This record always fails.");
            if (e.N != 3 && Random.Shared.Next(10) == 0) throw new InvalidOperationException("One in ten fails.");
        }
    }

    public sealed class Second(SalesDbContext db, Version version) : IEventHandler<OrderChanged>
    {
        public Task HandleAsync(OrderChanged e, CancellationToken cancellationToken) =>
            WriteAsync(db, "two", version, e.N, cancellationToken);
    }
}
