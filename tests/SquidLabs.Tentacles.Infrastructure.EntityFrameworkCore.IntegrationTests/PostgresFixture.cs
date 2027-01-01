using Xunit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests;

/// <summary>
///     Creates a throwaway database on the Postgres in <c>TENTACLES_TEST_POSTGRES</c> (default: the one in
///     docker-compose.yml) and drops it afterwards.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string DefaultConnection = "Host=localhost;Port=5432;Username=postgres;Password=postgres";

    public ServiceProvider Services { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        var server = Environment.GetEnvironmentVariable("TENTACLES_TEST_POSTGRES") ?? DefaultConnection;
        var connection = $"{server};Database=tentacles_test_{Guid.NewGuid():N}";

        var services = new ServiceCollection();
        services.AddTentaclesOutbox(typeof(PostgresFixture).Assembly);
        services.AddDbContext<SampleDbContext>((sp, o) => o.UseNpgsql(connection).UseTentacles(sp));
        services.AddUnitOfWork<SampleDbContext>();
        services.AddScoped<ISearchRepository<Style, Guid>, StyleRepository>();
        Services = services.BuildServiceProvider();

        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        using (var scope = Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<SampleDbContext>().Database.EnsureDeletedAsync();
        }

        await Services.DisposeAsync();
    }
}
