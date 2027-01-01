using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

/// <summary>What a test wants to happen in one copy's handler, and what it saw.</summary>
public sealed class Hooks
{
    /// <summary>The token that the handler got.</summary>
    public CancellationToken Token { get; set; }

    public Func<DbContext, int, Task> OnEvent { get; set; } = (_, _) => Task.CompletedTask;
    public ConcurrentQueue<string> Trace { get; } = [];
}

/// <summary>Writes each event to the "handled" table, in the reader's transaction.</summary>
public abstract class WriteDown<TContext>(TContext db, Hooks hooks) where TContext : ShopDbContext
{
    protected async Task WriteAsync(int n, CancellationToken cancellationToken)
    {
        hooks.Token = cancellationToken;
        hooks.Trace.Enqueue("handler");
        await db.Database.ExecuteSqlAsync($"insert into public.handled (n) values ({n})");
        await hooks.OnEvent(db, n);
    }
}

public sealed class SalesHandler(SalesDbContext db, Hooks hooks)
    : WriteDown<SalesDbContext>(db, hooks), IEventHandler<OrderChanged>
{
    public Task HandleAsync(OrderChanged e, CancellationToken cancellationToken) =>
        WriteAsync(e.N, cancellationToken);
}

public sealed class NotedHandler(SalesDbContext db, Hooks hooks)
    : WriteDown<SalesDbContext>(db, hooks), IEventHandler<OrderNoted>
{
    public Task HandleAsync(OrderNoted e, CancellationToken cancellationToken) =>
        WriteAsync(e.N, cancellationToken);
}

public sealed class ReturnsHandler(ReturnsDbContext db, Hooks hooks)
    : WriteDown<ReturnsDbContext>(db, hooks), IEventHandler<OrderChanged>
{
    public Task HandleAsync(OrderChanged e, CancellationToken cancellationToken) =>
        WriteAsync(e.N, cancellationToken);
}

/// <summary>Adds an order through EF Core and leaves saving to the reader.</summary>
public sealed class AddOrderHandler(SalesDbContext db) : IEventHandler<OrderChanged>
{
    public Task HandleAsync(OrderChanged e, CancellationToken cancellationToken)
    {
        db.Add(new Order(new OrderId(Guid.NewGuid())) { Note = $"n={e.N}" });
        return Task.CompletedTask;
    }
}

public sealed class CurrentCustomer
{
    public string? Name { get; set; }
}

