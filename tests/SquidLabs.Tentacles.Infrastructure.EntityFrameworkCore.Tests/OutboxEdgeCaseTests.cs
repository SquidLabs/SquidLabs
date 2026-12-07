using System.Reflection;
using System.Reflection.Emit;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Persistence;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Tests;

/// <summary>Retry, failure and conflict-recovery paths of the outbox interceptor, plus the serializer and mapping.</summary>
public sealed class OutboxEdgeCaseTests : IDisposable
{
    private readonly SqliteConnection _articleConnection = new("DataSource=:memory:");
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly DomainEventOutboxInterceptor _interceptor =
        new(new JsonDomainEventSerializer([typeof(OutboxEdgeCaseTests).Assembly]));

    public OutboxEdgeCaseTests()
    {
        _connection.Open();
        _articleConnection.Open();
        using var db = NewContext();
        db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _connection.Dispose();
        _articleConnection.Dispose();
    }

    private TestDbContext NewContext(params IInterceptor[] extra)
    {
        return new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
            .UseSqlite(_connection)
            .AddInterceptors([_interceptor, .. extra])
            .Options);
    }

    private Guid SeedStyle()
    {
        using var db = NewContext();
        var style = new Style(Guid.CreateVersion7(), "Tee", new Money(10m, "USD"));
        db.Styles.Add(style);
        db.SaveChanges();
        return style.Id;
    }

    private List<OutboxMessage> Outbox()
    {
        using var db = NewContext();
        return db.Set<OutboxMessage>().AsNoTracking().ToList().OrderBy(m => m.OccurredAt).ToList();
    }

    private int StoredVersion(Guid id)
    {
        using var db = NewContext();
        return db.Styles.AsNoTracking().Single(s => s.Id == id).Version;
    }

    private static string RenamedTo(OutboxMessage m) =>
        ((StyleRenamed)new JsonDomainEventSerializer([typeof(StyleRenamed).Assembly]).Deserialize(m.Type, m.Payload)!).Name;

    [Fact]
    public void The_synchronous_save_writes_events_and_bumps_the_version()
    {
        var id = SeedStyle();

        using (var db = NewContext())
        {
            db.Styles.Single(s => s.Id == id).Rename("Sync");
            db.SaveChanges();
            Assert.Empty(db.Styles.Local.Single().DomainEvents);
        }

        Assert.Equal(1, StoredVersion(id));
        Assert.Equal(["Sync"], Outbox().Where(m => m.Type == "test.style-renamed.v1").Select(RenamedTo));
    }

    [Fact]
    public async Task A_save_retried_after_an_early_failure_writes_each_event_once_and_bumps_once()
    {
        var id = SeedStyle();
        var flaky = new FailOnceInterceptor();

        await using (var db = NewContext(flaky))
        {
            (await db.Styles.SingleAsync(s => s.Id == id)).Rename("Retried");
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            await db.SaveChangesAsync();
        }

        Assert.True(flaky.Failed);
        Assert.Equal(1, StoredVersion(id));
        Assert.Equal(["Retried"], Outbox().Where(m => m.Type == "test.style-renamed.v1").Select(RenamedTo));
    }

    [Fact]
    public async Task A_database_failure_drops_pending_outbox_rows_and_restores_the_version()
    {
        var id = SeedStyle();
        await using var db = NewContext();
        var style = await db.Styles.SingleAsync(s => s.Id == id);

        style.Rename(null!); // Name is NOT NULL, so the INSERT/UPDATE fails in the database.
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());

        Assert.Empty(db.ChangeTracker.Entries<OutboxMessage>());
        var version = db.Entry(style).Property(s => s.Version);
        Assert.False(version.IsModified);
        Assert.Equal(0, version.CurrentValue);
        Assert.Single(style.DomainEvents);
    }

    [Fact]
    public async Task Events_from_a_losing_save_do_not_leak_into_a_later_save_on_the_same_context()
    {
        var id = SeedStyle();
        await using var mine = NewContext();
        var stale = await mine.Styles.SingleAsync(s => s.Id == id);

        await using (var theirs = NewContext())
        {
            (await theirs.Styles.SingleAsync(s => s.Id == id)).Rename("Theirs");
            await theirs.SaveChangesAsync();
        }

        stale.Rename("Mine");
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => mine.SaveChangesAsync());

        // Give up on the stale aggregate and save something else with the same context.
        mine.Entry(stale).State = EntityState.Detached;
        mine.Styles.Add(new Style(Guid.CreateVersion7(), "Other", new Money(1m, "USD")));
        await mine.SaveChangesAsync();

        Assert.DoesNotContain("Mine", Outbox().Where(m => m.Type == "test.style-renamed.v1").Select(RenamedTo));
    }

    [Fact]
    public async Task Retrying_after_resolving_a_conflict_moves_the_version_past_the_winner()
    {
        var id = SeedStyle();
        await using var mine = NewContext();
        var stale = await mine.Styles.SingleAsync(s => s.Id == id);

        await using (var theirs = NewContext())
        {
            (await theirs.Styles.SingleAsync(s => s.Id == id)).Rename("Theirs");
            await theirs.SaveChangesAsync();
        }

        stale.Rename("Mine");
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => mine.SaveChangesAsync());

        // Client wins: take the database values as the new originals and keep our changes.
        var entry = mine.Entry(stale);
        entry.OriginalValues.SetValues((await entry.GetDatabaseValuesAsync())!);
        await mine.SaveChangesAsync();

        // Two committed changes, so version 2. Staying at 1 would let a third writer that loaded
        // version 1 overwrite "Mine" without a conflict.
        Assert.Equal(2, StoredVersion(id));
    }

    [Fact]
    public async Task Removing_an_aggregate_is_checked_against_its_version()
    {
        var id = SeedStyle();
        await using var mine = NewContext();
        var stale = await mine.Styles.SingleAsync(s => s.Id == id);

        await using (var theirs = NewContext())
        {
            (await theirs.Styles.SingleAsync(s => s.Id == id)).Rename("Theirs");
            await theirs.SaveChangesAsync();
        }

        mine.Styles.Remove(stale);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => mine.SaveChangesAsync());
        Assert.Equal(1, StoredVersion(id));
    }

    [Fact]
    public void The_serializer_returns_null_for_an_unknown_event_name()
    {
        var serializer = new JsonDomainEventSerializer([typeof(StyleRenamed).Assembly]);

        Assert.Null(serializer.Deserialize("nobody.knows.v1", "{}"));
    }

    [Fact]
    public void The_serializer_learns_event_types_from_assemblies_it_was_not_given()
    {
        var serializer = new JsonDomainEventSerializer([]);
        var e = new StyleRenamed(Guid.CreateVersion7(), "Late");

        Assert.Null(serializer.Deserialize("test.style-renamed.v1", "{}"));
        var payload = serializer.Serialize(e);

        var back = Assert.IsType<StyleRenamed>(serializer.Deserialize("test.style-renamed.v1", payload));
        Assert.Equal(e, back);
    }

    [Fact]
    public void Two_event_types_with_the_same_name_are_rejected()
    {
        var assembly = EmitEventAssembly(("First", "dup.v1"), ("Second", "dup.v1"));

        var error = Assert.Throws<InvalidOperationException>(() => new JsonDomainEventSerializer([assembly]));
        Assert.Contains("dup.v1", error.Message);
    }

    [Fact]
    public void Event_types_with_different_names_are_accepted()
    {
        var assembly = EmitEventAssembly(("First", "one.v1"), ("Second", "two.v1"));
        var serializer = new JsonDomainEventSerializer([assembly]);

        Assert.Equal("First", serializer.Deserialize("one.v1", "{}")!.GetType().Name);
        Assert.Equal("Second", serializer.Deserialize("two.v1", "{}")!.GetType().Name);
    }

    [Fact]
    public void The_outbox_can_be_mapped_to_another_table_and_schema()
    {
        var builder = new ModelBuilder();
        builder.AddOutbox("events", "styles");
        var entity = builder.Model.FindEntityType(typeof(OutboxMessage))!;

        Assert.Equal("events", entity.GetTableName());
        Assert.Equal("styles", entity.GetSchema());
        Assert.Equal("ix_events_pending", Assert.Single(entity.GetIndexes()).GetDatabaseName());
        Assert.Equal("aggregate_id", entity.FindProperty(nameof(OutboxMessage.AggregateId))!.GetColumnName());
    }

    [Fact]
    public async Task Aggregates_whose_id_type_has_no_equality_operator_can_be_loaded()
    {
        var sku = new Sku(42);
        await using (var db = NewArticleContext())
        {
            await db.Database.EnsureCreatedAsync();
            new ArticleRepository(db).Add(new Article(sku, "Zip"));
            new ArticleRepository(db).Add(new Article(new Sku(7), "Button"));
            await db.SaveChangesAsync();
        }

        await using var read = NewArticleContext();
        var repository = new ArticleRepository(read);
        Assert.Equal("Zip", (await repository.GetAsync(sku))!.Name);
        Assert.Null(await repository.GetAsync(new Sku(99)));
    }

    private ArticleDbContext NewArticleContext() =>
        new(new DbContextOptionsBuilder<ArticleDbContext>().UseSqlite(_articleConnection).Options);

    /// <summary>Builds an assembly with event classes that carry the given [DomainEventName] values.</summary>
    private static Assembly EmitEventAssembly(params (string TypeName, string EventName)[] events)
    {
        var assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName($"Events{Guid.NewGuid():N}"),
            AssemblyBuilderAccess.Run);
        var module = assembly.DefineDynamicModule("Events");
        foreach (var (typeName, eventName) in events)
        {
            var type = module.DefineType(typeName, TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.Class,
                typeof(object), [typeof(IDomainEvent)]);
            type.SetCustomAttribute(new CustomAttributeBuilder(
                typeof(DomainEventNameAttribute).GetConstructor([typeof(string)])!, [eventName]));
            type.DefineDefaultConstructor(MethodAttributes.Public);
            ImplementDefaultGetter<Guid>(type, nameof(IDomainEvent.EventId));
            ImplementDefaultGetter<DateTimeOffset>(type, nameof(IDomainEvent.OccurredAt));
            type.CreateType();
        }

        return assembly;
    }

    private static void ImplementDefaultGetter<T>(TypeBuilder type, string name)
    {
        var getter = type.DefineMethod($"get_{name}",
            MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.Final |
            MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.NewSlot,
            typeof(T), Type.EmptyTypes);
        var il = getter.GetILGenerator();
        var local = il.DeclareLocal(typeof(T));
        il.Emit(OpCodes.Ldloca_S, local);
        il.Emit(OpCodes.Initobj, typeof(T));
        il.Emit(OpCodes.Ldloc_0);
        il.Emit(OpCodes.Ret);
        type.DefineProperty(name, PropertyAttributes.None, typeof(T), null).SetGetMethod(getter);
        type.DefineMethodOverride(getter, typeof(IDomainEvent).GetProperty(name)!.GetMethod!);
    }

    /// <summary>Throws from SavingChanges once, after the outbox interceptor has already run.</summary>
    private sealed class FailOnceInterceptor : SaveChangesInterceptor
    {
        public bool Failed { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Failed) return ValueTask.FromResult(result);
            Failed = true;
            throw new InvalidOperationException("Transient failure before the database was reached.");
        }
    }
}

/// <summary>An id type with IEquatable but no == operator, so EfRepository must fall back to Equals.</summary>
public readonly struct Sku(int value) : IEquatable<Sku>
{
    public int Value { get; } = value;

    public bool Equals(Sku other) => Value == other.Value;

    public override bool Equals(object? obj) => obj is Sku other && Equals(other);

    public override int GetHashCode() => Value;
}

public sealed class Article(Sku id, string name) : AggregateRoot<Sku>(id)
{
    public string Name { get; private set; } = name;
}

public sealed class ArticleRepository(ArticleDbContext context)
    : EfRepository<ArticleDbContext, Article, Sku>(context);

public sealed class ArticleDbContext(DbContextOptions<ArticleDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Article>(b =>
        {
            b.ToTable("article");
            b.Property(a => a.Id).HasConversion(id => id.Value, v => new Sku(v)).ValueGeneratedNever();
        });
        modelBuilder.ApplyAggregateConventions();
    }
}
