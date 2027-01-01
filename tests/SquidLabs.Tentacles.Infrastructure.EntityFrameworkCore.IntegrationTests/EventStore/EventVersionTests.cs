using Microsoft.EntityFrameworkCore;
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

/// <summary>Version 1 of the reader handles OrderChanged. Version 2 also handles OrderNoted.</summary>
[Collection(EventStoreFixture.Storms)]
public sealed class EventVersionTests : EventReaderTestBase
{
    private Task<Copy> StartVersionAsync(int version) => StartAsync(version: version, handleNoted: version == 2);

    /// <summary>Positive numbers are changes, negative ones are notes.</summary>
    private async Task<OrderId> SaveMixedAsync(params int[] numbers)
    {
        var id = new OrderId(Guid.NewGuid());
        await AppendAsync(id, numbers);
        return id;
    }

    private Task AppendAsync(OrderId id, params int[] numbers) => _f.InScopeAsync(async (db, store) =>
    {
        foreach (var n in numbers) store.Append<Order>(id, n < 0 ? new OrderNoted(n) : new OrderChanged(n));
        await db.SaveChangesAsync();
    });

    private static Task<bool> SetVersionAsync(Copy copy, int version) => InSalesAsync(copy, async db =>
    {
        await db.SetEventReaderVersionAsync(Reader, version);
        return true;
    });

    private Task<EventReaderStatus> StatusAsync(Copy copy, string reader = Reader) =>
        InSalesAsync(copy, async db => (await db.GetEventReaderStatusAsync()).Single(s => s.Reader == reader));

    // ---- Deploys

    [Fact]
    public async Task When_a_newer_version_registers_older_copies_get_no_more_events()
    {
        var old = await StartVersionAsync(1);
        await SaveMixedAsync(1);
        await ReadUntilAsync(old, 1);

        var latest = await StartVersionAsync(2);
        await SaveMixedAsync(2, -3);
        await ReadsNothingAsync(old);
        // An older copy that starts later changes nothing.
        old = await StartVersionAsync(1);
        await ReadsNothingAsync(old);
        await ReadUntilAsync(latest, 3);
        await AssertHandledAsync(1, 2, -3);
        Assert.Equal(2, (await StatusAsync(latest)).Version);
    }

    [Fact]
    public async Task A_newer_version_that_registers_in_the_middle_of_an_event_takes_over_after_it()
    {
        var old = await StartVersionAsync(1);
        var busy = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        old.Hooks.OnEvent = async (_, _) =>
        {
            busy.TrySetResult();
            await finish.Task;
        };
        await SaveMixedAsync(1, 2);
        var handling = ReadUntilAsync(old, 1);
        await busy.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var starting = StartVersionAsync(2);
        await Task.Delay(300);
        Assert.False(starting.IsCompleted);
        finish.SetResult();
        await handling;
        var latest = await starting;

        await ReadsNothingAsync(old);
        await ReadUntilAsync(latest, 2);
        await AssertHandledAsync(1, 2);
    }

    [Fact]
    public async Task A_failure_that_an_older_copy_reports_late_changes_nothing()
    {
        var old = await StartVersionAsync(1);
        await SaveMixedAsync(1);
        // The older copy loses its connection, and with it the lock.
        StoredEvent? stored = null;
        await WaitUntilAsync(async () =>
        {
            stored = await InSalesAsync(old, async db =>
            {
                await db.AdvanceEventStoreAsync();
                await using var transaction = await db.Database.BeginTransactionAsync();
                return await db.NextEventAsync(Reader, 1);
            });
            return stored is not null;
        });
        var latest = await StartVersionAsync(2);

        var options = new EventReaderOptions();
        Assert.Equal(EventFailureResult.Moved,
            await InSalesAsync(old, db => db.EventFailedAsync(Reader, 1, stored!, "late", options)));
        Assert.Equal(EventFailureResult.Moved,
            await InSalesAsync(old, db => db.EventInterruptedAsync(Reader, 1, stored!, "late", options)));
        await Assert.ThrowsAsync<PostgresException>(() => InSalesAsync(old, async db =>
        {
            await db.EventDoneAsync(Reader, 1, stored!);
            return true;
        }));
        Assert.Equal((0, 0), await SetAsideAsync());
        await ReadUntilAsync(latest, 1);
        await AssertHandledAsync(1);
    }

    // ---- Rollbacks

