using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.Events;

/// <summary>A fresh database with the Catalog and Costing schemas, and the event services wired up.</summary>
public sealed class EventsFixture : IAsyncDisposable
{
    private EventsFixture(ServiceProvider services, string connection)
    {
        Services = services;
        Connection = connection;
    }

    public ServiceProvider Services { get; }
    public string Connection { get; }
    public FakeTimeProvider Time => Services.GetRequiredService<FakeTimeProvider>();
    public Probe Probe => Services.GetRequiredService<Probe>();
    public OutboxProcessor<CatalogDbContext> Processor => Services.GetRequiredService<OutboxProcessor<CatalogDbContext>>();

    public static Task<EventsFixture> CreateAsync(Action<OutboxDispatcherOptions>? configure = null,
        Action<IServiceCollection>? extra = null)
    {
        var server = Environment.GetEnvironmentVariable("TENTACLES_TEST_POSTGRES") ??
                     "Host=localhost;Port=5432;Username=postgres;Password=postgres";
        return BuildAsync($"{server};Database=tentacles_events_{Guid.NewGuid():N}", configure, extra, true);
    }

    /// <summary>A second set of services on the same database, standing in for another process.</summary>
    public static async Task<EventsFixture> AttachAsync(EventsFixture existing)
    {
        var other = await BuildAsync(existing.Connection, null, null, false);
        other.Time.AdjustTime(existing.Time.GetUtcNow());
        other._owner = false;
        return other;
    }

    private bool _owner = true;

    private static async Task<EventsFixture> BuildAsync(string connection, Action<OutboxDispatcherOptions>? configure,
        Action<IServiceCollection>? extra, bool create)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // A whole second, so times survive Postgres's microsecond precision unchanged.
        var fakeTime = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
        services.AddSingleton(fakeTime);
        services.AddSingleton<TimeProvider>(fakeTime);
        services.AddSingleton<Probe>();
        services.AddTentaclesOutbox(typeof(EventsFixture).Assembly);
        services.AddDbContext<CatalogDbContext>((sp, o) => o.UseNpgsql(connection).UseTentacles(sp));
        services.AddDbContext<CostingDbContext>((sp, o) => o.UseNpgsql(connection).UseTentacles(sp));
        services.AddUnitOfWork<CatalogDbContext>();
        services.AddEventPublisher<CatalogDbContext>("catalog");
        services.AddEventHandler<PublishMaterialPrice, CatalogDbContext>();
        services.AddEventHandler<CopyMaterialPrice, CostingDbContext>();
        services.AddEventHandlerWithoutInbox<NotifyBuyers>();
        services.AddOutboxDispatcher<CatalogDbContext>(configure);
        extra?.Invoke(services);
        var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        if (!create) return new EventsFixture(provider, connection);

        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Database.EnsureCreatedAsync();
        // EnsureCreated skips a database that already has tables, so create Costing's tables directly.
        await scope.ServiceProvider.GetRequiredService<CostingDbContext>().GetService<IRelationalDatabaseCreator>()
            .CreateTablesAsync();

        return new EventsFixture(provider, connection);
    }

    public async Task<Guid> CreateMaterialAsync(decimal price)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var material = new Material(Guid.CreateVersion7(), price);
        db.Add(material);
        await db.SaveChangesAsync();
        return material.Id;
    }

    public async Task ChangePriceAsync(Guid id, decimal price)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var material = await db.Set<Material>().SingleAsync(m => m.Id == id);
        material.ChangePrice(price);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
    }

    /// <summary>Runs batches until nothing is claimed.</summary>
    public async Task DrainAsync()
    {
        for (var i = 0; i < 20 && await Processor.ProcessBatchAsync() > 0; i++)
        {
        }
    }

    public async Task<List<OutboxMessage>> OutboxAsync()
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Set<OutboxMessage>()
            .AsNoTracking().OrderBy(m => m.OccurredAt).ToListAsync();
    }

    public async Task<CostingPrice?> CostingPriceAsync(Guid id)
    {
        await using var scope = Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<CostingDbContext>().Set<CostingPrice>()
            .AsNoTracking().SingleOrDefaultAsync(p => p.MaterialId == id);
    }

    public async Task ExecuteAsync(string sql)
    {
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Database.ExecuteSqlRawAsync(sql);
    }

    public async ValueTask DisposeAsync()
    {
        if (_owner)
        {
            await using var scope = Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Database.EnsureDeletedAsync();
        }

        await Services.DisposeAsync();
    }
}
