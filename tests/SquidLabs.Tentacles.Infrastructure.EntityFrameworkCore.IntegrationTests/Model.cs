using Microsoft.EntityFrameworkCore;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Domain.Specification;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Persistence;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests;

/// <summary>Free-form style attributes, stored as one jsonb column.</summary>
public sealed class StyleAttributes
{
    public string Fabric { get; set; } = "";
    public int Gsm { get; set; }
    public List<string> Tags { get; set; } = [];
    public Care Care { get; set; } = new();
}

public sealed class Care
{
    public int WashTemperature { get; set; }
}

public sealed class Style : AggregateRoot<Guid>
{
    public Style(Guid id, string name, string season, StyleAttributes attributes) : base(id)
    {
        Name = name;
        Season = season;
        Attributes = attributes;
    }

    private Style()
    {
        Name = null!;
        Season = null!;
        Attributes = null!;
    }

    public string Name { get; private set; }
    public string Season { get; private set; }
    public StyleAttributes Attributes { get; private set; }
}

public sealed class SampleDbContext(DbContextOptions<SampleDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Style>(b =>
        {
            b.ToTable("style");
            b.Property(s => s.Id).ValueGeneratedNever();
            b.OwnsOne(s => s.Attributes, a =>
            {
                a.ToJson("attributes");
                a.OwnsOne(x => x.Care);
            });
        });
        modelBuilder.AddOutbox();
        modelBuilder.ApplyAggregateConventions();
    }
}

public sealed class StyleRepository(SampleDbContext db) : EfRepository<SampleDbContext, Style, Guid>(db);

// Specifications as a module would write them.

public sealed class StylesInSeason : Specification<Style>
{
    public StylesInSeason(string season)
    {
        Where(s => s.Season == season);
        OrderBy(s => s.Name);
        ReadOnly();
    }
}

public sealed class StylesMadeOf : Specification<Style>
{
    public StylesMadeOf(string fabric) => Where(s => s.Attributes.Fabric == fabric);
}

public sealed class StylesTagged : Specification<Style>
{
    public StylesTagged(string tag) => Where(s => s.Attributes.Tags.Contains(tag));
}

public sealed class HeavierThan : Specification<Style>
{
    public HeavierThan(int gsm) => Where(s => s.Attributes.Gsm > gsm);
}

public sealed class WashAtOrBelow : Specification<Style>
{
    public WashAtOrBelow(int celsius) => Where(s => s.Attributes.Care.WashTemperature <= celsius);
}

public sealed class StylePage : Specification<Style>
{
    public StylePage(int page, int size)
    {
        OrderByDescending(s => s.Attributes.Gsm);
        OrderBy(s => s.Name);
        Page(page, size);
        ReadOnly();
    }
}
