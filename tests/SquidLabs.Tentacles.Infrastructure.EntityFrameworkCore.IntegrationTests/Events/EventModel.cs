using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.Events;

// Two modules in one database, each in its own schema: Catalog owns materials and publishes price changes;
// Costing keeps its own copy of prices and never reads Catalog's tables.

// ---- Catalog module

public sealed record MaterialPriceChanged(Guid MaterialId, decimal Price) : DomainEvent;

[EventName("catalog.material-price-changed.v1")]
public sealed record MaterialPriceChangedV1(Guid MaterialId, decimal Price) : IntegrationEvent;

public sealed class Material : AggregateRoot<Guid>
{
    public Material(Guid id, decimal price) : base(id) => Price = price;

    private Material()
    {
    }

    public decimal Price { get; private set; }

    public void ChangePrice(decimal price)
    {
        Price = price;
        Raise(new MaterialPriceChanged(Id, price));
    }
}

public sealed class CatalogDbContext(DbContextOptions<CatalogDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("catalog");
        modelBuilder.Entity<Material>(b =>
        {
            b.ToTable("material");
            b.Property(m => m.Id).ValueGeneratedNever();
        });
        modelBuilder.AddOutbox(schema: "catalog");
        modelBuilder.AddInbox(schema: "catalog");
        modelBuilder.ApplyAggregateConventions();
    }
}

/// <summary>Turns the internal domain event into the public integration event, in Catalog's outbox.</summary>
public sealed class PublishMaterialPrice([FromKeyedServices("catalog")] IEventPublisher publisher, Probe probe)
    : IEventHandler<MaterialPriceChanged>
{
    public Task HandleAsync(MaterialPriceChanged e, CancellationToken cancellationToken)
    {
        probe.Hit(this, e.EventId);
        publisher.Publish(new MaterialPriceChangedV1(e.MaterialId, e.Price));
        return Task.CompletedTask;
    }
}

// ---- Costing module

public sealed class CostingPrice
{
    public Guid MaterialId { get; set; }
    public decimal Price { get; set; }
    public int Updates { get; set; }
}

public sealed class CostingDbContext(DbContextOptions<CostingDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("costing");
        modelBuilder.Entity<CostingPrice>(b =>
        {
            b.ToTable("material_price");
            b.HasKey(p => p.MaterialId);
        });
        modelBuilder.AddInbox(schema: "costing");
    }
}

/// <summary>Keeps Costing's own copy of the price. Leaves saving to the dispatcher.</summary>
public sealed class CopyMaterialPrice(CostingDbContext db, Probe probe) : IEventHandler<MaterialPriceChangedV1>
{
    public async Task HandleAsync(MaterialPriceChangedV1 e, CancellationToken cancellationToken)
    {
        probe.Hit(this, e.EventId);
        var row = await db.Set<CostingPrice>().FindAsync([e.MaterialId], cancellationToken);
        if (row is null) db.Add(row = new CostingPrice { MaterialId = e.MaterialId });
        row.Price = e.Price;
        row.Updates++;
    }
}

/// <summary>A side effect outside the database, registered without an inbox.</summary>
public sealed class NotifyBuyers(Probe probe) : IEventHandler<MaterialPriceChangedV1>
{
    public Task HandleAsync(MaterialPriceChangedV1 e, CancellationToken cancellationToken)
    {
        probe.Hit(this, e.EventId);
        return Task.CompletedTask;
    }
}

/// <summary>Counts handler calls and can make a handler fail on demand.</summary>
public sealed class Probe
{
    private readonly ConcurrentDictionary<string, int> _calls = new();
    public ConcurrentDictionary<Type, Exception> FailWith { get; } = new();
    public TaskCompletionSource<Guid> FirstCopy { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Hit(object handler, Guid eventId)
    {
        _calls.AddOrUpdate(handler.GetType().Name, 1, (_, n) => n + 1);
        if (FailWith.TryGetValue(handler.GetType(), out var e)) throw e;
        if (handler is CopyMaterialPrice) FirstCopy.TrySetResult(eventId);
    }

    public int Calls<THandler>() => _calls.GetValueOrDefault(typeof(THandler).Name);
}
