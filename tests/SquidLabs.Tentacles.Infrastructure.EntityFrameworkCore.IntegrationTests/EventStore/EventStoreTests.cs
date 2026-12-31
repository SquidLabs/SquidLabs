using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

public sealed class EventStoreTests : IAsyncLifetime
{
    private readonly OrderId _id = new(Guid.CreateVersion7());
    private EventStoreFixture _f = null!;

    public async Task InitializeAsync() => _f = await EventStoreFixture.CreateAsync();

    public async Task DisposeAsync() => await _f.DisposeAsync();

    private Task CreateOrderAsync(int events = 0) => _f.InScopeAsync(async (db, _) =>
    {
        var order = new Order(_id);
        order.Change(events);
        db.Add(order);
        await db.SaveChangesAsync();
    });

    private static async Task<PostgresException> SaveFailsAsync(DbContext db) =>
        Assert.IsType<PostgresException>(
            (await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync())).InnerException);

    [Fact]
    public async Task Three_events_from_one_save_are_numbered_in_the_order_they_were_raised()
    {
        await CreateOrderAsync(3);

        var store = await _f.StoredAsync();
        Assert.Equal([1, 2, 3], store.Select(e => e.OrderNumber));
        Assert.Equal([1, 2, 3], store.Select(e => e.N));
        Assert.All(store, e => Assert.Equal(("order", _id.Value.ToString(), "sales.order-changed.v1"),
            (e.RecordType, e.RecordId, e.Type)));
    }

    [Fact]
    public async Task Five_events_saved_at_once_keep_their_order_every_time()
    {
        for (var i = 0; i < 40; i++)
            await _f.InScopeAsync(async (db, _) =>
            {
                var order = new Order(new OrderId(Guid.NewGuid()));
                order.Change(5);
                db.Add(order);
                await db.SaveChangesAsync();
            });

        var store = await _f.StoredAsync();
        Assert.Equal(200, store.Count);
        Assert.All(store, e => Assert.Equal(e.N, e.OrderNumber));
    }

    [Fact]
    public async Task Eight_writers_on_one_record_get_both_numbers_in_the_same_order_without_gaps()
    {
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 25; i++)
                await _f.InScopeAsync(async (db, events) =>
                {
                    for (var n = 1; n <= 3; n++) events.Append<Order>(_id, new OrderChanged(n));
                    await db.SaveChangesAsync();
                });
        })));

        // In overall order, the record's own numbers must be exactly 1 to 600.
        Assert.Equal(Enumerable.Range(1, 600), (await _f.StoredAsync()).Select(e => e.OrderNumber));
    }

    [Fact]
    public async Task A_failed_save_stores_nothing_and_the_retry_reuses_its_numbers()
    {
        await CreateOrderAsync(1);

        await _f.InScopeAsync(async (db, _) =>
        {
            var order = await db.Set<Order>().SingleAsync(o => o.Id == _id);
            order.Change(2);
            order.Note = "longer than ten";
            await SaveFailsAsync(db);
            // Both events had their numbers when the order's own row failed.
            Assert.Equal(3L, await _f.ExecuteAsync("select last_value from sales.event_store_position"));
            Assert.Single(await _f.StoredAsync());

            order.Note = "short";
            await db.SaveChangesAsync();
        });

        Assert.Equal([(1, 1), (2, 1), (3, 2)], (await _f.StoredAsync()).Select(e => (e.OrderNumber, e.N)));
    }

    [Fact]
    public async Task A_rolled_back_transaction_stores_nothing_and_the_next_save_reuses_its_numbers()
    {
        await CreateOrderAsync(1);
        await _f.InScopeAsync(async (db, events) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            events.Append<Order>(_id, new OrderChanged(7));
            await db.SaveChangesAsync();
            await transaction.RollbackAsync();
        });
        Assert.Single(await _f.StoredAsync());

        await _f.InScopeAsync(async (db, events) =>
        {
            events.Append<Order>(_id, new OrderChanged(8));
            await db.SaveChangesAsync();
        });

        Assert.Equal([(1, 1), (2, 8)], (await _f.StoredAsync()).Select(e => (e.OrderNumber, e.N)));
    }

    [Fact]
    public async Task Events_written_without_the_aggregate_continue_the_same_numbers()
    {
        await CreateOrderAsync(1);
        await _f.InScopeAsync(async (db, events) =>
        {
            events.Append<Order>(_id, new OrderChanged(2));
            await db.SaveChangesAsync();
        });
        // Plain SQL on the application's own login. The numbers it sends are ignored.
        await _f.ExecuteAsync($$"""
            insert into sales.event_store (event_id, record_type, record_id, type, payload, occurred_at, order_number, position)
            values (gen_random_uuid(), 'order', '{{_id.Value}}', 'sales.order-changed.v1', '{"n":3}', now(), 99, 99)
            """, _f.App);
        await _f.InScopeAsync(async (db, _) =>
        {
            (await db.Set<Order>().SingleAsync(o => o.Id == _id)).RaiseEvent(new OrderChanged(4));
            await db.SaveChangesAsync();
        });

        var store = await _f.StoredAsync();
        Assert.Equal([1, 2, 3, 4], store.Select(e => e.OrderNumber));
        Assert.Equal([1, 2, 3, 4], store.Select(e => e.N));
        Assert.Single(store.Select(e => (e.RecordType, e.RecordId)).Distinct());
    }

    [Fact]
    public async Task An_undeclared_event_type_fails_the_save_and_is_named()
    {
        await _f.InScopeAsync(async (db, _) =>
        {
            var order = new Order(_id);
            order.RaiseEvent(new NeverDeclared());
            db.Add(order);

            var error = await SaveFailsAsync(db);

            Assert.Contains("\"sales.order-lost.v1\" is not declared", error.MessageText);
            Assert.False(await db.Set<Order>().AnyAsync(o => o.Id == _id));
        });
        Assert.Empty(await _f.StoredAsync());
    }

    [Fact]
    public async Task The_host_does_not_start_when_the_sequence_has_a_larger_cache()
    {
        Assert.Equal(1L, await _f.ExecuteAsync(
            "select seqcache from pg_sequence where seqrelid = 'sales.event_store_position'::regclass"));
        await _f.ExecuteAsync("alter sequence sales.event_store_position cache 10");
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(_f.App).UseEventStore(sp));
        var other = new OtherService();
        builder.Services.AddHostedService(_ => other);
        builder.Services.AddEventStore<SalesDbContext>(e => e.Add<OrderChanged>());
        using var host = builder.Build();

        var error = await Assert.ThrowsAsync<PostgresException>(() => host.StartAsync());

        Assert.Contains("must have CACHE 1, but has CACHE 10", error.MessageText);
        Assert.False(other.Started);
    }

    [Fact]
    public async Task Copies_that_start_together_declare_the_same_events_once()
    {
        await using var f = await EventStoreFixture.CreateAsync(declare: false);
        var startup = f.Services.GetRequiredService<EventStoreStartup<SalesDbContext>>();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => startup.DeclareAsync())));

        Assert.Equal(2L, await f.ExecuteAsync("select count(*) from sales.event_type"));
    }

    [Fact]
    public async Task Two_applications_in_one_database_have_separate_logs()
    {
        await CreateOrderAsync(1);
        await using (var scope = _f.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ReturnsDbContext>();
            scope.ServiceProvider.GetRequiredKeyedService<IEventStore>("returns").Append<Order>(_id, new OrderChanged(5));
            await db.SaveChangesAsync();
        }

        Assert.Equal([(1L, 1, 1)], (await _f.StoredAsync()).Select(e => (e.Position, e.OrderNumber, e.N)));
        Assert.Equal([(1L, 1, 5)], (await _f.StoredAsync("\"Return's {1} \"\"log\"\"\""))
            .Select(e => (e.Position, e.OrderNumber, e.N)));
    }

    [Fact]
    public async Task The_tables_belong_to_an_ordinary_role_and_the_application_cannot_read_the_log()
    {
        Assert.Equal(false, await _f.ExecuteAsync("""
            select bool_or(r.rolsuper) from pg_class c join pg_roles r on r.oid = c.relowner
            where c.relnamespace = 'sales'::regnamespace
            """));
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            _f.ExecuteAsync("select 1 from sales.event_store", _f.App));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task An_event_raised_after_a_later_one_is_rejected_instead_of_stored_in_the_wrong_order()
    {
        await _f.InScopeAsync(async (db, events) =>
        {
            var first = new OrderChanged(1);
            var second = new OrderChanged(2);
            var order = new Order(_id);
            order.RaiseEvent(second);
            order.RaiseEvent(first);
            db.Add(order);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("wrong order", error.Message);

            var other = new OrderId(Guid.NewGuid());
            events.Append<Order>(other, second);
            Assert.Throws<InvalidOperationException>(() => events.Append<Order>(other, first));
        });
    }

    [Fact]
    public async Task An_aggregate_whose_id_comes_from_the_database_is_rejected()
    {
        await _f.InScopeAsync(async (db, _) =>
        {
            var ticket = new Ticket();
            ticket.Open();
            db.Add(ticket);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("gets its id from the database", error.Message);
        });
    }

    [Fact]
    public async Task A_rejected_save_leaves_nothing_behind_for_the_next_one()
    {
        var other = new Order(new OrderId(Guid.NewGuid()));
        await _f.InScopeAsync(async (db, _) =>
        {
            var good = new Order(_id);
            good.Change(1);
            var bad = new Order(new OrderId(Guid.NewGuid()));
            var first = new OrderChanged(1);
            bad.RaiseEvent(new OrderChanged(2));
            bad.RaiseEvent(first);
            db.AddRange(good, bad);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Empty(db.ChangeTracker.Entries<EventStoreEntry>());

            // Give up on both orders and save something else with the same context.
            db.Entry(good).State = EntityState.Detached;
            db.Entry(bad).State = EntityState.Detached;
            other.Change(1);
            db.Add(other);
            await db.SaveChangesAsync();
        });

        Assert.Equal(other.Id.Value.ToString(), Assert.Single(await _f.StoredAsync()).RecordId);
    }

    [Fact]
    public async Task One_event_raised_for_two_records_is_rejected()
    {
        await _f.InScopeAsync(async (db, _) =>
        {
            var e = new OrderChanged(1);
            var from = new Order(_id);
            var to = new Order(new OrderId(Guid.NewGuid()));
            from.RaiseEvent(e);
            to.RaiseEvent(e);
            db.AddRange(from, to);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            Assert.Contains("two records", error.Message);
        });
    }

    [Fact]
    public async Task Storing_an_event_twice_fails_and_leaves_no_gap()
    {
        await CreateOrderAsync(1);
        const string again = """
            insert into sales.event_store (event_id, record_type, record_id, type, payload, occurred_at)
            select event_id, record_type, record_id, type, payload, occurred_at from sales.event_store
            on conflict do nothing
            """;

        var error = await Assert.ThrowsAsync<PostgresException>(() => _f.ExecuteAsync(again));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        Assert.Equal(1, await _f.ExecuteAsync("select last_order_number from sales.event_record"));
    }

    [Fact]
    public async Task An_id_that_has_no_text_form_is_rejected()
    {
        await _f.InScopeAsync(async (db, _) =>
        {
            var parcel = new Parcel(Guid.NewGuid());
            parcel.Send();
            db.Add(parcel);
            await Assert.ThrowsAsync<NotSupportedException>(() => db.SaveChangesAsync());
        });
    }

    [Theory]
    [InlineData(typeof(Clashing.Parcel), "are both called 'Parcel'")]
    [InlineData(typeof(CardPayment), "[RecordName] on")]
    public async Task Startup_fails_when_record_names_are_unclear(Type extra, string message)
    {
        var services = new ServiceCollection();
        services.AddDbContext<UnclearDbContext>(o => o.UseNpgsql(_f.App)
            .ReplaceService<IModelCacheKeyFactory, NoModelCache>());
        services.AddSingleton<Type>(_ => extra);
        services.AddEventStore<UnclearDbContext>(e => e.Add<OrderChanged>());
        await using var provider = services.BuildServiceProvider();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetRequiredService<EventStoreStartup<UnclearDbContext>>().DeclareAsync());

        Assert.Contains(message, error.Message);
    }

    [Fact]
    public async Task Appending_with_the_wrong_kind_of_id_is_rejected()
    {
        // An id that is formatted differently would quietly start a second series of numbers.
        await _f.InScopeAsync((_, events) =>
        {
            Assert.Throws<ArgumentException>(() => events.Append<Order>(_id.Value, new OrderChanged(1)));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public void The_event_store_table_is_left_out_of_generated_migrations()
    {
        using var scope = _f.Services.CreateScope();
        var script = scope.ServiceProvider.GetRequiredService<SalesDbContext>().Database.GenerateCreateScript();

        Assert.Contains("orders", script);
        Assert.DoesNotContain("event_store", script);
    }

    [Fact]
    public void Registering_the_event_store_leaves_the_outbox_serializer_alone()
    {
        var services = new ServiceCollection();
        services.AddEventStore<SalesDbContext>(e => e.Add<OrderChanged>());
        services.AddTentaclesOutbox(typeof(OrderChanged).Assembly);
        using var provider = services.BuildServiceProvider();

        Assert.IsType<OrderChanged>(provider.GetRequiredService<IEventSerializer>()
            .Deserialize("sales.order-changed.v1", """{"n":1}"""));
    }

    [Fact]
    public void Two_logs_cannot_share_a_registration()
    {
        var services = new ServiceCollection();
        services.AddEventStore<SalesDbContext>(_ => { });

        Assert.Throws<InvalidOperationException>(() => services.AddEventStore<SalesDbContext>(_ => { }, "again"));
        Assert.Throws<InvalidOperationException>(() => services.AddEventStore<ReturnsDbContext>(_ => { }));
        services.AddEventStore<ReturnsDbContext>(_ => { }, "returns");
    }

    [Fact]
    public void Two_logs_cannot_use_one_name_for_different_events()
    {
        var services = new ServiceCollection();
        services.AddEventStore<SalesDbContext>(e => e.Add<OrderChanged>());

        var error = Assert.Throws<InvalidOperationException>(() => services.AddEventStore<ReturnsDbContext>(
            e => e.Add(EventDeclarationsTests.ClashWithOrderChanged()), "returns"));
        Assert.Contains("sales.order-changed.v1", error.Message);
    }

    /// <summary>Maps the parcel and payment aggregates plus one that makes a record name unclear.</summary>
    private sealed class UnclearDbContext(DbContextOptions<UnclearDbContext> options, Type extra) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("sales");
            modelBuilder.Entity<Parcel>().ToTable("first_parcel");
            modelBuilder.Entity<Payment>();
            modelBuilder.Entity(extra);
            modelBuilder.AddEventStore();
            modelBuilder.ApplyAggregateConventions();
        }
    }

    private sealed class NoModelCache : IModelCacheKeyFactory
    {
        public object Create(DbContext context, bool designTime) => new();
    }

    private sealed class OtherService : BackgroundService
    {
        public bool Started { get; private set; }

        public override Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }
}
