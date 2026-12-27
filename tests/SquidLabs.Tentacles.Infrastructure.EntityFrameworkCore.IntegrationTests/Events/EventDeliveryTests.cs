using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.Events;

public sealed class EventDeliveryTests : IAsyncLifetime
{
    private EventsFixture _f = null!;

    public async Task InitializeAsync() => _f = await EventsFixture.CreateAsync();

    public async Task DisposeAsync() => await _f.DisposeAsync();

    [Fact]
    public async Task A_domain_event_becomes_an_integration_event_that_another_module_copies()
    {
        var id = await _f.CreateMaterialAsync(10m);
        await _f.ChangePriceAsync(id, 12.5m);

        await _f.DrainAsync();

        var copy = await _f.CostingPriceAsync(id);
        Assert.Equal(12.5m, copy!.Price);
        var outbox = await _f.OutboxAsync();
        Assert.Equal(["catalog.material-price-changed.v1"],
            outbox.Where(m => m.AggregateType is null).Select(m => m.Type));
        Assert.All(outbox, m => Assert.NotNull(m.ProcessedAt));
        Assert.All(outbox, m => Assert.Null(m.LockedBy));
        Assert.Equal(1, _f.Probe.Calls<PublishMaterialPrice>());
        Assert.Equal(1, _f.Probe.Calls<CopyMaterialPrice>());
        Assert.Equal(1, _f.Probe.Calls<NotifyBuyers>());
    }

    [Fact]
    public async Task A_published_event_is_only_sent_if_the_unit_of_work_commits()
    {
        await using (var scope = _f.Services.CreateAsyncScope())
        {
            scope.ServiceProvider.GetRequiredKeyedService<IEventPublisher>("catalog")
                .Publish(new MaterialPriceChangedV1(Guid.NewGuid(), 1m));
            // No SaveChanges: the command failed or was abandoned.
        }

        await _f.DrainAsync();

        Assert.Empty(await _f.OutboxAsync());
        Assert.Equal(0, _f.Probe.Calls<CopyMaterialPrice>());
    }

    [Fact]
    public async Task A_redelivered_event_is_skipped_by_handlers_with_an_inbox()
    {
        var id = await _f.CreateMaterialAsync(10m);
        await _f.ChangePriceAsync(id, 11m);
        await _f.DrainAsync();

        // Simulate a crash after the handlers committed but before the messages were marked processed.
        await _f.ExecuteAsync("UPDATE catalog.outbox_event SET processed_at = NULL");
        await _f.DrainAsync();

        Assert.Equal(1, _f.Probe.Calls<PublishMaterialPrice>());
        Assert.Equal(1, _f.Probe.Calls<CopyMaterialPrice>());
        Assert.Equal(1, (await _f.CostingPriceAsync(id))!.Updates);
        // Only the first delivery published the integration event.
        Assert.Single(await _f.OutboxAsync(), m => m.AggregateType is null);
        // Without an inbox the handler ran again: delivery is at least once.
        Assert.Equal(2, _f.Probe.Calls<NotifyBuyers>());
    }

    [Fact]
    public async Task A_failing_handler_is_retried_later_without_rerunning_the_handlers_that_succeeded()
    {
        var id = await _f.CreateMaterialAsync(10m);
        await _f.ChangePriceAsync(id, 13m);
        _f.Probe.FailWith[typeof(NotifyBuyers)] = new InvalidOperationException("mail server down");

        await _f.DrainAsync();

        var integration = (await _f.OutboxAsync()).Single(m => m.AggregateType is null);
        Assert.Null(integration.ProcessedAt);
        Assert.Equal(1, integration.Attempts);
        Assert.Contains("mail server down", integration.LastError);
        Assert.Equal(_f.Time.GetUtcNow() + TimeSpan.FromSeconds(2), integration.NextAttemptAt);
        Assert.Equal(13m, (await _f.CostingPriceAsync(id))!.Price);

        // Not due yet.
        await _f.DrainAsync();
        Assert.Equal(1, _f.Probe.Calls<NotifyBuyers>());

        _f.Probe.FailWith.Clear();
        _f.Time.Advance(TimeSpan.FromSeconds(3));
        await _f.DrainAsync();

        integration = (await _f.OutboxAsync()).Single(m => m.AggregateType is null);
        Assert.NotNull(integration.ProcessedAt);
        Assert.Null(integration.LastError);
        Assert.Equal(2, _f.Probe.Calls<NotifyBuyers>());
        Assert.Equal(1, _f.Probe.Calls<CopyMaterialPrice>());
        Assert.Equal(1, (await _f.CostingPriceAsync(id))!.Updates);
    }