public sealed class CustomerStep(CurrentCustomer customer, Hooks hooks) : IEventReaderStep
{
    public async Task RunAsync(EventReaderStepContext context, CancellationToken cancellationToken)
    {
        hooks.Trace.Enqueue($"step {context.Reader} {context.Event.OrderNumber}");
        customer.Name = context.Event.RecordId;
        await using var command = context.Connection.CreateCommand();
        command.Transaction = context.Transaction;
        command.CommandText = "select set_config('app.customer', 'from-step', true)";
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

/// <summary>Skipped on a server that has prepared transactions off, which is the default.</summary>
public sealed class PreparedTransactionsTheoryAttribute : TheoryAttribute
{
    public PreparedTransactionsTheoryAttribute()
    {
        using var connection = new NpgsqlConnection(EventStoreFixture.Server);
        connection.Open();
        using var command = new NpgsqlCommand("show max_prepared_transactions", connection);
        if (command.ExecuteScalar() is "0")
            Skip = "Needs a Postgres with max_prepared_transactions above 0. See docker-compose.yml.";
    }
}

public enum Mood
{
    Happy,
    Sad
}

public sealed class KillsConnectionOnce(Hooks hooks) : IEventReaderStep
{
    public async Task RunAsync(EventReaderStepContext context, CancellationToken cancellationToken)
    {
        if (hooks.Trace.Contains("killed")) return;
        hooks.Trace.Enqueue("killed");
        await context.Connection.CloseAsync();
    }
}

/// <summary>Renames every column that has no fixed name, like the packages for snake case do.</summary>
public sealed class RenamingDbContext(DbContextOptions<RenamingDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.AddEventStore("sales");

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.Conventions.Add(_ => new Renaming());

    private sealed class Renaming : IPropertyAddedConvention
    {
        public void ProcessPropertyAdded(IConventionPropertyBuilder propertyBuilder,
            IConventionContext<IConventionPropertyBuilder> context) =>
            propertyBuilder.HasColumnName($"renamed_{propertyBuilder.Metadata.Name}");
    }
}

/// <summary>What the tests of event readers share.</summary>
public abstract class EventReaderTestBase : IAsyncLifetime
{
    protected const string Reader = "write-down";
    protected EventStoreFixture _f = null!;

    public async Task InitializeAsync()
    {
        _f = await EventStoreFixture.CreateAsync();
        await _f.ExecuteAsync("""
            create table public.handled (id bigserial primary key, n int not null, reader text, version int);
            grant insert on public.handled to public;
            grant usage on sequence public.handled_id_seq to public;
            """);
    }

    public async Task DisposeAsync() => await _f.DisposeAsync();

    protected sealed class Copy(ServiceProvider services)
    {
        public ServiceProvider Services => services;
        public Hooks Hooks => services.GetRequiredService<Hooks>();

        public Task<bool> NextAsync(string reader = Reader) =>
            services.GetRequiredService<EventReaderProcessor<SalesDbContext>>().HandleNextAsync(reader);
    }

    protected async Task<Copy> StartAsync(EventReaderStart start = EventReaderStart.Beginning,
        Action<IServiceCollection>? configure = null, string? connection = null, int version = 1,
        bool handleNoted = false) =>
        new(await _f.StartCopyAsync(services =>
        {
            services.AddSingleton<Hooks>();
            if (connection is not null)
                services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(connection).UseEventStore(sp));
            services.ConfigureEventReaders<SalesDbContext>(o =>
            {
                o.RetryDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 9)];
                o.InterruptedDelays = [.. Enumerable.Repeat(TimeSpan.FromMilliseconds(20), 4)];
            });
            configure?.Invoke(services);
            services.AddEventReader<SalesDbContext>(Reader, start, r =>
            {
                r.Handle<SalesHandler>();
                if (handleNoted) r.Handle<NotedHandler>();
            }, version);
        }));

    protected static Order NewOrder(params int[] numbers)
    {
        var order = new Order(new OrderId(Guid.NewGuid()));
        foreach (var n in numbers) order.RaiseEvent(new OrderChanged(n));
        return order;
    }

    protected Task SaveAsync(params int[] numbers) => _f.InScopeAsync(async (db, _) =>
    {
        db.Add(NewOrder(numbers));
        await db.SaveChangesAsync();
    });

    /// <summary>A save that has written its events but isn't committed yet.</summary>
    protected async Task<OpenSave> OpenSaveAsync(params int[] numbers)
    {
        var scope = _f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        var transaction = await db.Database.BeginTransactionAsync();
        db.Add(NewOrder(numbers));
        await db.SaveChangesAsync();
        return new OpenSave(scope, db, transaction);
    }

    protected sealed record OpenSave(AsyncServiceScope Scope, SalesDbContext Db, IDbContextTransaction Transaction)
        : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await Transaction.DisposeAsync();
            await Scope.DisposeAsync();
        }
    }

    protected async Task<int[]> HandledAsync() =>
        (int[])(await _f.ExecuteAsync("select coalesce(array_agg(n order by id), '{}') from public.handled"))!;

    protected async Task AssertHandledAsync(params int[] expected) => Assert.Equal(expected, await HandledAsync());

    protected async Task<long> BookmarkAsync(string reader = Reader) =>
        (long)(await _f.ExecuteAsync($"select position from sales.event_status() where reader = '{reader}'"))!;

    /// <summary>Makes sure that the next event can be read at once, for tests that ask the database for it themselves.</summary>
    protected static Task LookAsync(Copy copy, int version = 1) => InSalesAsync(copy, async db =>
    {
        await db.AdvanceEventStoreAsync();
        StoredEvent? stored;
        do
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            stored = await db.NextEventAsync(Reader, version);
            await transaction.CommitAsync();
        } while (stored is { Position: 0 });

        return stored;
    });

    /// <summary>How many records are set aside for the reader, and how many of those are stopped.</summary>
    protected async Task<(long SetAside, long Stopped)> SetAsideAsync(string reader = Reader)
    {
        await using var scope = _f.Services.CreateAsyncScope();
        var status = (await scope.ServiceProvider.GetRequiredService<SalesDbContext>().GetEventReaderStatusAsync())
            .Single(s => s.Reader == reader);
        return (status.SetAside, status.Stopped);
    }

    /// <summary>
    ///     Reads until that many events are handled. It can take several tries: any open transaction on the server, also
    ///     one of a test that runs at the same time, holds up a reader that waits at a gap.
    /// </summary>
    protected async Task ReadUntilAsync(Copy copy, int count)
    {
        var time = Stopwatch.StartNew();
        while ((await HandledAsync()).Length < count)
        {
            Assert.True(time.Elapsed < TimeSpan.FromSeconds(60),
                $"Only {string.Join(", ", await HandledAsync())} were handled.");
            if (!await copy.NextAsync()) await Task.Delay(20);
        }
    }

    protected static async Task ReadsNothingAsync(Copy copy)
    {
        for (var i = 0; i < 5; i++) Assert.False(await copy.NextAsync());
    }

    protected static async Task<T> InSalesAsync<T>(Copy copy, Func<SalesDbContext, Task<T>> work)
    {
        await using var scope = copy.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<SalesDbContext>());
    }

    protected async Task<int[]> HandledByAsync(string reader) => (int[])(await _f.ExecuteAsync(
        $"select coalesce(array_agg(n order by id), '{{}}') from public.handled where reader = '{reader}'"))!;

    protected static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var time = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(time.Elapsed < TimeSpan.FromSeconds(120), "It took too long.");
            await Task.Delay(50);
        }
    }
}

