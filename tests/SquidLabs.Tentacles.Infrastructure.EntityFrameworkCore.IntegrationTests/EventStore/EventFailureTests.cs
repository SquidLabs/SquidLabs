using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

/// <summary>Writes minus the number, and never fails.</summary>
public sealed class MinusHandler(SalesDbContext db) : IEventHandler<OrderChanged>
{
    public Task HandleAsync(OrderChanged e, CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlAsync($"insert into public.handled (n) values ({-e.N})", cancellationToken);
}

public sealed class EventFailureTests : EventReaderTestBase
{
    private static readonly TimeSpan Never = TimeSpan.FromHours(1);
    private static readonly string[] Types = ["sales.order-changed.v1"];

    private static void Fails(Copy copy, params int[] numbers) => copy.Hooks.OnEvent = (_, n) =>
        numbers.Contains(n) ? throw new InvalidOperationException($"{n} fails") : Task.CompletedTask;

    private static void Works(Copy copy) => copy.Hooks.OnEvent = (_, _) => Task.CompletedTask;

    private async Task<string> RecordOfAsync(int n) => (await _f.StoredAsync()).First(e => e.N == n).RecordId;

    private async Task<bool> ResendAsync(Copy copy, int n, string reader = Reader)
    {
        var record = await RecordOfAsync(n);
        return await InSalesAsync(copy, db => db.ResendEventsAsync(reader, "order", record));
    }

    /// <summary>Reads until the reader has nothing to do. For tests without gaps in the numbers.</summary>
    private static async Task ReadAllAsync(Copy copy, string reader = Reader)
    {
        while (await copy.NextAsync(reader))
        {
        }
    }

    // ---- Setting aside and resending

    [Fact]
    public async Task When_an_event_fails_its_record_waits_and_other_records_and_readers_carry_on()
    {
        var copy = await StartAsync(configure: s =>
        {
            s.ConfigureEventReaders<SalesDbContext>(o => o.RetryDelays = [Never]);
            s.AddEventReader<SalesDbContext>("minus", EventReaderStart.Beginning, r => r.Handle<MinusHandler>());
        });
        Fails(copy, 2);
        await SaveAsync(1, 2, 3);
        await SaveAsync(11, 12);

        await ReadAllAsync(copy);
        await AssertHandledAsync(1, 11, 12);
        Assert.Equal((1, 0), await SetAsideAsync());
        Assert.Contains("InvalidOperationException: 2 fails",
            (string)(await _f.ExecuteAsync("select error from sales.event_parked"))!);

        await ReadAllAsync(copy, "minus");
        await AssertHandledAsync(1, 11, 12, -1, -2, -3, -11, -12);

        Works(copy);
        Assert.False(await copy.NextAsync());
        Assert.True(await ResendAsync(copy, 1));
        await ReadAllAsync(copy);
        await AssertHandledAsync(1, 11, 12, -1, -2, -3, -11, -12, 2, 3);
        Assert.Equal((0, 0), await SetAsideAsync());
        Assert.False(await ResendAsync(copy, 1));
    }

    [Fact]
    public async Task Two_failing_records_next_to_each_other_do_not_block_the_events_after_them()
    {
        var copy = await StartAsync();
        Fails(copy, 1, 2);
        await SaveAsync(1);
        await SaveAsync(2);
        await SaveAsync(3);
        await SaveAsync(4);
        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(3, 4);
    }

