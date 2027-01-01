using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

/// <summary>
///     A fresh database, set up the way a careful application would: one role that isn't a superuser runs the
///     migrations and owns the tables, and the application logs in as another role that can only add events.
/// </summary>
public sealed class EventStoreFixture : IAsyncDisposable
{
    private readonly string _admin;
    private readonly string _name = $"eventstore_{Guid.NewGuid():N}";

    internal static string Server { get; } = Environment.GetEnvironmentVariable("TENTACLES_TEST_POSTGRES") ??
                                      "Host=localhost;Port=5432;Username=postgres;Password=postgres";

    /// <summary>
    ///     The collection of the test classes with a storm test. They take turns, because together they need more
    ///     connections than Postgres allows by default.
    /// </summary>
    public const string Storms = "Event store storms";

    private readonly List<ServiceProvider> _copies = [];

    private EventStoreFixture() => _admin = $"{Server};Database={_name}";

    /// <summary>The partition key of events that are saved from now on.</summary>
    public Func<IDomainEvent, string?> KeyOf { get; set; } = _ => null;

    public ServiceProvider Services { get; private set; } = null!;
    public string App { get; private set; } = null!;
    public string Owner => $"{_admin};Options=-c role={OwnerRole}";
    private string OwnerRole => $"{_name}_owner";
    private string AppRole => $"{_name}_app";

    public static async Task<EventStoreFixture> CreateAsync(bool declare = true)
    {
        var f = new EventStoreFixture();
        await f.CreateDatabaseAsync();

        f.Services = await f.StartCopyAsync(declare: declare);
        return f;
    }

    /// <summary>
    ///     Another running copy of the application, with its own services. <paramref name="configure" /> runs first and
    ///     can register SalesDbContext in its own way.
    /// </summary>
    public async Task<ServiceProvider> StartCopyAsync(Action<IServiceCollection>? configure = null,
        bool declare = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        configure?.Invoke(services);
        // A second AddDbContext would add its options to those of the first.
        if (services.All(d => d.ServiceType != typeof(SalesDbContext)))
            services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(App).UseEventStore(sp));
        services.AddDbContext<ReturnsDbContext>((sp, o) => o.UseNpgsql(App).UseEventStore(sp));
        services.AddEventStore<SalesDbContext>(e => e.Add<OrderChanged>().Add<OrderNoted>()
            .PartitionBy(domainEvent => KeyOf(domainEvent)));
        services.AddEventStore<ReturnsDbContext>(e => e.Add<OrderChanged>(), "returns");
        var copy = services.BuildServiceProvider(new ServiceProviderOptions
            { ValidateScopes = true, ValidateOnBuild = true });
        _copies.Add(copy);
        if (!declare) return copy;

        await copy.GetRequiredService<EventStoreStartup<SalesDbContext>>().DeclareAsync();
        await copy.GetRequiredService<EventStoreStartup<ReturnsDbContext>>().DeclareAsync();
        return copy;
    }

    private async Task CreateDatabaseAsync()
    {
        await ExecuteAsync($"create role {OwnerRole}", Server);
        await ExecuteAsync($"create role {AppRole} login password 'app'", Server);
        await ExecuteAsync($"create database {_name} owner {OwnerRole}", Server);

        var owner = Owner;
        await using (var sales = new SalesDbContext(Options<SalesDbContext>(owner)))
            await sales.Database.MigrateAsync();
        await using (var returns = new ReturnsDbContext(Options<ReturnsDbContext>(owner)))
            await returns.Database.MigrateAsync();

        foreach (var schema in new[] { "sales", "\"Return's {1} \"\"log\"\"\"" })
            await ExecuteAsync($"""
                grant usage on schema {schema} to {AppRole};
                grant select, insert, update on {schema}.orders to {AppRole};
                grant insert on {schema}.event_store to {AppRole};
                grant execute on function {schema}.event_declare(text[]) to {AppRole};
                grant execute on function {schema}.event_advance() to {AppRole};
                grant execute on function {schema}.event_register(text, integer, boolean, text[]) to {AppRole};
                grant execute on function {schema}.event_take(text, integer) to {AppRole};
                grant execute on function {schema}.event_done(text, integer, bigint, bigint, text, text, integer, boolean, text) to {AppRole};
                grant execute on function {schema}.event_failed(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, integer, text) to {AppRole};
                grant execute on function {schema}.event_interrupted(text, integer, bigint, bigint, text, text, integer, integer, text, interval[], integer, integer, text, interval[]) to {AppRole};
                grant execute on function {schema}.event_resend(text, text, text) to {AppRole};
                grant execute on function {schema}.event_resume(text, text) to {AppRole};
                grant execute on function {schema}.event_set_aside(text, text, text, text, text) to {AppRole};
                grant execute on function {schema}.event_status() to {AppRole};
                grant execute on function {schema}.event_key_status(text) to {AppRole};
                grant execute on function {schema}.event_set_version(text, integer) to {AppRole};
                grant execute on function {schema}.event_copy_seen(uuid, text[], integer[]) to {AppRole};
                grant execute on function {schema}.event_copy_gone(uuid) to {AppRole};
                """, owner);

        App = new NpgsqlConnectionStringBuilder(_admin) { Username = AppRole, Password = "app", MaxPoolSize = 20 }.ConnectionString;
    }

    private static DbContextOptions<T> Options<T>(string connection) where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseNpgsql(connection)
            // The migrations here are written by hand, without a model snapshot.
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)).Options;

    /// <summary>Runs <paramref name="work" /> in its own scope, like one request.</summary>
    public async Task InScopeAsync(Func<SalesDbContext, IEventStore, Task> work)
    {
        await using var scope = Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<SalesDbContext>(),
            scope.ServiceProvider.GetRequiredService<IEventStore>());
    }

    /// <summary>The stored events in overall order, read as the superuser.</summary>
    public async Task<List<Stored>> StoredAsync(string schema = "sales")
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"""
             select position, record_type, record_id, order_number, type, (payload::jsonb ->> 'n')::int
             from {schema}.event_store order by position
             """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var store = new List<Stored>();
        while (await reader.ReadAsync())
            store.Add(new Stored(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetString(4), reader.GetInt32(5)));
        return store;
    }

    public async Task<object?> ExecuteAsync(string sql, string? connectionString = null)
    {
        await using var connection = new NpgsqlConnection(connectionString ?? _admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var copy in _copies) await copy.DisposeAsync();
        await ExecuteAsync($"drop database {_name} with (force)", Server);
        await ExecuteAsync($"drop role {OwnerRole}; drop role {AppRole}", Server);
    }
}

public sealed record Stored(long Position, string RecordType, string RecordId, int OrderNumber, string Type, int N);
