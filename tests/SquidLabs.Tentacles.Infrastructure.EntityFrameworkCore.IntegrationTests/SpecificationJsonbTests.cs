using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.Persistence;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests;

public sealed class SpecificationJsonbTests(PostgresFixture fixture) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private readonly string _season = $"SS{Guid.NewGuid():N}"[..12];

    public async Task InitializeAsync()
    {
        using var scope = fixture.Services.CreateScope();
        var styles = scope.ServiceProvider.GetRequiredService<ISearchRepository<Style, Guid>>();
        styles.Add(Make("Boxy tee", "cotton", 180, 40, "organic", "basic"));
        styles.Add(Make("Crop tee", "cotton", 160, 30, "basic"));
        styles.Add(Make("Hoodie", "fleece", 320, 30, "organic"));
        styles.Add(Make("Linen shirt", "linen", 140, 40));
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private Style Make(string name, string fabric, int gsm, int wash, params string[] tags) =>
        new(Guid.CreateVersion7(), name, _season, new StyleAttributes
        {
            Fabric = fabric, Gsm = gsm, Tags = [..tags], Care = new Care { WashTemperature = wash }
        });

    private async Task<List<string>> Names(Func<StylesInSeason, Domain.Specification.Specification<Style>> build)
    {
        using var scope = fixture.Services.CreateScope();
        var styles = scope.ServiceProvider.GetRequiredService<ISearchRepository<Style, Guid>>();
        var found = await styles.ListAsync(build(new StylesInSeason(_season)));
        return found.Select(s => s.Name).ToList();
    }

    [Fact]
    public async Task Filters_on_a_jsonb_property()
    {
        Assert.Equal(["Boxy tee", "Crop tee"], await Names(s => s.And(new StylesMadeOf("cotton"))));
    }

    [Fact]
    public async Task Filters_on_a_number_inside_jsonb()
    {
        Assert.Equal(["Boxy tee", "Hoodie"], await Names(s => s.And(new HeavierThan(170))));
    }

    [Fact]
    public async Task Filters_on_a_nested_jsonb_object()
    {
        Assert.Equal(["Crop tee", "Hoodie"], await Names(s => s.And(new WashAtOrBelow(30))));
    }

    [Fact]
    public async Task Filters_on_an_array_inside_jsonb()
    {
        Assert.Equal(["Boxy tee", "Hoodie"], await Names(s => s.And(new StylesTagged("organic"))));
    }

    [Fact]
    public async Task Combines_jsonb_specifications_with_and_or_not()
    {
        Assert.Equal(["Boxy tee", "Hoodie", "Linen shirt"],
            await Names(s => s.And(new StylesTagged("organic").Or(new StylesMadeOf("linen")))));
        Assert.Equal(["Hoodie", "Linen shirt"], await Names(s => s.And(new StylesMadeOf("cotton").Not())));
    }

    [Fact]
    public async Task Orders_and_pages_by_jsonb_values()
    {
        using var scope = fixture.Services.CreateScope();
        var styles = scope.ServiceProvider.GetRequiredService<ISearchRepository<Style, Guid>>();
        var season = new StylesInSeason(_season);

        var page1 = await styles.ListAsync(new StylePage(1, 2).And(season));
        var page2 = await styles.ListAsync(new StylePage(2, 2).And(season));

        Assert.Equal(["Hoodie", "Boxy tee"], page1.Select(s => s.Name));
        Assert.Equal(["Crop tee", "Linen shirt"], page2.Select(s => s.Name));
        Assert.Equal(4, await styles.CountAsync(new StylePage(1, 2).And(season)));
        Assert.True(await styles.AnyAsync(season.And(new HeavierThan(300))));
        Assert.False(await styles.AnyAsync(season.And(new HeavierThan(400))));
    }

    [Fact]
    public void Specifications_translate_to_jsonb_sql()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SampleDbContext>();

        var sql = db.Set<Style>().Apply(new StylesTagged("organic").And(new WashAtOrBelow(30))).ToQueryString();

        // The whole filter runs in Postgres with jsonb operators, not in memory.
        // Npgsql 10 output:
        //   WHERE (s.attributes -> 'Tags') @> to_jsonb(@tag)
        //     AND (CAST(s.attributes #>> '{Care,WashTemperature}' AS integer)) <= @celsius
        Assert.Contains("s.attributes -> 'Tags') @> to_jsonb(@tag)", sql);
        Assert.Contains("s.attributes #>> '{Care,WashTemperature}'", sql);
    }

    [Fact]
    public async Task A_jsonb_change_is_saved_and_bumps_the_version()
    {
        Guid id;
        using (var scope = fixture.Services.CreateScope())
        {
            var styles = scope.ServiceProvider.GetRequiredService<ISearchRepository<Style, Guid>>();
            var style = await styles.FirstOrDefaultAsync(new StylesInSeason(_season).And(new StylesMadeOf("linen")));
            Assert.NotNull(style);
            // StylesInSeason is read-only, so reload the aggregate tracked before changing it.
            var tracked = await styles.GetAsync(style!.Id);
            tracked!.Attributes.Gsm = 150;
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
            id = tracked.Id;
        }

        using var read = fixture.Services.CreateScope();
        var reloaded = await read.ServiceProvider.GetRequiredService<ISearchRepository<Style, Guid>>().GetAsync(id);
        Assert.Equal(150, reloaded!.Attributes.Gsm);
        // Only the jsonb document changed, but it is part of the aggregate, so the version still moves.
        Assert.Equal(1, reloaded.Version);
    }
}
