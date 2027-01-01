using System.Collections.Concurrent;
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
///     Measures event readers with millions of stored events. Not a test: run it by hand, against the Postgres in
///     TENTACLES_TEST_POSTGRES, with <c>dotnet SquidLabs...IntegrationTests.dll speed-test [stored events]</c>.
/// </summary>
/// <remarks>The handler inserts one row. The numbers depend mostly on how fast the server commits.</remarks>
public static class SpeedTest
{
    private const int Import = 200_000;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    public static async Task RunAsync(int stored)
    {
        await using var f = await EventStoreFixture.CreateAsync();
        await f.ExecuteAsync("""
            create table public.handled (id bigserial primary key, n int not null, reader text, version int);
            grant insert on public.handled to public;
            grant usage on sequence public.handled_id_seq to public;
            """);
        Console.WriteLine($"{stored:N0} stored events, no keys");
        await FillAsync(f, stored, "''");
        await AddAsync(f, 40_000, "''", "'o' || i % 500");
        await PrintSpeedAsync(f, "one reader", 1);

        // Only with partition keys from here on.
        Console.WriteLine($"{stored:N0} stored events over 5,000 keys");
        await f.ExecuteAsync("truncate sales.event_store, sales.event_record");
        await FillAsync(f, stored, "'k' || i % 5000");
        await AddAsync(f, 300_000, "'k' || i % 1000", "'b' || i % 1000");
        foreach (var keys in (int[])[1, 4, 8]) await PrintSpeedAsync(f, $"backlog in 1,000 keys, {keys} at once", keys);

        await SkipAllAsync(f);
        // In turns, because the speed of a computer changes from minute to minute.
        for (var i = 0; i < 3; i++)
            foreach (var idle in (int[])[0, 10_000])
            {
                await SkipAllAsync(f);
                await RegisterAsync(f);
                await f.ExecuteAsync($"""
                    insert into sales.event_reader_key (reader, partition_key, position, due)
                    select 'speed', 'idle' || i, 0, 'infinity' from generate_series(1, {idle}) i;
                    """);
                await PrintIdleAsync(f, $"{idle:N0} idle keys");
                await AddAsync(f, 30_000, "''", $"'p{i}-{idle}-' || i % 500");
                await PrintSpeedAsync(f, $"one key next to {idle:N0} idle keys", 1);
            }

        foreach (var keys in (int[])[1, 4, 8]) await ImportAsync(f, keys);
    }

    /// <summary>Old events, that every reader has handled.</summary>
    private static async Task FillAsync(EventStoreFixture f, int count, string key)
    {
        for (var from = 1; from <= count; from += 1_000_000)
            await f.ExecuteAsync($"""
                set session_replication_role = replica;
                insert into sales.event_store
                    (position, event_id, record_type, record_id, order_number, type, payload, occurred_at{KeyColumn})
                select nextval('sales.event_store_position'), gen_random_uuid(), 'order', 'old' || i, 1,
                       case when i % 5 = 0 then 'sales.order-noted.v1' else 'sales.order-changed.v1' end,
                       json_build_object('n', 0, 'filler', repeat('x', 200)), now(){KeyValue(key)}
                from generate_series({from}, {Math.Min(count, from + 999_999)}) i;
                """);
        await SkipAllAsync(f);
        await f.ExecuteAsync("vacuum (parallel 0, analyze) sales.event_store");
    }

    private const string KeyColumn = ", partition_key";
    private static string KeyValue(string key) => $", {key}";

    /// <summary>Saves new events the normal way, through the trigger, 1,000 in a transaction.</summary>
    private static async Task AddAsync(EventStoreFixture f, int count, string key, string record)
    {
        for (var from = 0; from < count; from += 1000)
            await f.ExecuteAsync($"""
                insert into sales.event_store
                    (event_id, record_type, record_id, type, payload, occurred_at{KeyColumn})
                select gen_random_uuid(), 'order', {record}, 'sales.order-changed.v1',
                       json_build_object('n', -1, 'eventId', gen_random_uuid(), 'occurredAt', now()), now(){KeyValue(key)}
                from generate_series({from}, {from + 999}) i;
                """);
    }

    private static Task SkipAllAsync(EventStoreFixture f) => f.ExecuteAsync("""
        update sales.event_high_water set gap_last = null, gap_xid = null, gap_since = null,
            position = (select last_value from sales.event_store_position);
        delete from sales.event_reader;
        """);