public sealed class EventReaderTests : EventReaderTestBase
{
    // ---- Order and gaps

    [Fact]
    public async Task When_the_save_with_the_lower_number_commits_last_both_arrive_in_order()
    {
        var copy = await StartAsync();
        await using (var first = await OpenSaveAsync(1))
        {
            await SaveAsync(2);
            await ReadsNothingAsync(copy);
            await first.Transaction.CommitAsync();
        }

        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(1, 2);
    }

    [Fact]
    public async Task The_number_of_a_rolled_back_save_is_passed()
    {
        var copy = await StartAsync();
        await using (var first = await OpenSaveAsync(1))
        {
            await SaveAsync(2);
            await ReadsNothingAsync(copy);
            await first.Transaction.RollbackAsync();
        }

        await ReadUntilAsync(copy, 1);
        await AssertHandledAsync(2);
        Assert.Equal(1L, await _f.ExecuteAsync("select count(*) from sales.event_skip where after_position = 0"));
    }

    /// <summary>
    ///     event_advance must read the last number before it takes its transaction number. The other way round, a save
    ///     that starts between the two looks like one that has ended, and its events are lost.
    /// </summary>
    [Fact]
    public async Task A_save_that_starts_while_the_mark_is_moved_is_waited_for()
    {
        var copy = await StartAsync();
        await using (var lost = await OpenSaveAsync(1)) await lost.Transaction.RollbackAsync();

        // Pause the function right after it takes its transaction number.
        const string takesNumber = "this_xid := pg_current_xact_id();";
        var source = (string)(await _f.ExecuteAsync(
            "select pg_get_functiondef('sales.event_advance()'::regprocedure)"))!;
        Assert.Contains(takesNumber, source);
        await _f.ExecuteAsync(source.Replace(takesNumber, $"{takesNumber} perform pg_sleep(1);"), _f.Owner);
        var advance = InSalesAsync(copy, db => db.AdvanceEventStoreAsync());
        while (0L.Equals(await _f.ExecuteAsync("""
                   select count(*) from pg_stat_activity
                   where datname = current_database() and wait_event = 'PgSleep'
                   """)))
            await Task.Delay(10);

        await using (var open = await OpenSaveAsync(2))
        {
            await advance;
            await _f.ExecuteAsync(source, _f.Owner);
            await SaveAsync(3);
            await ReadsNothingAsync(copy);
            await open.Transaction.CommitAsync();
        }

        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(2, 3);
    }

    [Fact]
    public async Task A_save_in_a_rolled_back_savepoint_is_passed_when_its_transaction_ends()
    {
        var copy = await StartAsync();
        await using (var scope = _f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await transaction.CreateSavepointAsync("one");
            db.Add(NewOrder(1));
            await db.SaveChangesAsync();
            await transaction.RollbackToSavepointAsync("one");
            db.ChangeTracker.Clear();
            await transaction.CreateSavepointAsync("two");
            db.Add(NewOrder(2));
            await db.SaveChangesAsync();
            await transaction.ReleaseSavepointAsync("two");

            await SaveAsync(3);
            await ReadsNothingAsync(copy);
            await transaction.CommitAsync();
        }

        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(2, 3);
    }

