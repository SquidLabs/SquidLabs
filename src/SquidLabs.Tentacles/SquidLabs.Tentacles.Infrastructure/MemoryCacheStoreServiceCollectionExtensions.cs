using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SquidLabs.Tentacles.Infrastructure.Abstractions;

namespace SquidLabs.Tentacles.Infrastructure;

/// <summary>
///     Dependency injection registration for <see cref="MemoryCacheStore{TIdentifier,TDataEntry}" />.
/// </summary>
public static class MemoryCacheStoreServiceCollectionExtensions
{
    /// <summary>
    ///     Registers a singleton <see cref="MemoryCacheStore{TIdentifier,TDataEntry}" /> and exposes it as
    ///     <see cref="IDataStore{TIdentifier,TDataEntry}" />. Calling this more than once for the same
    ///     <typeparamref name="TIdentifier" />/<typeparamref name="TDataEntry" /> pair keeps the first registration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional cache configuration (size limit, expiration scan frequency, etc.).</param>
    public static IServiceCollection AddMemoryCacheStore<TIdentifier, TDataEntry>(
        this IServiceCollection services,
        Action<MemoryCacheOptionsOfTDataEntry<TDataEntry>>? configure = null)
        where TIdentifier : notnull
        where TDataEntry : IDataEntry
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton(_ =>
        {
            var options = new MemoryCacheOptionsOfTDataEntry<TDataEntry>();
            configure?.Invoke(options);
            return new MemoryCacheStore<TIdentifier, TDataEntry>(options);
        });
        services.TryAddSingleton<IDataStore<TIdentifier, TDataEntry>>(sp =>
            sp.GetRequiredService<MemoryCacheStore<TIdentifier, TDataEntry>>());

        return services;
    }
}
