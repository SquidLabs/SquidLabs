using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Application.Messaging;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Persistence;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Tests;

public sealed record Money(decimal Amount, string Currency) : ValueObject;

[DomainEventName("test.style-renamed.v1")]
public sealed record StyleRenamed(Guid StyleId, string Name) : DomainEvent;

public sealed record StyleCreated(Guid StyleId) : DomainEvent;

public sealed class Style : AggregateRoot<Guid>
{
    private readonly List<Colourway> _colourways = [];

    public Style(Guid id, string name, Money targetPrice) : base(id)
    {
        Name = name;
        TargetPrice = targetPrice;
        Raise(new StyleCreated(id));
    }

    private Style()
    {
        Name = null!;
        TargetPrice = null!;
    }

    public string Name { get; private set; }
    public Money TargetPrice { get; private set; }
    public IReadOnlyList<Colourway> Colourways => _colourways;

    public void Rename(string name)
    {
        Name = name;
        Raise(new StyleRenamed(Id, name));
    }

    /// <summary>Changes only a child row; the event makes the root's version move too.</summary>
    public void AddColourway(string name)
    {
        _colourways.Add(new Colourway(Guid.CreateVersion7(), name));
        Raise(new StyleRenamed(Id, Name));
    }
}

public sealed class Colourway : Entity<Guid>
{
    public Colourway(Guid id, string name) : base(id)
    {
        Name = name;
    }

    private Colourway()
    {
        Name = null!;
    }

    public string Name { get; private set; }
}

public readonly record struct SupplierId(Guid Value);

public sealed class Supplier(SupplierId id, string name) : AggregateRoot<SupplierId>(id)
{
    public string Name { get; private set; } = name;
}

public sealed class SupplierRepository(TestDbContext context)
    : EfRepository<TestDbContext, Supplier, SupplierId>(context);

public sealed class TestDbContext(DbContextOptions<TestDbContext> options) : DbContext(options)
{
    public DbSet<Style> Styles => Set<Style>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Style>(b =>
        {
            b.ToTable("style");
            b.Property(s => s.Id).ValueGeneratedNever();
            b.ComplexProperty(s => s.TargetPrice);
            b.HasMany(s => s.Colourways).WithOne().HasForeignKey("style_id");
            b.Navigation(s => s.Colourways).HasField("_colourways");
        });
        modelBuilder.Entity<Colourway>().Property(c => c.Id).ValueGeneratedNever();

        modelBuilder.Entity<Supplier>(b =>
        {
            b.Property(s => s.Id).HasConversion(id => id.Value, v => new SupplierId(v)).ValueGeneratedNever();
        });

        modelBuilder.AddOutbox();
        modelBuilder.ApplyAggregateConventions();
    }
}

public sealed class StyleRepository(TestDbContext context) : EfRepository<TestDbContext, Style, Guid>(context)
{
    protected override IQueryable<Style> Query => Set.Include(s => s.Colourways);
}

public sealed record RenameStyle(Guid StyleId, string Name) : ICommand;

public sealed class RenameStyleHandler(IRepository<Style, Guid> styles, IUnitOfWork unitOfWork)
    : ICommandHandler<RenameStyle>
{
    public async Task HandleAsync(RenameStyle command, CancellationToken cancellationToken = default)
    {
        var style = await styles.GetAsync(command.StyleId, cancellationToken)
                    ?? throw new InvalidOperationException("Style not found.");
        style.Rename(command.Name);
        await unitOfWork.SaveChangesAsync(cancellationToken);
    }
}

public sealed record GetStyleName(Guid StyleId) : IQuery<string?>;

public sealed class GetStyleNameHandler(TestDbContext db) : IQueryHandler<GetStyleName, string?>
{
    public Task<string?> HandleAsync(GetStyleName query, CancellationToken cancellationToken = default)
    {
        return db.Styles.AsNoTracking().Where(s => s.Id == query.StyleId).Select(s => s.Name)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