    [Fact]
    public async Task A_message_that_keeps_failing_is_marked_failed_and_left_alone()
    {
        await using var f = await EventsFixture.CreateAsync(o => o.MaxAttempts = 2);
        var id = await f.CreateMaterialAsync(10m);
        await f.ChangePriceAsync(id, 14m);
        f.Probe.FailWith[typeof(CopyMaterialPrice)] = new InvalidOperationException("bad data");

        await f.DrainAsync();
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.DrainAsync();
        f.Time.Advance(TimeSpan.FromMinutes(1));
        await f.DrainAsync();

        var integration = (await f.OutboxAsync()).Single(m => m.AggregateType is null);
        Assert.Equal(2, integration.Attempts);
        Assert.NotNull(integration.FailedAt);
        Assert.Null(integration.NextAttemptAt);
        Assert.Equal(2, f.Probe.Calls<CopyMaterialPrice>());
        // NotifyBuyers worked both times but has no inbox, so each retry ran it again.
        Assert.Equal(2, f.Probe.Calls<NotifyBuyers>());
        Assert.Null(await f.CostingPriceAsync(id));
    }

    [Fact]
    public async Task Two_processors_racing_on_one_outbox_deliver_each_event_once()
    {
        var ids = new List<Guid>();
        for (var i = 0; i < 20; i++) ids.Add(await _f.CreateMaterialAsync(i));
        foreach (var id in ids) await _f.ChangePriceAsync(id, 99m);

        // A second processor with its own service provider, as if in another process.
        await using var other = await OtherProcessAsync();
        for (var round = 0; round < 10; round++)
            await Task.WhenAll(_f.Processor.ProcessBatchAsync(), other.Processor.ProcessBatchAsync());

        Assert.All(await _f.OutboxAsync(), m => Assert.NotNull(m.ProcessedAt));
        var total = _f.Probe.Calls<CopyMaterialPrice>() + other.Probe.Calls<CopyMaterialPrice>();
        Assert.Equal(20, total);
        foreach (var id in ids) Assert.Equal(1, (await _f.CostingPriceAsync(id))!.Updates);
    }

    [Fact]
    public async Task Messages_claimed_by_a_crashed_processor_are_picked_up_after_the_lease()
    {
        var id = await _f.CreateMaterialAsync(10m);
        await _f.ChangePriceAsync(id, 15m);
        var now = _f.Time.GetUtcNow();
        // Another processor claimed the message and died.
        await _f.ExecuteAsync(
            $"UPDATE catalog.outbox_event SET locked_by = '{Guid.NewGuid()}', locked_until = '{now.AddMinutes(5):O}'");

        Assert.Equal(0, await _f.Processor.ProcessBatchAsync());

        _f.Time.Advance(TimeSpan.FromMinutes(6));
        await _f.DrainAsync();

        Assert.Equal(15m, (await _f.CostingPriceAsync(id))!.Price);
    }

    [Fact]
    public async Task Cleanup_removes_old_processed_messages_and_inbox_records()
    {
        var id = await _f.CreateMaterialAsync(10m);
        await _f.ChangePriceAsync(id, 16m);
        await _f.DrainAsync();

        _f.Time.Advance(TimeSpan.FromDays(8));
        await _f.Processor.CleanupAsync();
        Assert.Empty(await _f.OutboxAsync());
        Assert.Equal(2, await CountAsync("SELECT count(*) FROM catalog.inbox_event") +
                        await CountAsync("SELECT count(*) FROM costing.inbox_event"));

        _f.Time.Advance(TimeSpan.FromDays(30));
        await _f.Processor.CleanupAsync();
        Assert.Equal(0, await CountAsync("SELECT count(*) FROM catalog.inbox_event") +
                        await CountAsync("SELECT count(*) FROM costing.inbox_event"));
    }

    [Fact]
    public async Task The_background_dispatcher_delivers_right_after_a_save_without_waiting_for_the_poll()
    {
        // Real time, and a poll interval far longer than the test: only the in-process signal can wake it.
        await using var f = await EventsFixture.CreateAsync(o => o.PollInterval = TimeSpan.FromMinutes(10),
            s => s.AddSingleton(TimeProvider.System));
        var dispatcher = f.Services.GetServices<IHostedService>().OfType<OutboxDispatcher<CatalogDbContext>>().Single();
        await dispatcher.StartAsync(CancellationToken.None);
        try
        {
            var id = await f.CreateMaterialAsync(10m);
            await Task.Delay(200);
            await f.ChangePriceAsync(id, 17m);

            var delivered = await f.Probe.FirstCopy.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.NotEqual(Guid.Empty, delivered);
        }
        finally
        {
            await dispatcher.StopAsync(CancellationToken.None);
        }
    }

    private async Task<long> CountAsync(string sql)
    {
        await using var connection = new Npgsql.NpgsqlConnection(_f.Connection);
        await connection.OpenAsync();
        await using var command = new Npgsql.NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private Task<EventsFixture> OtherProcessAsync() => EventsFixture.AttachAsync(_f);
}
