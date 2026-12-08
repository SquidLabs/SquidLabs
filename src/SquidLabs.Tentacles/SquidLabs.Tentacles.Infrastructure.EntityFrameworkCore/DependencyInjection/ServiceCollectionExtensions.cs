using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Persistence;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;

public static class ServiceCollectionExtensions
{
    /// <summary>
    ///     Registers the outbox interceptor and a JSON event serializer that knows the events in
    ///     <paramref name="eventAssemblies" />. Add the interceptor to each DbContext with
    ///     <see cref="UseTentacles" />.
    /// </summary>
    public static IServiceCollection AddTentaclesOutbox(this IServiceCollection services,
        params Assembly[] eventAssemblies)
    {
        services.TryAddSingleton<IDomainEventSerializer>(_ => new JsonDomainEventSerializer(eventAssemblies));
        services.TryAddSingleton<DomainEventOutboxInterceptor>();
        return services;
    }

    /// <summary>Registers <see cref="IUnitOfWork" /> for <typeparamref name="TContext" /> as a scoped service.</summary>
    public static IServiceCollection AddUnitOfWork<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork<TContext>>();
        return services;
    }

    /// <summary>Adds the outbox interceptor to a DbContext's options.</summary>
    public static DbContextOptionsBuilder UseTentacles(this DbContextOptionsBuilder options,
        IServiceProvider serviceProvider)
    {
        return options.AddInterceptors(serviceProvider.GetRequiredService<DomainEventOutboxInterceptor>());
    }
}