    [Fact]
    public async Task A_record_is_retried_by_itself_and_continues_in_order_with_what_was_saved_meanwhile()
    {
        var copy = await StartAsync();
        var failures = 0;
        copy.Hooks.OnEvent = (_, n) => n == 2 && ++failures <= 3
            ? throw new InvalidOperationException()
            : Task.CompletedTask;
        var order = new Order(new OrderId(Guid.NewGuid()));
        for (var n = 1; n <= 3; n++) order.RaiseEvent(new OrderChanged(n));
        await _f.InScopeAsync(async (db, store) =>
        {
            db.Add(order);
            await db.SaveChangesAsync();
        });
        Assert.True(await copy.NextAsync());
        Assert.True(await copy.NextAsync());
        await _f.InScopeAsync(async (db, store) =>
        {
            store.Append<Order>(order.Id, new OrderChanged(4));
            await db.SaveChangesAsync();
        });

        await ReadUntilAsync(copy, 4);
        await AssertHandledAsync(1, 2, 3, 4);
        Assert.Equal(4, failures);
    }

    [Fact]
    public async Task After_the_last_retry_a_record_is_stopped_until_it_is_resent()
    {
        var copy = await StartAsync();
        var tries = 0;
        copy.Hooks.OnEvent = (_, _) => ++tries <= 10 ? throw new InvalidOperationException() : Task.CompletedTask;
        await SaveAsync(1, 2);
        var time = Stopwatch.StartNew();
        while (await SetAsideAsync() != (1, 1))
        {
            Assert.True(time.Elapsed < TimeSpan.FromSeconds(30));
            await copy.NextAsync();
        }

        // Nine waits, so ten tries.
        Assert.Equal(10, tries);
        await Task.Delay(100);
        await ReadsNothingAsync(copy);
        Assert.Equal(10, tries);

        Assert.True(await ResendAsync(copy, 1));
        await ReadAllAsync(copy);
        await AssertHandledAsync(1, 2);
    }

    [Fact]
    public void By_default_retries_go_on_for_about_four_hours()
    {
        var options = new EventReaderOptions();
        double[] seconds = [2, 10, 30, 120, 300, 900, 1800, 3600, 7200];
        Assert.Equal(seconds, options.RetryDelays.Select(d => d.TotalSeconds));
        Assert.Equal(4, options.InterruptedDelays.Count);
        Assert.Equal(TimeSpan.FromSeconds(30), options.HandlerTimeout);
    }

    [Fact]
    public async Task A_resent_record_with_300_events_takes_turns_with_new_events_of_other_records()
    {
        var copy = await StartAsync(configure: s =>
            s.ConfigureEventReaders<SalesDbContext>(o => o.RetryDelays = [Never]));
        Fails(copy, 1);
        await SaveAsync(Enumerable.Range(1, 300).ToArray());
        await ReadAllAsync(copy);
        Assert.Empty(await HandledAsync());

        Works(copy);
        Assert.True(await ResendAsync(copy, 1));
        for (var n = 1001; n <= 1020; n++) await SaveAsync(n);
        // One more: the first turn is the resent record's, before the reader has seen the new events.
        for (var i = 0; i < 41; i++) Assert.True(await copy.NextAsync());
        var handled = await HandledAsync();
        Assert.Equal(Enumerable.Range(1, 21), handled.Where(n => n < 1000));
        Assert.Equal(Enumerable.Range(1001, 20), handled.Where(n => n > 1000));

        await ReadAllAsync(copy);
        Assert.Equal(Enumerable.Range(1, 300), (await HandledAsync()).Where(n => n < 1000));
    }

    [Fact]
    public async Task With_too_many_records_set_aside_the_reader_pauses_until_it_is_resumed()
    {
        var copy = await StartAsync(configure: s => s.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.RetryDelays = [Never];
            o.MaxSetAside = 2;
        }));
        Fails(copy, 1, 2, 3);
        for (var n = 1; n <= 4; n++) await SaveAsync(n);
        await ReadAllAsync(copy);
        Assert.Empty(await HandledAsync());
        var status = await InSalesAsync(copy, db => db.GetEventReaderStatusAsync());
        var one = Assert.Single(status);
        Assert.Contains("Too many records are set aside", one.Paused);
        Assert.Equal((Reader, 2, 4, 2, 0), (one.Reader, one.Position, one.HighWater, one.SetAside, one.Stopped));

