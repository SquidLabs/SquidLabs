using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.DependencyInjection;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Tests;

/// <summary>One in-memory SQLite database per test, shared by every scope so concurrent edits can be simulated.</summary>
public sealed class Fixture : IDisposable
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");

    public Fixture()
    {
        _connection.Open();

        var services = new ServiceCollection();
        services.AddTentaclesOutbox(typeof(Fixture).Assembly);
        services.AddDbContext<TestDbContext>((sp, o) => o.UseSqlite(_connection).UseTentacles(sp));
        services.AddUnitOfWork<TestDbContext>();
        services.AddScoped<IRepository<Style, Guid>, StyleRepository>();
        services.AddHandlersFromAssemblyContaining<Fixture>();
        Services = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });

        using var scope = Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<TestDbContext>().Database.EnsureCreated();
    }

    public ServiceProvider Services { get; }

    public void Dispose()
    {
        Services.Dispose();
        _connection.Dispose();
    }
}