    [PreparedTransactionsTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_prepared_transaction_is_waited_for(bool commit)
    {
        var copy = await StartAsync();
        var name = $"test_{Guid.NewGuid():N}";
        await using (var first = await OpenSaveAsync(1))
        {
            await using var command = first.Db.Database.GetDbConnection().CreateCommand();
            command.CommandText = $"prepare transaction '{name}'";
            await command.ExecuteNonQueryAsync();
        }

        try
        {
            await SaveAsync(2);
            await ReadsNothingAsync(copy);
        }
        finally
        {
            await _f.ExecuteAsync($"{(commit ? "commit" : "rollback")} prepared '{name}'");
        }

        int[] expected = commit ? [1, 2] : [2];
        await ReadUntilAsync(copy, expected.Length);
        await AssertHandledAsync(expected);
    }

    [Fact]
    public async Task An_unrelated_open_transaction_only_holds_up_a_reader_that_is_at_a_gap()
    {
        var copy = await StartAsync();
        await using var connection = new NpgsqlConnection(_f.Owner);
        await connection.OpenAsync();
        await using (var unrelated = await connection.BeginTransactionAsync())
        {
            await using (var command = new NpgsqlCommand("create table public.unrelated (id int)", connection))
                await command.ExecuteNonQueryAsync();

            await SaveAsync(1);
            await SaveAsync(2);
            Assert.True(await copy.NextAsync());
            Assert.True(await copy.NextAsync());

            await using (var lost = await OpenSaveAsync(3)) await lost.Transaction.RollbackAsync();
            await SaveAsync(4);
            await ReadsNothingAsync(copy);
            await unrelated.RollbackAsync();
        }

        await ReadUntilAsync(copy, 3);
        await AssertHandledAsync(1, 2, 4);
    }

    [Fact]
    public async Task Events_of_other_types_are_passed_and_not_looked_at_again()
    {
        var copy = await StartAsync(configure: s =>
            s.AddEventReader<SalesDbContext>("noted", EventReaderStart.Beginning, r => r.Handle<NotedHandler>()));
        await SaveAsync(1, 2, 3);
        Assert.False(await copy.NextAsync("noted"));
        Assert.Equal(3, await BookmarkAsync("noted"));

        await _f.InScopeAsync(async (db, _) =>
        {
            var order = NewOrder(4);
            order.RaiseEvent(new OrderNoted(5));
            db.Add(order);
            await db.SaveChangesAsync();
        });
        Assert.True(await copy.NextAsync("noted"));
        await AssertHandledAsync(5);
        Assert.Equal(0, await BookmarkAsync());
    }

    // ---- Several copies

    [Fact]
    public async Task Three_copies_handle_each_event_once_and_in_order()
    {
        Copy[] copies = [await StartAsync(), await StartAsync(), await StartAsync()];
        const int writers = 6, saves = 15;
        var kept = 0;
        var writing = Task.WhenAll(Enumerable.Range(0, writers).Select(async w =>
        {
            for (var i = 0; i < saves; i++)
            {
                await using var save = await OpenSaveAsync(w * 1000 + i);
                await Task.Delay(Random.Shared.Next(5));
                if (i % 4 == 3) continue; // Rolled back.
                await save.Transaction.CommitAsync();
                Interlocked.Increment(ref kept);
            }
        }));
        var handledBy = new int[copies.Length];
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var reading = copies.Select((copy, c) => Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
                if (await copy.NextAsync()) handledBy[c]++;
                else if (writing.IsCompleted && handledBy.Sum() >= Volatile.Read(ref kept)) return;
                else await Task.Delay(2);
        })).ToArray();