    [Fact]
    public async Task After_a_rollback_only_records_with_an_event_that_the_newer_version_knows_wait()
    {
        var old = await StartVersionAsync(1);
        var latest = await StartVersionAsync(2);
        await SaveMixedAsync(1, -2);
        await ReadUntilAsync(latest, 2);

        await SetVersionAsync(old, 1);
        await ReadsNothingAsync(latest);
        var waits = await SaveMixedAsync(3, -4, 5);
        await SaveMixedAsync(6);
        await SaveMixedAsync(-7);
        await SaveMixedAsync(8);
        await AppendAsync(waits, 9);
        await ReadUntilAsync(old, 5);
        await ReadsNothingAsync(old);
        await AssertHandledAsync(1, -2, 3, 6, 8);
        var status = await StatusAsync(old);
        Assert.Equal((1, 2, 0, 0), (status.Version, status.Waiting, status.SetAside, status.Stopped));

        // A resend doesn't help: this version still can't handle it.
        Assert.True(await InSalesAsync(old, db => db.ResendEventsAsync(Reader, "order", waits.Value.ToString())));
        await ReadsNothingAsync(old);
        Assert.Equal(2, (await StatusAsync(old)).Waiting);

        // The newer version returns: a copy of it starts.
        latest = await StartVersionAsync(2);
        await ReadUntilAsync(latest, 9);
        await ReadsNothingAsync(old);
        await ReadsNothingAsync(latest); // Forgets the records that have caught up.
        var handled = await HandledAsync();
        Assert.Equal([-4, 5, 9], handled.Where(n => n is -4 or 5 or 9));
        Assert.Equal([-7, -4, 5, 9], handled[5..].Order());
        status = await StatusAsync(latest);
        Assert.Equal((2, 0, 0), (status.Version, status.Waiting, status.SetAside));
    }

    [Fact]
    public async Task After_a_rollback_events_of_every_newer_version_wait_and_not_only_of_the_newest()
    {
        var old = await StartVersionAsync(1);
        var middle = await StartVersionAsync(2);
        await StartAsync(version: 3); // It no longer handles notes.
        await SetVersionAsync(old, 1);
        await SaveMixedAsync(1, -2, 3);
        await SaveMixedAsync(4);
        await ReadUntilAsync(old, 2);
        await ReadsNothingAsync(old);
        await AssertHandledAsync(1, 4);

        await SetVersionAsync(old, 2);
        await ReadUntilAsync(middle, 4);
        await AssertHandledAsync(1, 4, -2, 3);
    }

    [Fact]
    public async Task Many_records_that_have_to_wait_do_not_slow_a_reader_down()
    {
        var old = await StartVersionAsync(1);
        await StartVersionAsync(2);
        await SetVersionAsync(old, 1);
        for (var n = 1; n <= 20; n++)
        {
            await SaveMixedAsync(-n);
            await SaveMixedAsync(n);
        }

        // Another test's open transaction can hold up the high water mark, and this isn't about that.
        await WaitUntilAsync(() => InSalesAsync(old, async db =>
        {
            await db.AdvanceEventStoreAsync();
            return (await db.GetEventReaderStatusAsync()).Single(s => s.Reader == Reader).HighWater == 40;
        }));
        // Position 0 says to ask again: the reader looked for keys, and then a record waits. "Nothing to do" would cost a
        // second each time.
        foreach (var expected in (int[])[0, 0, 1])
            Assert.Equal(expected, await InSalesAsync(old, async db =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync();
                var stored = await db.NextEventAsync(Reader, 1);
                if (expected == 0) await transaction.CommitAsync();
                return stored is null ? -1 : stored.Position == 0 ? 0 : 1;
            }));

        while (await old.NextAsync())
        {
        }

