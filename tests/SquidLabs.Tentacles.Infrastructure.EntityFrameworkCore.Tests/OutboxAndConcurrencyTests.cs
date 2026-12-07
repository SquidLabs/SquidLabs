using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.Messaging;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Tests;

public sealed class OutboxAndConcurrencyTests : IDisposable
{
    private readonly Fixture _fixture = new();

    public void Dispose()
    {
        _fixture.Dispose();
    }

    private async Task<Guid> CreateStyleAsync(string name = "Tee")
    {
        using var scope = _fixture.Services.CreateScope();
        var style = new Style(Guid.CreateVersion7(), name, new Money(12.5m, "USD"));
        scope.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>().Add(style);
        await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
        Assert.Empty(style.DomainEvents);
        return style.Id;
    }

    private List<OutboxMessage> Outbox()
    {
        using var scope = _fixture.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<TestDbContext>().Set<OutboxMessage>()
            .AsNoTracking().OrderBy(m => m.Id).ToList();
    }

    [Fact]
    public async Task Events_are_written_to_the_outbox_with_the_aggregate()
    {
        var id = await CreateStyleAsync();

        using (var scope = _fixture.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ICommandHandler<RenameStyle>>()
                .HandleAsync(new RenameStyle(id, "Boxy tee"));
        }

        var outbox = Outbox();
        Assert.Equal(2, outbox.Count);
        Assert.Equal(typeof(StyleCreated).FullName, outbox[0].Type);
        Assert.Equal("test.style-renamed.v1", outbox[1].Type);
        Assert.Equal(nameof(Style), outbox[1].AggregateType);
        Assert.Equal(id.ToString(), outbox[1].AggregateId);
        Assert.Null(outbox[1].ProcessedAt);

        var serializer = _fixture.Services.GetRequiredService<IDomainEventSerializer>();
        var renamed = Assert.IsType<StyleRenamed>(serializer.Deserialize(outbox[1].Type, outbox[1].Payload));
        Assert.Equal("Boxy tee", renamed.Name);
        Assert.Equal(outbox[1].Id, renamed.EventId);
    }

    [Fact]
    public async Task Each_change_bumps_the_version()
    {
        var id = await CreateStyleAsync();

        for (var i = 1; i <= 2; i++)
        {
            using var scope = _fixture.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ICommandHandler<RenameStyle>>()
                .HandleAsync(new RenameStyle(id, $"Name {i}"));
        }

        using var read = _fixture.Services.CreateScope();
        var style = await read.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>().GetAsync(id);
        Assert.Equal(2, style!.Version);
        Assert.Equal("Name 2", style.Name);
        Assert.Equal("Name 2", await read.ServiceProvider
            .GetRequiredService<IQueryHandler<GetStyleName, string?>>().HandleAsync(new GetStyleName(id)));
    }

    [Fact]
    public async Task A_child_only_change_still_bumps_the_root_version()
    {
        var id = await CreateStyleAsync();

        using (var scope = _fixture.Services.CreateScope())
        {
            var style = await scope.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>().GetAsync(id);
            style!.AddColourway("Black");
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
        }

        using var read = _fixture.Services.CreateScope();
        var reloaded = await read.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>().GetAsync(id);
        Assert.Equal(1, reloaded!.Version);
        Assert.Single(reloaded.Colourways);
    }

    [Fact]
    public async Task A_stale_save_is_rejected_and_writes_nothing()
    {
        var id = await CreateStyleAsync();

        using var first = _fixture.Services.CreateScope();
        using var second = _fixture.Services.CreateScope();
        var mine = await first.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>().GetAsync(id);
        var theirs = await second.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>().GetAsync(id);

        theirs!.Rename("Theirs");
        await second.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();

        mine!.Rename("Mine");
        var conflict = await Assert.ThrowsAsync<ConcurrencyConflictException>(() =>
            first.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync());
        Assert.Contains(typeof(Style), conflict.AggregateTypes);

        // The losing command's event stays on the aggregate and never reaches the outbox.
        Assert.Single(mine.DomainEvents);
        Assert.Equal(0, mine.Version);
        Assert.Equal(["Theirs"], Outbox().Skip(1).Select(m =>
            ((StyleRenamed)_fixture.Services.GetRequiredService<IDomainEventSerializer>()
                .Deserialize(m.Type, m.Payload)!).Name));

        using var read = _fixture.Services.CreateScope();
        Assert.Equal("Theirs", (await read.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>()
            .GetAsync(id))!.Name);
    }

    [Fact]
    public async Task Saving_without_changes_does_not_bump_the_version()
    {
        var id = await CreateStyleAsync();

        using (var scope = _fixture.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>().GetAsync(id);
            await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().SaveChangesAsync();
        }

        using var read = _fixture.Services.CreateScope();
        Assert.Equal(0, (await read.ServiceProvider.GetRequiredService<IRepository<Style, Guid>>()
            .GetAsync(id))!.Version);
    }

    [Fact]
    public async Task Strongly_typed_ids_with_a_converter_can_be_loaded()
    {
        var id = new SupplierId(Guid.CreateVersion7());
        using (var scope = _fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestDbContext>();
            new SupplierRepository(db).Add(new Supplier(id, "Mill"));
            await db.SaveChangesAsync();
        }

        using var read = _fixture.Services.CreateScope();
        var supplier = await new SupplierRepository(read.ServiceProvider.GetRequiredService<TestDbContext>())
            .GetAsync(id);
        Assert.Equal("Mill", supplier!.Name);
    }

    [Fact]
    public void Handlers_are_registered_by_assembly_scan()
    {
        using var scope = _fixture.Services.CreateScope();
        Assert.IsType<RenameStyleHandler>(scope.ServiceProvider.GetRequiredService<ICommandHandler<RenameStyle>>());
        Assert.IsType<GetStyleNameHandler>(
            scope.ServiceProvider.GetRequiredService<IQueryHandler<GetStyleName, string?>>());
    }
}