        Works(copy);
        Assert.False(await copy.NextAsync());
        Assert.True(await InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader)));
        Assert.False(await InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader)));
        await ReadAllAsync(copy);
        await AssertHandledAsync(3, 4);
    }

    [Fact]
    public async Task A_paused_reader_can_be_resumed_after_a_resend_even_if_the_next_new_event_still_fails()
    {
        var copy = await StartAsync(configure: s => s.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.RetryDelays = [Never];
            o.MaxSetAside = 2;
        }));
        Fails(copy, 1, 2, 3);
        for (var n = 1; n <= 4; n++) await SaveAsync(n);
        await ReadAllAsync(copy);
        // Whose turn it is depends on what the reader did last.
        await _f.ExecuteAsync("update sales.event_reader set parked_turn = false");

        Fails(copy, 3);
        Assert.True(await ResendAsync(copy, 1));
        Assert.True(await ResendAsync(copy, 2));
        Assert.True(await InSalesAsync(copy, db => db.ResumeEventReaderAsync(Reader)));
        await ReadAllAsync(copy);
        await AssertHandledAsync(1, 2, 4);
        Assert.Equal((1, 0), await SetAsideAsync());
    }

    [Fact]
    public async Task A_record_that_caught_up_and_fails_again_is_set_aside_again()
    {
        var copy = await StartAsync();
        var order = new Order(new OrderId(Guid.NewGuid()));
        order.RaiseEvent(new OrderChanged(1));
        await _f.InScopeAsync(async (db, _) =>
        {
            db.Add(order);
            await db.SaveChangesAsync();
        });
        Fails(copy, 1);
        Assert.True(await copy.NextAsync());
        Fails(copy, 3);
        await ReadUntilAsync(copy, 1);

        await SaveAsync(2);
        await _f.InScopeAsync(async (db, store) =>
        {
            store.Append<Order>(order.Id, new OrderChanged(3));
            await db.SaveChangesAsync();
        });
        await SaveAsync(4);
        // Event 3 must not block event 4.
        for (var i = 0; i < 20 && (await HandledAsync()).Length < 3; i++) await copy.NextAsync();
        await AssertHandledAsync(1, 2, 4);
        Works(copy);
        await ReadUntilAsync(copy, 4);
        await AssertHandledAsync(1, 2, 4, 3);
    }

    [Fact]
    public async Task A_late_report_of_a_failure_does_not_change_what_an_operator_did()
    {
        var options = new EventReaderOptions { RetryDelays = [TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero] };
        var copy = await StartAsync(configure: s =>
            s.ConfigureEventReaders<SalesDbContext>(o => o.RetryDelays = options.RetryDelays));
        Fails(copy, 1);
        await SaveAsync(1);
        Assert.True(await copy.NextAsync());
        var stored = await InSalesAsync(copy, async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            return (await db.NextEventAsync(Reader, Types))!;
        });
        Assert.Equal(1, stored.Attempts);
        Task<EventFailureResult> ReportAsync() =>
            InSalesAsync(copy, db => db.EventFailedAsync(Reader, stored, "late", options));

        // Another copy failed on it too.
        Assert.Equal(EventFailureResult.SetAside, await ReportAsync());
        Assert.Equal(EventFailureResult.Moved, await ReportAsync());

        Assert.NotNull(await InSalesAsync(copy, db =>
            db.StopRecordAsync(Reader, stored.RecordType, stored.RecordId, "Stopped by hand")));
        Assert.Equal(EventFailureResult.Moved, await ReportAsync());
        Assert.Equal((1, 1), await SetAsideAsync());
    }

    [Fact]
    public async Task A_failure_is_recorded_whatever_its_message_contains()
    {
        var copy = await StartAsync(configure: s =>
            s.ConfigureEventReaders<SalesDbContext>(o => o.RetryDelays = [Never]));
        // The cut goes through some of the emoji, whatever the length of the text before them.
        copy.Hooks.OnEvent = (_, n) => throw new InvalidOperationException(
            "\0\ud83d" + new string('x', n) + string.Concat(Enumerable.Repeat("\U0001F600", 1100)));
        await SaveAsync(1);
        await SaveAsync(2);
        await ReadAllAsync(copy);
        Assert.Equal((2, 0), await SetAsideAsync());
    }

    // ---- Interruptions and time limits

    [Theory]
    [InlineData("lost connection", "select pg_terminate_backend(pg_backend_pid())")]
    [InlineData("time limit", "set local statement_timeout = 20; select pg_sleep(5)")]
    [InlineData("deadlock", "do $$ begin raise exception 'stand-in for a deadlock' using errcode = '40P01'; end $$")]
    public async Task An_interrupted_event_is_tried_again_and_set_aside_the_fifth_time(string _, string sql)
    {
        int[] waits = [50, 100, 150, 200];
        var copy = await StartAsync(configure: s => s.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.InterruptedDelays = [.. waits.Select(w => TimeSpan.FromMilliseconds(w))];
            o.RetryDelays = [Never];
        }));
        var clock = Stopwatch.StartNew();
        var tries = new List<TimeSpan>();
        copy.Hooks.OnEvent = async (db, n) =>
        {
            if (n != 1) return;
            tries.Add(clock.Elapsed);
            await db.Database.ExecuteSqlRawAsync(sql);
        };
        await SaveAsync(1);
        await SaveAsync(2);

        await ReadUntilAsync(copy, 1);
        await AssertHandledAsync(2);
        Assert.Equal((1, 0), await SetAsideAsync());
        Assert.Equal(5, tries.Count);
        for (var i = 0; i < waits.Length; i++)
            Assert.True(tries[i + 1] - tries[i] >= TimeSpan.FromMilliseconds(waits[i]), $"Wait {i + 1} was too short.");
    }

    [Fact]
    public async Task An_interruption_that_passes_does_not_set_the_record_aside()
    {
        var copy = await StartAsync();
        var tries = 0;
        copy.Hooks.OnEvent = async (db, n) =>
        {
            if (n == 1 && ++tries < 5) await db.Database.ExecuteSqlRawAsync("select pg_terminate_backend(pg_backend_pid())");
        };
        await SaveAsync(1);
        await SaveAsync(2);
        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(1, 2);
        Assert.Equal(5, tries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_handler_that_takes_longer_than_its_limit_is_cancelled_and_has_failed(bool throws)
    {
        var copy = await StartAsync(configure: s => s.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.HandlerTimeout = TimeSpan.FromMilliseconds(300);
            o.RetryDelays = [Never];
        }));
        copy.Hooks.OnEvent = async (_, n) =>
        {
            if (n != 1) return;
            var waiting = Task.Delay(Timeout.Infinite, copy.Hooks.Token);
            // Also a handler that hides the cancellation has failed.
            if (throws) await waiting;
            else await waiting.ContinueWith(_ => { }, TaskScheduler.Default);
        };
        await SaveAsync(1);
        await SaveAsync(2);
        await ReadAllAsync(copy);
        await AssertHandledAsync(2);
        Assert.Equal((1, 0), await SetAsideAsync());
        Assert.Contains("longer than its limit",
            (string)(await _f.ExecuteAsync("select error from sales.event_parked"))!);
    }

    [Fact]
    public async Task The_start_fails_if_the_time_limit_is_not_shorter_than_the_idle_limit()
    {
        var connection = $"{_f.App};Options=-c idle_in_transaction_session_timeout=30000";
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(connection: connection));
        Assert.Contains("must be shorter than", e.Message);
        await StartAsync(connection: connection, configure: s =>
            s.ConfigureEventReaders<SalesDbContext>(o => o.HandlerTimeout = TimeSpan.FromSeconds(29)));

        foreach (var limit in new[] { TimeSpan.Zero, TimeSpan.MaxValue })
            await Assert.ThrowsAsync<InvalidOperationException>(() => StartAsync(configure: s =>
                s.ConfigureEventReaders<SalesDbContext>(o => o.HandlerTimeout = limit)));
    }

    // ---- Several copies

    /// <summary>
    ///     event_next passes over the events of a record that is set aside. If that record catches up before the
    ///     failure of the event after them is recorded, moving the bookmark would lose its next event.
    /// </summary>
    [Fact]
    public async Task A_record_that_catches_up_while_another_failure_is_recorded_loses_no_event()
    {
        var options = new EventReaderOptions();
        var copy = await StartAsync(configure: s =>
            s.ConfigureEventReaders<SalesDbContext>(o => o.RetryDelays = [Never]));
        Fails(copy, 1);
        var order = new Order(new OrderId(Guid.NewGuid()));
        order.RaiseEvent(new OrderChanged(1));
        await _f.InScopeAsync(async (db, _) =>
        {
            db.Add(order);
            await db.SaveChangesAsync();
        });
        await ReadAllAsync(copy);
        await _f.InScopeAsync(async (db, store) =>
        {
            store.Append<Order>(order.Id, new OrderChanged(2));
            await db.SaveChangesAsync();
        });
        await SaveAsync(3);
        await InSalesAsync(copy, db => db.AdvanceEventStoreAsync());

        // One copy gets event 3, because the record of event 2 is set aside, and fails.
        var stored = await InSalesAsync(copy, async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            return (await db.NextEventAsync(Reader, Types))!;
        });
        Assert.Equal((1, 3, false), (stored.FromPosition, stored.Position, stored.WasSetAside));

        // Before it can record that, the record is resent and another copy handles event 1: it has caught up.
        Works(copy);
        Assert.True(await ResendAsync(copy, 1));
        await InSalesAsync(copy, async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var first = (await db.NextEventAsync(Reader, Types))!;
            Assert.Equal((1, true), (first.Position, first.WasSetAside));
            await db.EventDoneAsync(Reader, first);
            await transaction.CommitAsync();
            return 0;
        });

        Assert.Equal(EventFailureResult.Moved,
            await InSalesAsync(copy, db => db.EventFailedAsync(Reader, stored, "fails", options)));
        await ReadUntilAsync(copy, 2);
        await AssertHandledAsync(2, 3);
    }

    [Fact]
    public async Task An_event_that_crashes_the_process_can_be_set_aside_from_outside()
    {
        await SaveAsync(Worker.Crash, 2);
        await SaveAsync(3);
        for (var i = 0; i < 2; i++)
        {
            using var crashed = Worker.Start(_f.App);
            await crashed.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(1, crashed.ExitCode);
        }

        Assert.Empty(await HandledByAsync("one"));
        await using var scope = _f.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
        var stuck = (await db.GetEventReaderStatusAsync()).Single(s => s.Reader == "one");
        Assert.True(stuck.Position < stuck.HighWater);

        var aside = (await db.SetAsideCurrentEventAsync("one", "It crashes the process"))!;
        Assert.Equal((1, 1), (aside.Position, aside.OrderNumber));
        using var worker = Worker.Start(_f.App);
        try
        {
            await WaitUntilAsync(async () => (await HandledByAsync("one")).Length == 1);
            Assert.Equal([3], (await HandledByAsync("one")).AsEnumerable());
            Assert.Equal((1, 1), await SetAsideAsync("one"));

            // It crashes again when it is resent, and can be set aside again.
            Assert.True(await db.ResendEventsAsync("one", aside.RecordType, aside.RecordId));
            await worker.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            aside = (await db.StopRecordAsync("one", aside.RecordType, aside.RecordId, "It still does"))!;
            Assert.Equal((1, 1), (aside.Position, aside.OrderNumber));
            Assert.Equal((1, 1), await SetAsideAsync("one"));
            Assert.Null(await db.StopRecordAsync("one", "order", "unknown", "No such record"));
            Assert.Null(await db.SetAsideCurrentEventAsync("one", "Nothing left"));
        }
        finally
        {
            if (!worker.HasExited) worker.Kill();
        }
    }

    [Fact]
    public async Task In_a_storm_of_killed_processes_and_cut_connections_nothing_is_lost_repeated_or_out_of_order()
    {
        const int records = 20;
        var saved = new List<int>[records];
        using var stop = new CancellationTokenSource();
        var connection = $"{_f.App};Application Name=storm";
        var workers = Enumerable.Range(0, 3).Select(_ => Worker.Start(connection)).ToArray();
        int killed = 0, cut = 0;
        try
        {
            var saving = Enumerable.Range(0, records).Select(r => Task.Run(async () =>
            {
                saved[r] = [];
                var id = new OrderId(Guid.NewGuid());
                while (!stop.IsCancellationRequested)
                {
                    await using var scope = _f.Services.CreateAsyncScope();
                    var db = scope.ServiceProvider.GetRequiredService<SalesDbContext>();
                    await using var transaction = await db.Database.BeginTransactionAsync();
                    var count = Random.Shared.Next(1, 4);
                    var numbers = Enumerable.Range(r * 10000 + saved[r].Count, count).ToArray();
                    foreach (var n in numbers)
                        scope.ServiceProvider.GetRequiredService<IEventStore>().Append<Order>(id, new OrderChanged(n));
                    await db.SaveChangesAsync();
                    await Task.Delay(Random.Shared.Next(50, 250));
                    // One in ten is rolled back.
                    if (Random.Shared.Next(10) == 0) continue;
                    await transaction.CommitAsync();
                    saved[r].AddRange(numbers);
                }
            })).ToArray();
            var cutting = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    await Task.Delay(50);
                    if (await _f.ExecuteAsync("""
                            select pg_terminate_backend(pid) from pg_stat_activity
                            where application_name = 'storm' and datname = current_database() and state <> 'idle'
                            order by random() limit 1
                            """) is true) cut++;
                }
            });
            var killing = Task.Run(async () =>
            {
                for (var i = 0; !stop.IsCancellationRequested; i = (i + 1) % workers.Length)
                {
                    await Task.Delay(1200);
                    workers[i].Kill();
                    await workers[i].WaitForExitAsync();
                    workers[i].Dispose();
                    workers[i] = Worker.Start(connection);
                    killed++;
                }
            });
            // On a busy computer it takes longer to do enough damage.
            await Task.Delay(TimeSpan.FromSeconds(10));
            await WaitUntilAsync(() => Task.FromResult(killed >= 6 && cut >= 20 && saved.All(s => s?.Count > 10)));
            await stop.CancelAsync();
            await Task.WhenAll([.. saving, cutting, killing]);

            var good = saved.Where(s => s.Count > 0 && !Worker.AlwaysFails(s[0])).Sum(s => s.Count);
            var all = saved.Sum(s => s.Count);
            await WaitUntilAsync(async () => (await HandledByAsync("one")).Length >= good &&
                                             (await HandledByAsync("two")).Length >= all);
            await Task.Delay(300); // Time for a repeat to show up.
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
        var two = (await HandledByAsync("two")).ToLookup(n => n / 10000);
        for (var r = 0; r < records; r++)
        {
            Assert.Equal(Worker.AlwaysFails(saved[r][0]) ? [] : saved[r], one[r]);
            Assert.Equal(saved[r], two[r]);
        }

        Assert.Equal(2, (await SetAsideAsync("one")).SetAside);
    }

    private async Task<int[]> HandledByAsync(string reader) => (int[])(await _f.ExecuteAsync(
        $"select coalesce(array_agg(n order by id), '{{}}') from public.handled where reader = '{reader}'"))!;

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var time = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(time.Elapsed < TimeSpan.FromSeconds(120), "It took too long.");
            await Task.Delay(50);
        }
    }
}