    private static async Task<IHost> StartAsync(EventStoreFixture f, int keysAtOnce, Measured measured)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(measured);
        builder.Services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(f.App).UseEventStore(sp));
        builder.Services.AddEventStore<SalesDbContext>(e => e.Add<OrderChanged>());
        builder.Services.AddEventReader<SalesDbContext>("speed", EventReaderStart.Beginning,
            r => r.Handle<Handler>().HandleKeysAtOnce(keysAtOnce));
        var host = builder.Build();
        await host.StartAsync();
        return host;
    }

    private sealed class Measured
    {
        public int Handled;
        public ConcurrentDictionary<int, long> Times { get; } = [];
    }

    private sealed class Handler(SalesDbContext db, Measured measured) : IEventHandler<OrderChanged>
    {
        public async Task HandleAsync(OrderChanged e, CancellationToken cancellationToken)
        {
            if (e.N > 0) measured.Times[e.N] = Stopwatch.GetTimestamp();
            await db.Database.ExecuteSqlAsync($"insert into public.handled (n) values ({e.N})", cancellationToken);
            Interlocked.Increment(ref measured.Handled);
        }
    }

    /// <summary>
    ///     Registers the reader so that it is level with the old events, without reading them: they were never handled.
    /// </summary>
    private static async Task PrintSpeedAsync(EventStoreFixture f, string what, int keysAtOnce)
    {
        await RegisterAsync(f);
        var measured = new Measured();
        using var host = await StartAsync(f, keysAtOnce, measured);
        await Task.Delay(3000); // To warm up.
        var before = measured.Handled;
        var time = Stopwatch.StartNew();
        await Task.Delay(Window);
        Console.WriteLine($"  {what}: {(measured.Handled - before) / time.Elapsed.TotalSeconds:N0} events a second");
        await host.StopAsync();
    }

    private static Task RegisterAsync(EventStoreFixture f) => f.ExecuteAsync("""
        insert into sales.event_reader (name, position, types)
        select 'speed', position, array['sales.order-changed.v1'] from sales.event_high_water
        on conflict do nothing
        """);

    private static async Task PrintIdleAsync(EventStoreFixture f, string what)
    {
        await RegisterAsync(f);
        await using var copy = await f.StartCopyAsync(s => s.AddSingleton(new Measured())
            .AddEventReader<SalesDbContext>("speed", EventReaderStart.Beginning, r => r.Handle<Handler>()));
        var processor = copy.GetRequiredService<EventReaderProcessor<SalesDbContext>>();
        for (var i = 0; i < 200; i++) await processor.HandleNextAsync("speed");
        var time = Stopwatch.StartNew();
        for (var i = 0; i < 2000; i++) await processor.HandleNextAsync("speed");
        Console.WriteLine($"  a look with {what}: {time.Elapsed.TotalMilliseconds / 2000:N2} ms");
    }

    /// <summary>One key imports, while 1,000 others save an event now and then.</summary>
    private static async Task ImportAsync(EventStoreFixture f, int keysAtOnce)
    {
        await SkipAllAsync(f);
        await RegisterAsync(f);
        var measured = new Measured();
        f.KeyOf = e => $"k{((OrderChanged)e).N % 1000}";
        using var host = await StartAsync(f, keysAtOnce, measured);
        using var stop = new CancellationTokenSource();
        var saved = new ConcurrentDictionary<int, long>();
        var number = 0;
        var importing = AddAsync(f, Import, "'import'", $"'i{keysAtOnce}-' || i % 5000");
        // About 100 a second together, so each of the 1,000 keys saves something every ten seconds.
        var saving = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var n = Interlocked.Increment(ref number);
                await f.InScopeAsync(async (db, store) =>
                {
                    store.Append<Order>(new OrderId(Guid.NewGuid()), new OrderChanged(n));
                    await db.SaveChangesAsync();
                });
                saved[n] = Stopwatch.GetTimestamp();
                await Task.Delay(Random.Shared.Next(20, 60));
            }
        })).ToArray();
        await Task.Delay(Window * 2);
        await stop.CancelAsync();
        await Task.WhenAll(saving);
        await importing;
        await Task.Delay(5000);
        var left = Import + number - measured.Handled;
        var waits = saved.Select(s => measured.Times.TryGetValue(s.Key, out var at)
                ? Stopwatch.GetElapsedTime(s.Value, at).TotalMilliseconds : double.PositiveInfinity).Order().ToArray();
        Console.WriteLine($"  import, {keysAtOnce} keys at once: {waits.Length:N0} events of other keys waited " +
                          $"{waits[waits.Length / 2]:N0} ms (median), {waits[waits.Length * 99 / 100]:N0} ms (99%), " +
                          $"{waits[^1]:N0} ms (longest). Of the import, {left:N0} events were still waiting");
        await host.StopAsync();
    }
}
