using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

/// <summary>A store whose scripts a test runs one by one.</summary>
public sealed class UpgradeDbContext(DbContextOptions<UpgradeDbContext> options) : ShopDbContext(options, "upgrade");

/// <summary>Event 100 to 199 has key "1", 200 to 299 key "2" and so on. Lower ones have no key.</summary>
[Collection(EventStoreFixture.Storms)]
public sealed class EventPartitionTests : EventReaderTestBase, IAsyncLifetime
{
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);

    async Task IAsyncLifetime.InitializeAsync()
    {
        await InitializeAsync();
        _f.KeyOf = e => KeyOf(e is OrderChanged changed ? changed.N : ((OrderNoted)e).N);
    }

    private static string? KeyOf(int n) => Math.Abs(n) < 100 ? null : $"{Math.Abs(n) / 100}";

    /// <summary>Looks for new events all the time, so tests don't have to wait a second for it.</summary>
    private Task<Copy> StartQuickAsync(Action<EventReaderOptions>? options = null, int version = 1,
        bool handleNoted = false) => StartAsync(version: version, handleNoted: handleNoted, configure: s =>
        s.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.PollInterval = TimeSpan.FromTicks(1);
            options?.Invoke(o);
        }));

    private static void Fails(Copy copy, params int[] numbers) => copy.Hooks.OnEvent = (_, n) =>
        numbers.Contains(n) ? throw new InvalidOperationException($"{n} fails") : Task.CompletedTask;

    private static async Task ReadAllAsync(Copy copy)
    {
        while (await copy.NextAsync())
        {
        }
    }

    private static async Task<EventReaderStatus> StatusAsync(Copy copy) =>
        Assert.Single(await InSalesAsync(copy, db => db.GetEventReaderStatusAsync()));

    private static Task<List<EventReaderKeyStatus>> KeysAsync(Copy copy) =>
        InSalesAsync(copy, db => db.GetEventReaderKeyStatusAsync(Reader));

    private async Task<bool> ResendAsync(Copy copy, int n)
    {
        var record = (await _f.StoredAsync()).First(e => e.N == n).RecordId;
        return await InSalesAsync(copy, db => db.ResendEventsAsync(Reader, "order", record));
    }

    /// <summary>Lets the copy's handler wait at these events until the test says so.</summary>
    private static Gate Hold(Copy copy, params int[] numbers)
    {
        var gate = new Gate();
        copy.Hooks.OnEvent = async (_, n) =>
        {
            if (!numbers.Contains(n)) return;
            gate.Reached.Enqueue(n);
            await gate.Open.Task;
        };
        return gate;
    }

    private sealed class Gate
    {
        public ConcurrentQueue<int> Reached { get; } = [];
        public TaskCompletionSource Open { get; } = new();

        public Task WaitForAsync(int count) => WaitUntilAsync(() => Task.FromResult(Reached.Count >= count));
    }

    // ---- Keys next to each other

    [Fact]
    public async Task A_backlog_in_one_key_does_not_hold_up_a_new_event_of_another_key()
    {
        var copy = await StartQuickAsync();
        await SaveAsync(Enumerable.Range(100, 60).ToArray());
        for (var i = 0; i < 5; i++) Assert.True(await copy.NextAsync());

        // A key that no reader has seen before, and an event without a key.
        await SaveAsync(200);
        await SaveAsync(1);
        for (var i = 0; i < 5; i++) Assert.True(await copy.NextAsync());
        var handled = await HandledAsync();
        Assert.Contains(200, handled);
        Assert.Contains(1, handled);
        await ReadAllAsync(copy);
        Assert.Equal(Enumerable.Range(100, 60), (await HandledAsync()).Where(n => KeyOf(n) == "1"));
        Assert.Equal(62, (await HandledAsync()).Length);
        // Keys with nothing to do take no space.
        Assert.Equal(0L, await _f.ExecuteAsync("select count(*) from sales.event_reader_key"));
    }

    [Fact]
    public async Task Copies_handle_different_keys_at_the_same_time_but_never_the_same_key()
    {
        var one = await StartQuickAsync();
        var two = await StartQuickAsync();
        await SaveAsync(100, 101);
        var gate = Hold(one, 100);
        var busy = one.NextAsync();
        await gate.WaitForAsync(1);

        await SaveAsync(102); // Another record with the same key.
        await SaveAsync(200, 201);
        await ReadUntilAsync(two, 2);
        await ReadsNothingAsync(two);
        await AssertHandledAsync(200, 201);

        gate.Open.SetResult();
        Assert.True(await busy);
        await ReadUntilAsync(two, 5);
        // The first copy wrote 100 down before it waited.
        await AssertHandledAsync(100, 200, 201, 101, 102);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task One_copy_handles_as_many_keys_at_once_as_it_is_told(int keys)
    {
        var hooks = new Hooks();
        int running = 0, most = 0;
        hooks.OnEvent = async (_, _) =>
        {
            var now = Interlocked.Increment(ref running);
            lock (hooks) most = Math.Max(most, now);
            await Task.Delay(200);
            Interlocked.Decrement(ref running);
        };
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton(hooks);
        builder.Services.AddDbContext<SalesDbContext>(o => o.UseNpgsql(_f.App));
        builder.Services.AddEventStore<SalesDbContext>(e => e.Add<OrderChanged>());
        builder.Services.AddEventReader<SalesDbContext>(Reader, EventReaderStart.Beginning,
            r => r.Handle<SalesHandler>().HandleKeysAtOnce(keys));
        builder.Services.ConfigureEventReaders<SalesDbContext>(o => o.PollInterval = TimeSpan.FromMilliseconds(10));
        for (var n = 100; n <= 600; n += 100) await SaveAsync(n);
        using var host = builder.Build();
        await host.StartAsync();
        await WaitUntilAsync(async () => (await HandledAsync()).Length == 6);
        await host.StopAsync();
        Assert.Equal(keys, most);
        Assert.Throws<ArgumentOutOfRangeException>(() => new ServiceCollection().AddEventReader<SalesDbContext>("none",
            EventReaderStart.Now, r => r.HandleKeysAtOnce(0)));
    }

    /// <summary>
    ///     A new event of a key that is locked can't wake that key. Whatever happens to the event that is being handled,
    ///     the new one must not be forgotten.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_event_that_is_found_while_its_key_is_busy_is_not_forgotten(bool fails)
    {
        var one = await StartQuickAsync(o => o.RetryDelays = [Never]);
        var two = await StartQuickAsync();
        await SaveAsync(100);
        var gate = Hold(one, 100);
        var hold = one.Hooks.OnEvent;
        if (fails)
            one.Hooks.OnEvent = async (db, n) =>
            {
                await hold(db, n);
                throw new InvalidOperationException($"{n} fails");
            };
        var busy = one.NextAsync();
        await gate.WaitForAsync(1);
        await SaveAsync(101);
        await WaitUntilAsync(async () =>
        {
            Assert.False(await two.NextAsync());
            return 2L.Equals(await _f.ExecuteAsync("select position from sales.event_reader"));
        });
        gate.Open.SetResult();
        Assert.True(await busy);
        await ReadAllAsync(two);
        await AssertHandledAsync(fails ? [101] : [100, 101]);
    }

    /// <summary>
    ///     One copy finds that a key has nothing to do, while another one has just seen a new event of that key but
    ///     couldn't wake it, because the key was locked.
    /// </summary>
    [Fact]
    public async Task A_key_is_not_put_to_rest_while_another_copy_looks_for_keys()
    {
        var copy = await StartQuickAsync();
        await SaveAsync(100);
        Assert.True(await copy.NextAsync());
        await SaveAsync(101);
        await InSalesAsync(copy, db => db.AdvanceEventStoreAsync());

        await using var one = new NpgsqlConnection(_f.Owner);
        await one.OpenAsync();
        await using var resting = await one.BeginTransactionAsync();
        await using (var locking = new NpgsqlCommand("select from sales.event_reader_key for no key update", one))
            await locking.ExecuteNonQueryAsync();

        await using var two = new NpgsqlConnection(_f.Owner);
        await two.OpenAsync();
        await using var looking = await two.BeginTransactionAsync();
        await using (var find = new NpgsqlCommand($"select sales.event_find_keys('{Reader}')", two))
            await find.ExecuteNonQueryAsync();

        await using var rest = new NpgsqlCommand("select sales.event_key_rest(k) from sales.event_reader_key k", one);
        var rested = rest.ExecuteNonQueryAsync();
        await Task.Delay(200);
        await looking.CommitAsync();
        await rested;
        await resting.CommitAsync();

        await ReadAllAsync(copy);
        await AssertHandledAsync(100, 101);
    }

    [Fact]
    public async Task A_key_that_is_only_waiting_for_a_retry_is_woken_by_a_new_event_and_by_a_resend()
    {
        var copy = await StartQuickAsync(o => o.RetryDelays = [Never]);
        Fails(copy, 100);
        await SaveAsync(100);
        await ReadAllAsync(copy);
        Assert.Equal((1, 0), await SetAsideAsync());
        await SaveAsync(101);
        await ReadAllAsync(copy);
        await AssertHandledAsync(101);
        Fails(copy);
        Assert.True(await ResendAsync(copy, 100));
        await ReadAllAsync(copy);
        await AssertHandledAsync(101, 100);
        Assert.Equal(0L, await _f.ExecuteAsync("select count(*) from sales.event_reader_key"));
    }

    /// <summary>
    ///     An operator, or a copy that reports a failure late, can lock a key that is asleep. Someone who finds a new
    ///     event of that key can't wake it then, and it may stay asleep, because the transaction is undone for example.
    /// </summary>
    [Theory]
    [InlineData("event_set_aside('write-down', 'stop', 'order', (select record_id from sales.event_parked), null)", true)]
    [InlineData("event_set_aside('write-down', 'stop', 'order', (select record_id from sales.event_parked), null)", false)]
    [InlineData("event_failed('write-down', 1, 0, 1, 'order', 'x', 1, null, 'late', '{1s}', 9, 9, '1')", true)]
    [InlineData("event_resend('write-down', 'order', (select record_id from sales.event_parked))", false)]
    public async Task A_new_event_is_not_forgotten_when_its_sleeping_key_is_locked(string call, bool commit)
    {
        var copy = await StartQuickAsync(o => o.RetryDelays = [Never]);
        Fails(copy, 100);
        await SaveAsync(100);
        await ReadAllAsync(copy);
        Assert.Equal((1, 0), await SetAsideAsync());
        Fails(copy);

        await using var connection = new NpgsqlConnection(_f.Owner);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"select sales.{call}", connection))
            await command.ExecuteNonQueryAsync();
        // Another key's event before it is handled meanwhile, and nothing hangs.
        await SaveAsync(200);
        await SaveAsync(101);
        await ReadAllAsync(copy);
        await AssertHandledAsync(200);

        if (commit) await transaction.CommitAsync();
        else await transaction.RollbackAsync();
        await ReadAllAsync(copy);
        await AssertHandledAsync(200, 101);
    }

    /// <summary>The key is asleep and gets its first event back, while someone else holds it for a moment.</summary>
    [Fact]
    public async Task A_resend_waits_for_who_holds_the_key()
    {
        var copy = await StartQuickAsync(o => o.RetryDelays = [Never]);
        Fails(copy, 100);
        await SaveAsync(100);
        await ReadAllAsync(copy);
        Fails(copy);
        await using var connection = new NpgsqlConnection(_f.Owner);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand("select from sales.event_reader_key for no key update", connection))
            await command.ExecuteNonQueryAsync();
        var resending = ResendAsync(copy, 100);
        await Task.Delay(200);
        Assert.False(resending.IsCompleted);
        await transaction.RollbackAsync();
        Assert.True(await resending);
        await ReadAllAsync(copy);
        await AssertHandledAsync(100);
    }

    // ---- Which key an event has

    [Fact]
    public async Task All_events_of_a_record_need_the_same_key()
    {
        var id = new OrderId(Guid.NewGuid());
        Task AppendAsync(int n) => _f.InScopeAsync(async (db, store) =>
        {
            store.Append<Order>(id, new OrderChanged(n));
            await db.SaveChangesAsync();
        });
        await AppendAsync(100);
        foreach (var other in (int[])[200, 1])
        {
            var error = await Assert.ThrowsAsync<DbUpdateException>(() => AppendAsync(other));
            var postgres = Assert.IsType<PostgresException>(error.InnerException);
            Assert.Contains("have another partition key", postgres.MessageText);
            Assert.Equal(PostgresErrorCodes.IntegrityConstraintViolation, postgres.SqlState);
        }

        await AppendAsync(101);
        Assert.Equal((int[])[1, 2], (await _f.StoredAsync()).Select(e => e.OrderNumber));
        // Raised by an aggregate instead: two keys in one save.
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveAsync(100, 200));
        Assert.Equal(2, (await _f.StoredAsync()).Count);
    }

    [Fact]
    public async Task A_trigger_of_the_application_can_set_the_key()
    {
        await _f.ExecuteAsync("""
            create function sales.key_from_login() returns trigger language plpgsql as
            $$ begin new.partition_key := 'set by trigger'; return new; end $$;
            create trigger a_key before insert on sales.event_store
                for each row execute function sales.key_from_login();
            """);
        await SaveAsync(100);
        Assert.Equal("set by trigger|set by trigger", await _f.ExecuteAsync(
            "select e.partition_key || '|' || r.partition_key from sales.event_store e join sales.event_record r using (record_id)"));
    }

    [Fact]
    public void The_key_function_can_be_given_once()
    {
        var events = new EventDeclarations().PartitionBy(_ => "a");
        Assert.Throws<InvalidOperationException>(() => events.PartitionBy(_ => "b"));
        Assert.Throws<ArgumentNullException>(() => new EventDeclarations().PartitionBy(null!));
    }

    // ---- Pausing

    [Fact]
    public async Task Too_many_failures_in_one_key_pause_only_that_key()
    {
        var copy = await StartQuickAsync(o =>
        {
            o.RetryDelays = [Never];
            o.MaxSetAside = 2;
        });
        Fails(copy, 100, 101, 102, 200);
        for (var n = 100; n <= 103; n++) await SaveAsync(n);
        await SaveAsync(200);
        await SaveAsync(201);
        await ReadAllAsync(copy);
        await AssertHandledAsync(201);

        var status = await StatusAsync(copy);
        Assert.Contains("Too many records are set aside. Last error", status.Paused);
        Assert.Equal((1, 3, 2), (status.PausedKeys, status.SetAside, status.Position));
        var keys = await KeysAsync(copy);
        Assert.Equal(["1", "2"], keys.Select(k => k.PartitionKey));
        Assert.Equal((2, 3, 2), (keys[0].Position, keys[0].NextPosition, keys[0].SetAside));
        Assert.NotNull(keys[0].NextOccurredAt);
        Assert.NotNull(keys[0].Paused);
        Assert.Equal((null, 1), (keys[1].NextPosition, keys[1].SetAside));
        Assert.Null(keys[1].Paused);

        // New events don't start it again, and neither does a resend.
        Fails(copy);
        await SaveAsync(104);
        Assert.True(await ResendAsync(copy, 100));
        await ReadAllAsync(copy);
        await AssertHandledAsync(201);

        Assert.False(await InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader, "2")));
        Assert.True(await InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader, "1")));
        await ReadAllAsync(copy);
        // The resent record first.
        await AssertHandledAsync(201, 100, 102, 103, 104);
        Assert.Null((await StatusAsync(copy)).Paused);
    }

    [Fact]
    public async Task Too_many_failures_in_total_pause_all_keys()
    {
        var copy = await StartQuickAsync(o =>
        {
            o.RetryDelays = [Never];
            o.MaxSetAside = 2;
            o.MaxSetAsideInTotal = 3;
        });
        Fails(copy, 100, 200, 300, 400);
        for (var n = 100; n <= 500; n += 100) await SaveAsync(n);
        await ReadAllAsync(copy);
        var status = await StatusAsync(copy);
        Assert.Contains("Too many records are set aside in total", status.Paused);
        Assert.Equal((0, 3), (status.PausedKeys, status.SetAside));
        var before = await HandledAsync();
        await SaveAsync(600);
        await ReadsNothingAsync(copy);
        Assert.Equal(before, await HandledAsync());

        // Only one key can't be resumed: the reader as a whole is paused.
        Fails(copy);
        Assert.False(await InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader, "4")));
        Assert.True(await InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader)));
        await ReadAllAsync(copy);
        Assert.Equal((int[])[400, 500, 600], (await HandledAsync()).Order());
    }

    [Fact]
    public async Task The_total_can_not_be_lower_than_the_limit_of_one_key() =>
        Assert.Contains("MaxSetAsideInTotal", (await Assert.ThrowsAsync<InvalidOperationException>(() =>
            StartQuickAsync(o => o.MaxSetAsideInTotal = 999))).Message);

    [Fact]
    public async Task The_event_that_a_key_is_at_can_be_set_aside_from_outside()
    {
        var copy = await StartQuickAsync();
        await SaveAsync(100);
        await SaveAsync(200);
        await SaveAsync(201);
        await LookAsync(copy);
        Assert.Null(await InSalesAsync(copy, db => db.SetAsideCurrentEventAsync(Reader, "crashes")));
        var aside = await InSalesAsync(copy, db => db.SetAsideCurrentEventAsync(Reader, "crashes", "2"));
        Assert.Equal((2, "2"), (aside!.Position, aside.PartitionKey));
        // With a record, its key is known.
        var record = (await _f.StoredAsync())[2].RecordId;
        aside = await InSalesAsync(copy, db => db.StopRecordAsync(Reader, "order", record, "crashes"));
        Assert.Equal((3, "2"), (aside!.Position, aside.PartitionKey));
        await ReadAllAsync(copy);
        await AssertHandledAsync(100);
        Assert.Equal((2, 2), await SetAsideAsync());
    }

    // ---- Versions

    [Fact]
    public async Task A_newer_version_takes_over_all_keys_at_once_after_the_events_that_are_being_handled()
    {
        var one = await StartQuickAsync();
        var two = await StartQuickAsync();
        await SaveAsync(100, 101);
        await SaveAsync(200, 201);
        await SaveAsync(300);
        await SaveAsync(400);
        var first = Hold(one, 100, 200, 300, 400);
        var second = Hold(two, 100, 200, 300, 400);
        Task<bool>[] busy = [one.NextAsync(), two.NextAsync()];
        await first.WaitForAsync(1);
        await second.WaitForAsync(1);

        var starting = StartQuickAsync(version: 2, handleNoted: true);
        first.Open.SetResult();
        Assert.True(await busy[0]);
        await Task.Delay(300);
        Assert.False(starting.IsCompleted);
        // Nothing new starts while the newer version waits, not even in a key that is free.
        Assert.False(await one.NextAsync());
        second.Open.SetResult();
        Assert.True(await busy[1]);
        var latest = await starting;

        await ReadsNothingAsync(one);
        await ReadsNothingAsync(two);
        await SaveAsync(500);
        await ReadUntilAsync(latest, 7);
        Assert.Equal((int[])[100, 101, 200, 201, 300, 400, 500], (await HandledAsync()).Order());
    }

    /// <summary>With a shared row lock, a new version would wait until the readers have nothing to do.</summary>
    [Fact]
    public async Task Busy_readers_do_not_keep_a_newer_version_waiting()
    {
        for (var key = 1; key <= 8; key++) await SaveAsync(Enumerable.Range(key * 100, 99).ToArray());
        var copies = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => StartQuickAsync()));
        foreach (var copy in copies) copy.Hooks.OnEvent = (_, _) => Task.Delay(30);
        using var stop = new CancellationTokenSource();
        var reading = copies.Select(c => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested) await c.NextAsync();
        })).ToArray();
        await WaitUntilAsync(async () => (await HandledAsync()).Length > 20);

        var time = Stopwatch.StartNew();
        await StartQuickAsync(version: 2, handleNoted: true);
        var took = time.Elapsed;
        var handled = (await HandledAsync()).Length;
        await Task.Delay(200);
        Assert.Equal(handled, (await HandledAsync()).Length);
        await stop.CancelAsync();
        await Task.WhenAll(reading);
        Assert.True(handled < 8 * 99, "The readers were done before the newer version started.");
        Assert.True(took < TimeSpan.FromSeconds(3), $"It took {took}.");
    }

    [Fact]
    public async Task Records_that_wait_for_a_newer_version_continue_in_every_key_when_it_returns()
    {
        var old = await StartQuickAsync();
        await StartQuickAsync(version: 2, handleNoted: true);
        Task SetVersionAsync(int version) => InSalesAsync(old, async db =>
        {
            await db.SetEventReaderVersionAsync(Reader, version);
            return 0;
        });
        await SetVersionAsync(1);
        for (var key = 1; key <= 3; key++)
        {
            var n = key * 100;
            await _f.InScopeAsync(async (db, _) =>
            {
                var order = NewOrder(n);
                order.RaiseEvent(new OrderNoted(-n - 1));
                order.RaiseEvent(new OrderChanged(n + 2));
                db.Add(order);
                await db.SaveChangesAsync();
            });
        }

        await ReadAllAsync(old);
        Assert.Equal((int[])[100, 200, 300], (await HandledAsync()).Order());
        Assert.Equal((3, 0), ((await StatusAsync(old)).Waiting, (await StatusAsync(old)).SetAside));
        Assert.All(await KeysAsync(old), k => Assert.Equal((1, 0, null), (k.Waiting, k.SetAside, k.NextPosition)));

        await ReadUntilAsync(await StartQuickAsync(version: 2, handleNoted: true), 9);
        var handled = await HandledAsync();
        for (var n = 100; n <= 300; n += 100)
            Assert.Equal([n, -n - 1, n + 2], handled.Where(h => KeyOf(h) == KeyOf(n)));
    }

    /// <summary>A key with a record that is set aside keeps its row, and with it a bookmark.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_event_type_is_only_handled_for_events_that_were_not_passed_yet(bool setAside)
    {
        var old = await StartQuickAsync(o => o.RetryDelays = [Never]);
        if (setAside) Fails(old, 1);
        await SaveAsync(1);
        await ReadAllAsync(old);
        await _f.InScopeAsync(async (db, store) =>
        {
            store.Append<Order>(new OrderId(Guid.NewGuid()), new OrderNoted(-2));
            await db.SaveChangesAsync();
        });
        await ReadAllAsync(old);
        Assert.Equal(2, (await StatusAsync(old)).HighWater);

        var latest = await StartQuickAsync(version: 2, handleNoted: true);
        await _f.InScopeAsync(async (db, store) =>
        {
            store.Append<Order>(new OrderId(Guid.NewGuid()), new OrderNoted(-3));
            await db.SaveChangesAsync();
        });
        await ReadAllAsync(latest);
        await AssertHandledAsync(setAside ? [-3] : [1, -3]);
    }

    [Fact]
    public async Task Resuming_and_resending_wait_until_the_version_has_changed()
    {
        var copy = await StartQuickAsync();
        await using var connection = new NpgsqlConnection(_f.Owner);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var command = new NpgsqlCommand($"select sales.event_set_version('{Reader}', 1)", connection))
            await command.ExecuteNonQueryAsync();
        // Nothing is paused or set aside, so only the version can hold them up.
        var resuming = InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader));
        var resending = InSalesAsync(copy, db => db.ResendEventsAsync(Reader, "order", "none"));
        await Task.Delay(200);
        Assert.False(resuming.IsCompleted);
        Assert.False(resending.IsCompleted);
        await transaction.CommitAsync();
        Assert.False(await resuming);
        Assert.False(await resending);
    }

    // ---- Upgrade

    [Fact]
    public async Task Readers_from_before_partition_keys_carry_on_where_they_were()
    {
        await _f.ExecuteAsync($"""
            create schema upgrade;
            {EventStoreScripts.Create("upgrade")}
            {EventStoreScripts.CreateReaders("upgrade")}
            {EventStoreScripts.CreateFailures("upgrade")}
            {EventStoreScripts.CreateVersions("upgrade")}
            select upgrade.event_declare(array['sales.order-changed.v1']);
            select upgrade.event_register(name, 1, true, array['sales.order-changed.v1'])
            from unnest(array['behind', 'new', 'paused', 'level']) name;
            insert into upgrade.event_store (event_id, record_type, record_id, type, payload, occurred_at)
            select gen_random_uuid(), 'order', 'r' || n % 3, 'sales.order-changed.v1', n::text, now()
            from generate_series(1, 9) n;
            update upgrade.event_high_water set position = 9;
            -- "behind" has handled 1 and 2. Record r0 failed at event 3, is set aside, and waits with 6 and 9.
            select upgrade.event_done('behind', 1, 0, 1, 'order', 'r1', 1, false);
            select upgrade.event_done('behind', 1, 1, 2, 'order', 'r2', 1, false);
            select upgrade.event_failed('behind', 1, 2, 3, 'order', 'r0', 1, null, 'fails', array[interval '1 hour'], 1000);
            select upgrade.event_done('behind', 1, 3, 4, 'order', 'r1', 2, false);
            select upgrade.event_done('level', 1, 0, 9, 'order', 'r0', 3, false);
            """);
        await _f.ExecuteAsync("""
            do $$ begin
                perform upgrade.event_failed('paused', 1, 0, 1, 'order', 'r1', 1, null, 'fails', array[interval '1 hour'], 1);
                perform upgrade.event_failed('paused', 1, 1, 2, 'order', 'r2', 1, null, 'fails', array[interval '1 hour'], 1);
            end $$;
            """);
        Assert.Equal("fails", await _f.ExecuteAsync("select error from upgrade.event_parked where reader = 'behind'"));

        await _f.ExecuteAsync(EventStoreScripts.CreatePartitions("upgrade"));

        // A copy that still works without keys stops before its handlers run.
        var old = await Assert.ThrowsAsync<PostgresException>(() =>
            _f.ExecuteAsync("select * from upgrade.event_next('behind', 1)"));
        Assert.Equal(PostgresErrorCodes.UndefinedFunction, old.SqlState);

        await using var db = new UpgradeDbContext(new DbContextOptionsBuilder<UpgradeDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(_f.Owner) { Options = "" }.ConnectionString).Options);
        // New events with a key, in the same store.
        db.Add(new EventStoreEntry
        {
            EventId = Guid.NewGuid(), RecordType = "order", RecordId = "keyed", PartitionKey = "a",
            Type = "sales.order-changed.v1", Payload = "10", OccurredAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        await WaitUntilAsync(async () => await db.AdvanceEventStoreAsync() == 10);

        async Task<int[]> ReadAsync(string reader)
        {
            var read = new List<int>();
            while (true)
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var stored = await db.NextEventAsync(reader, 1);
                if (stored is { Position: > 0 })
                {
                    read.Add(int.Parse(stored.Payload));
                    await db.EventDoneAsync(reader, 1, stored);
                }

                await transaction.CommitAsync();
                if (stored is null) return [.. read];
            }
        }

        var status = (await db.GetEventReaderStatusAsync()).ToDictionary(s => s.Reader);
        Assert.Equal((4, 1), (status["behind"].Position, status["behind"].SetAside));
        Assert.Equal((1, 1, 1), (status["paused"].Position, status["paused"].SetAside, status["paused"].PausedKeys));
        Assert.Contains("Too many records", status["paused"].Paused);

        Assert.Equal((int[])[5, 7, 8, 10], (await ReadAsync("behind")).Order());
        Assert.Equal((int[])[1, 2, 3, 4, 5, 6, 7, 8, 9, 10], (await ReadAsync("new")).Order());
        Assert.Equal((int[])[10], await ReadAsync("level"));
        // The empty key is paused, and the new key isn't.
        Assert.Equal((int[])[10], await ReadAsync("paused"));
        Assert.True(await db.ResumeEventReaderAsync("paused"));
        Assert.Equal((int[])[2, 3, 5, 6, 8, 9], await ReadAsync("paused"));

        Assert.True(await db.ResendEventsAsync("behind", "order", "r0"));
        Assert.Equal((int[])[3, 6, 9], await ReadAsync("behind"));
        Assert.True(await db.ResendEventsAsync("paused", "order", "r1"));
        Assert.Equal((int[])[1, 4, 7], await ReadAsync("paused"));
    }

    // ---- Storm

    /// <summary>
    ///     Many keys that are busy for a moment and then idle again, five processes that handle four keys at once and get
    ///     killed, failing records, saves that are rolled back, a version that keeps changing, and an operator who stops
    ///     and resends records, and sometimes changes their mind.
    /// </summary>
    [Fact]
    public async Task In_a_storm_with_many_keys_nothing_is_lost_repeated_or_out_of_order_within_a_key()
    {
        // The number says which record it is: 10,000 per record. Three records share a key.
        const int records = 36;
        _f.KeyOf = e => $"key {(e is OrderChanged c ? c.N : ((OrderNoted)e).N) / 10000 % (records / 3)}";
        var saved = new List<int>[records];
        using var stop = new CancellationTokenSource();
        int[] versions = [1, 1, 2, 2, 2];
        // Postgres allows 100 connections by default, and other tests run at the same time.
        var connection = $"{_f.App};Maximum Pool Size=6";
        var workers = versions.Select(v => Worker.Start(connection, v, 4)).ToArray();
        var operatorCopy = await _f.StartCopyAsync();
        int switches = 0, killed = 0;
        try
        {
            await WaitUntilAsync(async () => 2L.Equals(await _f.ExecuteAsync(
                "select count(distinct version) from sales.event_copy where reader = 'one'")));
            var saving = Enumerable.Range(0, records).Select(r => Task.Run(async () =>
            {
                saved[r] = [];
                var id = new OrderId(Guid.NewGuid());
                while (!stop.IsCancellationRequested)
                {
                    await using var scope = _f.Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    var numbers = Enumerable.Range(r * 10000 + saved[r].Count, Random.Shared.Next(1, 4)).ToArray();
                    foreach (var n in numbers)
                        scope.ServiceProvider.GetRequiredService<IEventStore>().Append<Order>(id,
                            Random.Shared.Next(4) == 0 ? new OrderNoted(n) : new OrderChanged(n));
                    await db.SaveChangesAsync();
                    if (Random.Shared.Next(3) == 0) await Task.Delay(Random.Shared.Next(30));
                    if (Random.Shared.Next(10) > 0)
                    {
                        await transaction.CommitAsync();
                        saved[r].AddRange(numbers);
                    }

                    // Usually long enough for the key to become idle.
                    await Task.Delay(Random.Shared.Next(20, 600));
                }
            })).ToArray();
            var switching = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(Random.Shared.Next(50, 400));
                    await using var scope = operatorCopy.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<SalesDbContext>()
                        .SetEventReaderVersionAsync("one", switches % 2 + 1);
                    switches++;
                }
            });
            var operating = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(Random.Shared.Next(30));
                    await using var scope = operatorCopy.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    var stored = await _f.ExecuteAsync(
                        "select record_id from sales.event_parked where reader = 'one' order by random() limit 1");
                    if (stored is not string record) continue;
                    if (Random.Shared.Next(2) == 0) await db.StopRecordAsync("one", "order", record, "stopped");
                    else await db.ResendEventsAsync("one", "order", record);
                    await Task.Delay(Random.Shared.Next(30));
                    if (Random.Shared.Next(2) == 0) await transaction.CommitAsync();
                }
            });
            var killing = Task.Run(async () =>
            {
                for (var i = 0; !stop.IsCancellationRequested; i = (i + 1) % workers.Length)
                {
                    await Task.Delay(1500);
                    workers[i].Kill();
                    await workers[i].WaitForExitAsync();
                    workers[i].Dispose();
                    workers[i] = Worker.Start(connection, versions[i], 4);
                    killed++;
                }
            });
            await Task.Delay(TimeSpan.FromSeconds(12));
            await WaitUntilAsync(async () => switches >= 25 && killed >= 6 && saved.All(s => s?.Count > 10) &&
                2L.Equals(await _f.ExecuteAsync(
                    "select count(distinct version) from public.handled where reader = 'one'")));
            await stop.CancelAsync();
            await Task.WhenAll([.. saving, switching, operating, killing]);

            await using (var scope = operatorCopy.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<SalesDbContext>().SetEventReaderVersionAsync("one", 2);
            await _f.ExecuteAsync(
                "select count(sales.event_resend('one', record_type, record_id)) from sales.event_parked where reader = 'one'");
            var good = saved.Where(s => !Worker.AlwaysFails(s[0])).Sum(s => s.Count);
            var changes = (await _f.StoredAsync()).Count(e => e.Type == "sales.order-changed.v1");
            await WaitUntilAsync(async () => (await HandledByAsync("one")).Length >= good &&
                                             (await HandledByAsync("two")).Length >= changes);
            // A record that has caught up is only forgotten the next time the reader looks at it.
            await WaitUntilAsync(async () => (await SetAsideAsync("one")).SetAside == 2);
            await Task.Delay(300); // Time for a repeat to show up.
            Assert.Equal(2, (await SetAsideAsync("one")).SetAside);
            // Nothing is left on the list but the keys of the two records that always fail.
            await WaitUntilAsync(async () => "one,one".Equals(await _f.ExecuteAsync(
                "select string_agg(reader, ',') from sales.event_reader_key")));
        }
        finally
        {
            foreach (var worker in workers)
            {
                worker.Kill();
                worker.Dispose();
            }
        }

        var one = (await HandledByAsync("one")).ToLookup(n => n / 10000);
        for (var r = 0; r < records; r++)
            Assert.Equal(Worker.AlwaysFails(saved[r][0]) ? [] : saved[r], one[r]);
        // The second reader never fails, so its events are in order across the records of a key too.
        var two = (await HandledByAsync("two")).ToLookup(n => n / 10000 % (records / 3));
        var stored = (await _f.StoredAsync()).Where(e => e.Type == "sales.order-changed.v1")
            .ToLookup(e => e.N / 10000 % (records / 3), e => e.N);
        for (var key = 0; key < records / 3; key++) Assert.Equal(stored[key], two[key]);
    }
}