        await writing;
        await Task.WhenAll(reading);
        Assert.Equal((await _f.StoredAsync()).Select(e => e.N), await HandledAsync());
        Assert.Equal(kept, handledBy.Sum());
        Assert.All(handledBy, n => Assert.True(n > 0));
    }

    [Fact]
    public async Task The_work_of_a_killed_copy_is_undone_and_another_copy_does_it()
    {
        var (killed, other) = (await StartAsync(), await StartAsync());
        var (busy, release) = (new TaskCompletionSource<int>(), new TaskCompletionSource());
        killed.Hooks.OnEvent = async (db, _) =>
        {
            busy.SetResult((await db.Database.SqlQuery<int>($"select pg_backend_pid() as \"Value\"").ToListAsync())[0]);
            await release.Task;
        };
        await SaveAsync(1);
        await SaveAsync(2);

        var work = killed.NextAsync();
        var pid = await busy.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(await other.NextAsync());
        await _f.ExecuteAsync($"select pg_terminate_backend({pid}, 5000)");

        await ReadUntilAsync(other, 2);
        // The copy that lost its transaction must not record a failure: the event is handled.
        release.SetResult();
        Assert.True(await work);
        Assert.Equal((0, 0), await SetAsideAsync());
        await AssertHandledAsync(1, 2);
        Assert.Equal(2, await BookmarkAsync());
    }

    [Fact]
    public async Task When_a_copy_freezes_another_takes_over_after_the_idle_limit()
    {
        var frozen = await StartAsync(connection: $"{_f.App};Options=-c idle_in_transaction_session_timeout=1500",
            configure: s => s.ConfigureEventReaders<SalesDbContext>(o =>
                o.HandlerTimeout = TimeSpan.FromMilliseconds(1000)));
        var other = await StartAsync();
        var (busy, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        frozen.Hooks.OnEvent = async (_, _) =>
        {
            busy.SetResult();
            await release.Task;
        };
        await SaveAsync(1);

        var work = frozen.NextAsync();
        await busy.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.False(await other.NextAsync());
        await ReadUntilAsync(other, 1);

        // The copy that lost its transaction must not record a failure: the event is handled.
        release.SetResult();
        Assert.True(await work);
        Assert.Equal((0, 0), await SetAsideAsync());
        await AssertHandledAsync(1);
    }

    // ---- Errors

    [Fact]
    public async Task Row_level_security_that_would_hide_events_is_an_error_and_nothing_is_skipped()
    {
        var copy = await StartAsync();
        await SaveAsync(1);
        await SaveAsync(2);
        Assert.True(await copy.NextAsync());

        // FORCE, because the functions run as the owner of the tables. No policy: every row is hidden.
        await _f.ExecuteAsync(
            "alter table sales.event_store enable row level security, force row level security", _f.Owner);
        var next = await Assert.ThrowsAsync<PostgresException>(() => copy.NextAsync());
        Assert.Contains("Row-level security would hide events from reader", next.MessageText);
        var advance = await Assert.ThrowsAsync<PostgresException>(() =>
            InSalesAsync(copy, db => db.AdvanceEventStoreAsync()));
        Assert.Contains("Row-level security would hide events from event_advance", advance.MessageText);
        var status = await Assert.ThrowsAsync<PostgresException>(() =>
            InSalesAsync(copy, db => db.GetEventReaderStatusAsync()));
        Assert.Contains("Row-level security would hide events from event_status", status.MessageText);
        await Assert.ThrowsAsync<PostgresException>(() =>
            InSalesAsync(copy, db => db.GetEventReaderKeyStatusAsync(Reader)));

        await _f.ExecuteAsync("alter table sales.event_store no force row level security", _f.Owner);
        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(1, 2);
    }

    [Fact]
    public async Task An_unknown_reader_is_an_error()
    {
        var copy = await StartAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => copy.NextAsync("other"));

        await _f.ExecuteAsync("delete from sales.event_reader");
        var e = await Assert.ThrowsAsync<PostgresException>(() => copy.NextAsync());
        Assert.Contains("is not registered", e.MessageText);
    }

    [Fact]
    public async Task A_reader_of_an_undeclared_event_stops_the_start()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => _f.StartCopyAsync(s =>
        {
            s.AddSingleton<Hooks>();
            // The returns store only declares OrderChanged.
            s.AddEventReader<ReturnsDbContext>("r", EventReaderStart.Beginning, r => r.Handle<NotedHandler>());
        }));
        Assert.Contains("isn't declared", e.Message);
    }

    [Fact]
    public void Mistakes_in_the_registration_are_errors()
    {
        var services = new ServiceCollection();
        services.AddEventReader<SalesDbContext>("a", EventReaderStart.Now, r => r.Handle<SalesHandler>());
        services.AddEventReader<ReturnsDbContext>("a", EventReaderStart.Now, r => r.Handle<ReturnsHandler>());
        Assert.Throws<InvalidOperationException>(() =>
            services.AddEventReader<SalesDbContext>("a", EventReaderStart.Now, r => r.Handle<SalesHandler>()));
        Assert.Throws<InvalidOperationException>(() =>
            services.AddEventReader<SalesDbContext>("b", EventReaderStart.Now, _ => { }));
        Assert.Throws<InvalidOperationException>(() =>
            services.AddEventReader<SalesDbContext>("b", EventReaderStart.Now, r => r.Handle<Hooks>()));

        using var provider = services.BuildServiceProvider();
        Assert.Contains("no event store", Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<EventReaderProcessor<SalesDbContext>>()).Message);
    }

    // ---- Where a new reader starts

    [Fact]
    public async Task A_new_reader_from_the_beginning_gets_the_whole_log()
    {
        await SaveAsync(1, 2, 3);
        var copy = await StartAsync();
        await ReadUntilAsync(copy, 3);
        await AssertHandledAsync(1, 2, 3);
    }

    [Fact]
    public async Task A_new_reader_from_now_skips_what_was_saved_but_not_a_save_that_is_still_open()
    {
        await SaveAsync(1, 2, 3);
        Copy copy;
        await using (var open = await OpenSaveAsync(4))
        {
            await SaveAsync(5);
            copy = await StartAsync(EventReaderStart.Now);
            Assert.Equal(3, await BookmarkAsync());
            await open.Transaction.CommitAsync();
        }

        await SaveAsync(6);
        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(4, 6);

        // A restart doesn't move the bookmark.
        await SaveAsync(7);
        copy = await StartAsync(EventReaderStart.Now);
        await ReadUntilAsync(copy, 3);
        await AssertHandledAsync(4, 6, 7);
    }

    [Fact]
    public async Task A_new_reader_from_now_does_not_get_old_events_even_if_an_old_gap_can_not_be_passed_yet()
    {
        await using (var lost = await OpenSaveAsync(0)) await lost.Transaction.RollbackAsync();
        await SaveAsync(Enumerable.Range(1, 2500).ToArray());
        Copy copy;
        // An open transaction could still fill the gap, as far as Postgres can tell.
        await using (await OpenSaveAsync(0))
        {
            copy = await StartAsync(EventReaderStart.Now);
            await SaveAsync(2501);
        }

        await ReadUntilAsync(copy, 1);
        await AssertHandledAsync(2501);
        Assert.False(await copy.NextAsync());
    }

    [Fact]
    public async Task A_gap_noted_on_another_server_does_not_stop_the_readers()
    {
        var copy = await StartAsync();
        await using (var lost = await OpenSaveAsync(1)) await lost.Transaction.RollbackAsync();
        await SaveAsync(2);
        // What a restored backup looks like: a transaction number this server hasn't reached.
        await _f.ExecuteAsync("""
            update sales.event_high_water set gap_last = 2, gap_since = now(),
                gap_xid = (pg_current_xact_id()::text::bigint + 1000000)::text::xid8
            """);
        await ReadUntilAsync(copy, 1);
        await AssertHandledAsync(2);
    }

    [Fact]
    public async Task A_handler_that_also_gets_the_event_through_the_outbox_stops_the_start()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(configure: s =>
        {
            s.AddTentaclesOutbox(typeof(OrderChanged).Assembly);
            s.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(_f.App).UseTentacles(sp).UseEventStore(sp));
            s.AddEventHandlerWithoutInbox<SalesHandler>();
        }));
        Assert.Contains("twice", e.Message);
    }

    // ---- The parts of the cycle

    [Fact]
    public async Task A_step_runs_before_the_handler_and_its_context_are_created_and_in_the_same_transaction()
    {
        var copy = await StartAsync(configure: s =>
        {
            s.AddDbContext<SalesDbContext>((sp, o) =>
            {
                sp.GetRequiredService<Hooks>().Trace
                    .Enqueue($"context for {sp.GetRequiredService<CurrentCustomer>().Name ?? "nobody"}");
                o.UseNpgsql(_f.App).UseEventStore(sp);
            });
            s.AddScoped<CurrentCustomer>();
            s.AddEventReaderStep<SalesDbContext, CustomerStep>();
        });
        await SaveAsync(1);
        await LookAsync(copy);
        string? setting = null;
        copy.Hooks.OnEvent = async (db, _) => setting = (await db.Database
            .SqlQuery<string>($"select current_setting('app.customer') as \"Value\"").ToListAsync())[0];
        copy.Hooks.Trace.Clear();

        Assert.True(await copy.NextAsync());
        var id = (await _f.StoredAsync())[0].RecordId;
        Assert.Equal(["context for nobody", $"step {Reader} 1", $"context for {id}", "handler"],
            copy.Hooks.Trace.Take(4)); // Afterwards it may look for new events.
        Assert.Equal("from-step", setting);
    }

    [Fact]
    public async Task Event_advance_refuses_a_transaction_that_has_written()
    {
        await using var save = await OpenSaveAsync(1);
        var e = await Assert.ThrowsAsync<PostgresException>(() => save.Db.AdvanceEventStoreAsync());
        Assert.Contains("has not written anything", e.MessageText);
    }

    [Fact]
    public async Task The_bookmark_only_moves_when_the_event_is_done()
    {
        var copy = await StartAsync();
        await SaveAsync(1);
        await SaveAsync(2);
        await LookAsync(copy);
        for (var i = 0; i < 2; i++)
            await InSalesAsync(copy, async db =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var stored = await db.NextEventAsync(Reader, 1);
                Assert.Equal((0, 1), (stored!.FromPosition, stored.Position));
                await transaction.CommitAsync();
                return 0;
            });
        Assert.Equal(0, await BookmarkAsync());

        await InSalesAsync(copy, async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var stored = (await db.NextEventAsync(Reader, 1))!;
            await db.EventDoneAsync(Reader, 1, stored);
            Assert.Equal(2, (await db.NextEventAsync(Reader, 1))!.Position);
            // The bookmark isn't where this event was read.
            var e = await Assert.ThrowsAsync<PostgresException>(() => db.EventDoneAsync(Reader, 1, stored));
            Assert.Equal(PostgresErrorCodes.SerializationFailure, e.SqlState);
            return 0;
        });
        await InSalesAsync(copy, async db =>
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.NextEventAsync(Reader, 1));
            return 0;
        });
    }

    [Fact]
    public async Task While_an_event_is_handled_only_its_key_and_the_version_are_locked()
    {
        var copy = await StartAsync();
        await SaveAsync(1);
        await LookAsync(copy);
        await InSalesAsync(copy, async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.NotNull(await db.NextEventAsync(Reader, 1));
            // A row lock shows up as RowShareLock on its table and the index it was found by.
            Assert.Equal([
                    "advisory ShareLock", "event_reader_key RowShareLock", "event_reader_key_due RowShareLock",
                    "event_reader_key_pkey RowShareLock"
                ],
                (await LocksAsync(db)).Order(StringComparer.Ordinal));
            return 0;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_check_takes_no_lock_and_writes_nothing(bool atGap)
    {
        var copy = await StartAsync();
        await SaveAsync(1);
        await ReadUntilAsync(copy, 1);
        await using var open = atGap ? await OpenSaveAsync(2) : null;
        if (atGap) await SaveAsync(3);
        await ReadsNothingAsync(copy);

        await InSalesAsync(copy, async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            Assert.Equal(1, await db.AdvanceEventStoreAsync());
            Assert.Null(await db.NextEventAsync(Reader, 1));
            Assert.Empty(await LocksAsync(db));
            Assert.True((await db.Database
                .SqlQuery<bool>($"select pg_current_xact_id_if_assigned() is null as \"Value\"").ToListAsync())[0]);
            return 0;
        });
    }

    /// <summary>What this connection has locked, without the locks that every SELECT takes.</summary>
    private static Task<List<string>> LocksAsync(DbContext db) => db.Database.SqlQuery<string>(
        $"""
         select coalesce(relation::regclass::text, locktype) || ' ' || mode as "Value" from pg_locks
         where pid = pg_backend_pid() and mode <> 'AccessShareLock' and locktype not in ('virtualxid', 'transactionid')
         order by 1
         """).Select(l => l.Replace("sales.", "")).ToListAsync();

    // ---- Through EF Core

    [Theory]
    [InlineData("pool")]
    [InlineData("pool with a data source")]
    [InlineData("retries")]
    public async Task Readers_work_with_the_ways_to_register_a_context(string way)
    {
        await using var source = NpgsqlDataSource.Create(_f.App);
        var copy = await StartAsync(configure: s =>
        {
            if (way == "pool")
                s.AddDbContextPool<SalesDbContext>((sp, o) => o.UseNpgsql(_f.App).UseEventStore(sp), 2);
            else if (way == "retries")
                s.AddDbContext<SalesDbContext>((sp, o) =>
                    o.UseNpgsql(_f.App, n => n.EnableRetryOnFailure()).UseEventStore(sp));
            else
                s.AddDbContextPool<SalesDbContext>((sp, o) => o.UseNpgsql(source).UseEventStore(sp), 2);
        });
        for (var n = 1; n <= 5; n++) await SaveAsync(n);
        await ReadUntilAsync(copy, 5);
        await AssertHandledAsync(1, 2, 3, 4, 5);
        // Every context in the pool can still be used.
        for (var i = 0; i < 4; i++) await InSalesAsync(copy, db => db.Set<Order>().CountAsync());
    }

    [Fact]
    public async Task A_pooled_context_keeps_its_enum_mapping_and_gets_its_connection_back_after_an_error()
    {
        await _f.ExecuteAsync("create type public.mood as enum ('happy', 'sad')");
        var copy = await StartAsync(configure: s =>
        {
            s.AddDbContextPool<SalesDbContext>((sp, o) =>
                o.UseNpgsql(_f.App, n => n.MapEnum<Mood>("mood", "public")).UseEventStore(sp), 1);
            s.AddEventReaderStep<SalesDbContext, KillsConnectionOnce>();
        });
        await SaveAsync(1);
        Assert.True(await copy.NextAsync());
        Assert.Empty(await HandledAsync());
        await UseAllAsync();
        await ReadUntilAsync(copy, 1);
        await UseAllAsync();
        await AssertHandledAsync(1);

        // More at once than the pool holds, so the pooled one is among them. Each must have a connection of its own.
        Task UseAllAsync() => Task.WhenAll(Enumerable.Range(0, 3).Select(_ => InSalesAsync(copy, async db =>
        {
            var mood = Mood.Sad;
            Assert.Equal(["sad"], await db.Database
                .SqlQuery<string>($"select {mood}::text as \"Value\" from pg_sleep(0.1)").ToListAsync());
            return 0;
        })));
    }

    [Fact]
    public async Task Readers_work_with_a_naming_convention()
    {
        var copy = await StartAsync();
        await SaveAsync(1);
        await LookAsync(copy);

        await using var renamed = new RenamingDbContext(
            new DbContextOptionsBuilder<RenamingDbContext>().UseNpgsql(_f.App).Options);
        await using var transaction = await renamed.Database.BeginTransactionAsync();
        var stored = (await renamed.NextEventAsync(Reader, 1))!;
        await renamed.EventDoneAsync(Reader, 1, stored);
        Assert.Equal((1, "order", 1), (stored.Position, stored.RecordType, stored.OrderNumber));
    }

    [Fact]
    public async Task Running_in_a_host_the_whole_cycle_works_and_errors_are_retried()
    {
        var failures = 2;
        var builder = Host.CreateApplicationBuilder();
        var hooks = new Hooks
        {
            OnEvent = (_, n) => n == 2 && Interlocked.Decrement(ref failures) >= 0
                ? throw new InvalidOperationException("Broken")
                : Task.CompletedTask
        };
        builder.Services.AddSingleton(hooks);
        builder.Services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(_f.App).UseEventStore(sp));
        builder.Services.AddDbContext<ReturnsDbContext>((sp, o) => o.UseNpgsql(_f.App).UseEventStore(sp));
        builder.Services.AddEventStore<SalesDbContext>(e => e.Add<OrderChanged>());
        builder.Services.AddEventStore<ReturnsDbContext>(e => e.Add<OrderChanged>(), "returns");
        builder.Services.AddEventReader<SalesDbContext>(Reader, EventReaderStart.Beginning,
            r => r.Handle<SalesHandler>().Handle<AddOrderHandler>());
        builder.Services.AddEventReader<ReturnsDbContext>(Reader, EventReaderStart.Beginning,
            r => r.Handle<ReturnsHandler>());
        builder.Services.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.PollInterval = TimeSpan.FromMilliseconds(20);
            o.RetryDelays = [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)];
        });
        builder.Services.ConfigureEventReaders<ReturnsDbContext>(o => o.PollInterval = TimeSpan.FromMilliseconds(20));
        using var host = builder.Build();
        await host.StartAsync();

        await SaveAsync(1);
        await SaveAsync(2);
        await SaveAsync(3);
        await WaitForAsync(3);
        // The second record was set aside twice, and the third didn't wait for it.
        Assert.Equal([1, 2, 3], (await HandledAsync()).Order());
        Assert.True(failures < 0);
        Assert.Equal("n=1,n=2,n=3", await _f.ExecuteAsync(
            "select string_agg(\"Note\", ',' order by \"Note\") from sales.orders where \"Note\" is not null"));

        // The other application's store, in a schema whose name needs quoting.
        await using (var scope = _f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReturnsDbContext>();
            db.Add(NewOrder(10));
            await db.SaveChangesAsync();
        }

        await WaitForAsync(4);
        Assert.Equal(10, (await HandledAsync())[^1]);
        await host.StopAsync();
    }

    private async Task WaitForAsync(int count)
    {
        var time = Stopwatch.StartNew();
        while ((await HandledAsync()).Length < count)
        {
            Assert.True(time.Elapsed < TimeSpan.FromSeconds(60), "The events were not handled.");
            await Task.Delay(20);
        }
    }
}
