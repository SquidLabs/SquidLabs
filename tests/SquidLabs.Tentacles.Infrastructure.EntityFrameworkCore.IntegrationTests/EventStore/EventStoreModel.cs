using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventStore;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

[EventName("sales.order-changed.v1")]
public sealed record OrderChanged(int N) : DomainEvent;

[EventName("sales.order-noted.v1")]
public sealed record OrderNoted(int N) : DomainEvent;

[EventName("sales.order-lost.v1")]
public sealed record NeverDeclared : DomainEvent;

public readonly record struct OrderId(Guid Value);

[RecordName("order")]
public sealed class Order : AggregateRoot<OrderId>
{
    public Order(OrderId id) : base(id)
    {
    }

    private Order()
    {
    }

    public string? Note { get; set; }

    public void Change(int times)
    {
        for (var i = 1; i <= times; i++) Raise(new OrderChanged(i));
    }

    public void RaiseEvent(IDomainEvent e) => Raise(e);
}

/// <summary>Its id comes from the database, so it isn't known when the event is stored.</summary>
public sealed class Ticket : AggregateRoot<int>
{
    public void Open() => Raise(new OrderChanged(1));
}

/// <summary>Its id is stored as bytes, which have no text form.</summary>
public sealed class Parcel(Guid id) : AggregateRoot<Guid>(id)
{
    public void Send() => Raise(new OrderChanged(1));
}

public static class Clashing
{
    /// <summary>The same class name as the parcel above.</summary>
    public sealed class Parcel(Guid id) : AggregateRoot<Guid>(id);
}

public class Payment(Guid id) : AggregateRoot<Guid>(id);

[RecordName("card-payment")]
public sealed class CardPayment(Guid id) : Payment(id);

public abstract class ShopDbContext(DbContextOptions options, string schema) : DbContext(options)
{
    public string Schema { get; } = schema;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(Schema);
        modelBuilder.Entity<Order>(b =>
        {
            b.ToTable("orders");
            b.Property(o => o.Id).HasConversion(id => id.Value, v => new OrderId(v)).ValueGeneratedNever();
            b.Property(o => o.Note).HasMaxLength(10);
        });
        modelBuilder.Entity<Ticket>().ToTable("ticket");
        modelBuilder.Entity<Parcel>(b =>
        {
            b.ToTable("parcel");
            b.Property(p => p.Id).HasConversion(id => id.ToByteArray(), v => new Guid(v)).ValueGeneratedNever();
        });
        modelBuilder.AddEventStore();
        modelBuilder.ApplyAggregateConventions();
    }
}

public sealed class SalesDbContext(DbContextOptions<SalesDbContext> options) : ShopDbContext(options, "sales");

/// <summary>A second application in the same database, with a schema name that needs quoting.</summary>
public sealed class ReturnsDbContext(DbContextOptions<ReturnsDbContext> options)
    : ShopDbContext(options, "Return's {1} \"log\"");

/// <summary>What an application writes: its own tables, then the event store's scripts.</summary>
public abstract class CreateShop(string schema) : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.EnsureSchema(schema);
        migrationBuilder.CreateTable("orders", t => new
        {
            Id = t.Column<Guid>(), Note = t.Column<string>(maxLength: 10, nullable: true), version = t.Column<int>()
        }, schema, t => t.PrimaryKey("pk_orders", o => o.Id));
        migrationBuilder.Sql(EventStoreScripts.Create(schema));
        migrationBuilder.Sql(EventStoreScripts.CreateReaders(schema));
        migrationBuilder.Sql(EventStoreScripts.CreateFailures(schema));
        migrationBuilder.Sql(EventStoreScripts.CreateVersions(schema));
        migrationBuilder.Sql(EventStoreScripts.CreatePartitions(schema));
    }
}

[DbContext(typeof(SalesDbContext)), Migration("20261201000000_CreateSales")]
public sealed class CreateSales() : CreateShop("sales");

[DbContext(typeof(ReturnsDbContext)), Migration("20261201000001_CreateReturns")]
public sealed class CreateReturns() : CreateShop("Return's {1} \"log\"");