        Assert.Equal(Enumerable.Range(1, 20), await HandledAsync());
        Assert.Equal(20, (await StatusAsync(old)).Waiting);
    }

    [Fact]
    public async Task A_record_that_was_set_aside_can_wait_for_the_newer_version_too()
    {
        var old = await StartVersionAsync(1);
        await StartVersionAsync(2);
        await SetVersionAsync(old, 1);
        old.Hooks.OnEvent = (_, n) => n == 1 ? throw new InvalidOperationException("1 fails") : Task.CompletedTask;
        await SaveMixedAsync(1, -2, 3);
        await WaitUntilAsync(async () =>
        {
            await old.NextAsync();
            return await SetAsideAsync() == (1, 0);
        });
        old.Hooks.OnEvent = (_, _) => Task.CompletedTask;
        await WaitUntilAsync(async () =>
        {
            await old.NextAsync();
            return (await StatusAsync(old)).Waiting == 1;
        });
        await AssertHandledAsync(1);

        await ReadUntilAsync(await StartVersionAsync(2), 3);
        await AssertHandledAsync(1, -2, 3);
    }

    [Fact]
    public async Task A_version_that_never_registered_is_refused()
    {
        var copy = await StartVersionAsync(1);
        var error = await Assert.ThrowsAsync<PostgresException>(() => SetVersionAsync(copy, 2));
        Assert.Contains("never had version 2", error.MessageText);
        Assert.Equal(1, (await StatusAsync(copy)).Version);
    }

    // ---- Registering

    [Fact]
    public async Task The_start_fails_if_the_event_types_change_without_a_new_version()
    {
        await StartAsync();
        await StartAsync();
        var error = await Assert.ThrowsAsync<PostgresException>(() => StartAsync(handleNoted: true));
        Assert.Contains("its version is still 1", error.MessageText);
        Assert.Contains("sales.order-noted.v1", error.Hint);

        await StartAsync(version: 2, handleNoted: true);
        await Assert.ThrowsAsync<PostgresException>(() => StartAsync(version: 2));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => StartAsync(version: 0));
    }

    [Fact]
    public async Task A_new_release_that_does_not_start_changes_nothing_for_the_running_copies()
    {
        static void Other(IServiceCollection s, bool changed) => s.AddEventReader<SalesDbContext>("z-other",
            EventReaderStart.Beginning, r =>
            {
                r.Handle<SalesHandler>();
                if (changed) r.Handle<NotedHandler>();
            });
        var old = await StartAsync(configure: s => Other(s, false));
        // The first reader gets a new version, but the second changes without one.
        await Assert.ThrowsAsync<PostgresException>(() =>
            StartAsync(configure: s => Other(s, true), version: 2, handleNoted: true));

        await SaveMixedAsync(1);
        await ReadUntilAsync(old, 1);
        Assert.Equal(1, (await StatusAsync(old)).Version);
    }

    [Fact]
    public async Task Copies_with_different_new_versions_can_start_together()
    {
        for (var i = 0; i < 10; i++)
        {
            await StartVersionAsync(1);
            var together = Enumerable.Range(2, 5).Select(v => StartAsync(version: v)).ToArray();
            await Task.WhenAll(together);
            Assert.Equal(6, (await StatusAsync(await together[0])).Version);
            await _f.ExecuteAsync("delete from sales.event_reader");
        }
    }

    [Fact]
    public async Task Records_that_waited_do_not_pause_the_reader_when_the_newer_version_returns()
    {
        static void Limit(IServiceCollection s) => s.ConfigureEventReaders<SalesDbContext>(o =>
        {
            o.RetryDelays = [TimeSpan.FromHours(1)];
            o.MaxSetAside = 2;
        });
        var old = await StartVersionAsync(1);
        await StartVersionAsync(2);
        await SetVersionAsync(old, 1);
        for (var n = 1; n <= 4; n++) await SaveMixedAsync(-n);
        await SaveMixedAsync(5);
        await ReadUntilAsync(old, 1);
        Assert.Equal(4, (await StatusAsync(old)).Waiting);

        var latest = await StartAsync(configure: Limit, version: 2, handleNoted: true);
        latest.Hooks.OnEvent = (_, n) => n == 6 ? throw new InvalidOperationException("6 fails") : Task.CompletedTask;
        await _f.ExecuteAsync("update sales.event_reader_key set parked_turn = false");
        await SaveMixedAsync(6);
        await ReadUntilAsync(latest, 5);
        await WaitUntilAsync(async () =>
        {
            await latest.NextAsync();
            var status = await StatusAsync(latest);
            Assert.Null(status.Paused);
            return status is { SetAside: 1, Position: 6 };
        });
    }

    [Fact]
    public async Task Each_version_keeps_its_own_event_types()
    {
        await StartVersionAsync(1);
        await StartVersionAsync(2);
        Assert.Equal("1: sales.order-changed.v1; 2: sales.order-changed.v1,sales.order-noted.v1",
            await _f.ExecuteAsync("""
                select string_agg(version || ': ' || array_to_string(types, ','), '; ' order by version)
                from sales.event_reader_version
                """));
    }

    // ---- Which copies run

    [Fact]
    public async Task It_can_be_read_whether_a_running_copy_has_the_current_version()
    {
        var old = await StartVersionAsync(1);
        Assert.Equal((1, 0, 0), await CopiesAsync());
        await RunAsync(old, async () =>
        {
            await WaitUntilAsync(async () => await CopiesAsync() == (1, 1, 0));
            // The time is refreshed every 30 seconds, and a copy that wasn't seen for 90 is gone.
            await _f.ExecuteAsync("update sales.event_copy set seen_at = now() - interval '89 seconds'");
            Assert.Equal((1, 1, 0), await CopiesAsync());
            await _f.ExecuteAsync("update sales.event_copy set seen_at = now() - interval '91 seconds'");
            Assert.Equal((1, 0, 0), await CopiesAsync());
            await WaitUntilAsync(async () => await CopiesAsync() == (1, 1, 0));

            // The newer version starts, but its copy stops again: nobody handles this reader's events.
            await RunAsync(await StartVersionAsync(2), async () =>
            {
                await WaitUntilAsync(async () => await CopiesAsync() == (2, 1, 0));
                await SetVersionAsync(old, 1);
                Assert.Equal((1, 1, 1), await CopiesAsync());
                await SetVersionAsync(old, 2);
            });
            Assert.Equal((2, 0, 0), await CopiesAsync());
        });

        async Task<(int, long, long)> CopiesAsync()
        {
            var status = await StatusAsync(old);
            return (status.Version, status.Copies, status.NewerCopies);
        }

        static async Task RunAsync(Copy copy, Func<Task> work)
        {
            var services = copy.Services.GetServices<IHostedService>().OfType<BackgroundService>().ToArray();
            foreach (var service in services) await service.StartAsync(default);
            await work();
            foreach (var service in services) await service.StopAsync(default);
        }
    }

    // ---- Storm

    [Fact]
    public async Task In_a_storm_of_deploys_and_rollbacks_nothing_is_lost_repeated_or_out_of_order()
    {
        const int records = 12;
        var saved = new List<int>[records];
        using var stop = new CancellationTokenSource();
        var operatorCopy = await _f.StartCopyAsync();
        int[] versions = [1, 1, 2, 2];
        var workers = versions.Select(v => Worker.Start(_f.App, v)).ToArray();
        var switches = 0;
        try
        {
            await WaitUntilAsync(async () =>
                1L.Equals(await _f.ExecuteAsync("select count(*) from sales.event_reader_version where version = 2")) &&
                2L.Equals(await _f.ExecuteAsync(
                    "select count(*) from sales.event_copy where reader = 'one' and version = 1")));
            var saving = Enumerable.Range(0, records).Select(r => Task.Run(async () =>
            {
                saved[r] = [];
                var id = new OrderId(Guid.NewGuid());
                while (!stop.IsCancellationRequested)
                {
                    await _f.InScopeAsync(async (db, store) =>
                    {
                        var n = r * 10000 + saved[r].Count;
                        store.Append<Order>(id, Random.Shared.Next(4) == 0 ? new OrderNoted(n) : new OrderChanged(n));
                        await db.SaveChangesAsync();
                        saved[r].Add(n);
                    });
                    await Task.Delay(Random.Shared.Next(50, 250));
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
            await Task.Delay(TimeSpan.FromSeconds(8));
            await WaitUntilAsync(async () => switches >= 20 && saved.All(s => s?.Count > 10) &&
                2L.Equals(await _f.ExecuteAsync(
                    "select count(distinct version) from public.handled where reader = 'one'")));
            await stop.CancelAsync();
            await Task.WhenAll([.. saving, switching]);

            await using (var scope = operatorCopy.CreateAsyncScope())
                await scope.ServiceProvider.GetRequiredService<SalesDbContext>().SetEventReaderVersionAsync("one", 2);
            var good = saved.Where(s => !Worker.AlwaysFails(s[0])).Sum(s => s.Count);
            await WaitUntilAsync(async () => (await HandledByAsync("one")).Length >= good);
            // A record that has caught up is only forgotten the next time the reader looks at it.
            await WaitUntilAsync(async () => (await SetAsideAsync("one")).SetAside == 2);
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
        for (var r = 0; r < records; r++)
            Assert.Equal(Worker.AlwaysFails(saved[r][0]) ? [] : saved[r], one[r]);
        Assert.Equal(2, (await SetAsideAsync("one")).SetAside);
    }
}
