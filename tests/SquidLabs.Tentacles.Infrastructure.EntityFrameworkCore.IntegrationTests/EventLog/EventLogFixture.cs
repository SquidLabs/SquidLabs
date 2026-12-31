using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventLog;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventLog;

/// <summary>
///     A fresh database, set up the way a careful application would: one role that isn't a superuser runs the
///     migrations and owns the tables, and the application logs in as another role that can only add events.
/// </summary>
public sealed class EventLogFixture : IAsyncDisposable
{
    private readonly string _admin;
    private readonly string _name = $"eventlog_{Guid.NewGuid():N}";
    private readonly string _server = Environment.GetEnvironmentVariable("TENTACLES_TEST_POSTGRES") ??
                                      "Host=localhost;Port=5432;Username=postgres;Password=postgres";

    private EventLogFixture() => _admin = $"{_server};Database={_name}";

    public ServiceProvider Services { get; private set; } = null!;
    public string App { get; private set; } = null!;
    private string OwnerRole => $"{_name}_owner";
    private string AppRole => $"{_name}_app";

    public static async Task<EventLogFixture> CreateAsync(bool declare = true)
    {
        var f = new EventLogFixture();
        await f.CreateDatabaseAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SalesDbContext>((sp, o) => o.UseNpgsql(f.App).UseEventLog(sp));
        services.AddDbContext<ReturnsDbContext>((sp, o) => o.UseNpgsql(f.App).UseEventLog(sp));
        services.AddEventLog<SalesDbContext>(e => e.Add<OrderChanged>());
        services.AddEventLog<ReturnsDbContext>(e => e.Add<OrderChanged>(), "returns");
        f.Services = services.BuildServiceProvider(new ServiceProviderOptions
            { ValidateScopes = true, ValidateOnBuild = true });
        if (!declare) return f;

        await f.Services.GetRequiredService<EventLogStartup<SalesDbContext>>().DeclareAsync();
        await f.Services.GetRequiredService<EventLogStartup<ReturnsDbContext>>().DeclareAsync();
        return f;
    }

    private async Task CreateDatabaseAsync()
    {
        await ExecuteAsync($"create role {OwnerRole}", _server);
        await ExecuteAsync($"create role {AppRole} login password 'app'", _server);
        await ExecuteAsync($"create database {_name} owner {OwnerRole}", _server);

        var owner = $"{_admin};Options=-c role={OwnerRole}";
        await using (var sales = new SalesDbContext(Options<SalesDbContext>(owner)))
            await sales.Database.MigrateAsync();
        await using (var returns = new ReturnsDbContext(Options<ReturnsDbContext>(owner)))
            await returns.Database.MigrateAsync();

        foreach (var schema in new[] { "sales", "\"Return's {1} \"\"log\"\"\"" })
            await ExecuteAsync($"""
                grant usage on schema {schema} to {AppRole};
                grant select, insert, update on {schema}.orders to {AppRole};
                grant insert on {schema}.event_log to {AppRole};
                grant execute on function {schema}.event_declare(text[]) to {AppRole};
                """, owner);

        App = new NpgsqlConnectionStringBuilder(_admin) { Username = AppRole, Password = "app" }.ConnectionString;
    }

    private static DbContextOptions<T> Options<T>(string connection) where T : DbContext =>
        new DbContextOptionsBuilder<T>().UseNpgsql(connection)
            // The migrations here are written by hand, without a model snapshot.
            .ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning)).Options;

    /// <summary>Runs <paramref name="work" /> in its own scope, like one request.</summary>
    public async Task InScopeAsync(Func<SalesDbContext, IEventLog, Task> work)
    {
        await using var scope = Services.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<SalesDbContext>(),
            scope.ServiceProvider.GetRequiredService<IEventLog>());
    }

    /// <summary>The stored events in overall order, read as the superuser.</summary>
    public async Task<List<Stored>> LogAsync(string schema = "sales")
    {
        await using var connection = new NpgsqlConnection(_admin);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            $"""
             select position, record_type, record_id, order_number, type, (payload::jsonb ->> 'n')::int
             from {schema}.event_log order by position
             """, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var log = new List<Stored>();
        while (await reader.ReadAsync())
            log.Add(new Stored(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3),
                reader.GetString(4), reader.GetInt32(5)));
        return log;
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
        await Services.DisposeAsync();
        await ExecuteAsync($"drop database {_name} with (force)", _server);
        await ExecuteAsync($"drop role {OwnerRole}; drop role {AppRole}", _server);
    }
}

public sealed record Stored(long Position, string RecordType, string RecordId, int OrderNumber, string Type, int N);
