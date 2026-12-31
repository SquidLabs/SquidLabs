using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Readers;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.DependencyInjection;

public static class EventStoreExtensions
{
    /// <summary>
    ///     Registers an event store on <typeparamref name="TDatabase" />. Applications call the shorter
    ///     <c>AddEventStore</c> of their database's package instead, which is only there for Postgres today.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="declare">Declares every event type that is saved to this store.</param>
    /// <param name="serviceKey">
    ///     Optional key for <see cref="IEventStore" />. With several stores in one host, give each a key and inject it with
    ///     <c>[FromKeyedServices(key)] IEventStore</c>.
    /// </param>
    public static IServiceCollection AddEventStore<TContext, TDatabase>(this IServiceCollection services,
        Action<EventDeclarations> declare, object? serviceKey = null)
        where TContext : DbContext where TDatabase : class, IEventStoreDatabase
    {
        ArgumentNullException.ThrowIfNull(declare);
        if (services.Any(d => d.ServiceType == typeof(EventStoreStartup<TContext>)))
            throw new InvalidOperationException($"{typeof(TContext).Name} already has an event store.");
        if (services.Any(d => d.ServiceType == typeof(IEventStore) && Equals(d.ServiceKey, serviceKey)))
            throw new InvalidOperationException(
                "Another event store is registered with the same key. Pass a different serviceKey for each.");

        var declarations = new EventDeclarations();
        declare(declarations);

        // The stores share one serializer, which knows each name once.
        foreach (var other in services.Select(d => d.IsKeyedService ? null : d.ImplementationInstance)
                     .OfType<EventDeclarations>())
            other.EnsureNoClash(declarations);
        services.AddSingleton(declarations);
        services.AddKeyedSingleton<EventDeclarations>(typeof(TContext), declarations);

        // By context: stores in one host can be on different databases.
        services.AddKeyedSingleton<IEventStoreDatabase, TDatabase>(typeof(TContext));
        services.TryAddSingleton(sp => new EventStoreInterceptor(Serializer(sp), sp));
        services.AddSingleton(sp => new EventStoreStartup<TContext>(sp.GetRequiredService<IServiceScopeFactory>(),
            declarations, sp.GetServices<EventReader<TContext>>(),
            sp.GetServices<EventHandlerRegistration>(), Serializer(sp), Database<TContext>(sp),
            // Only registered with AddEventReader.
            sp.GetService<IOptionsMonitor<EventReaderOptions>>()?.Get(EventReaderService<TContext>.OptionsName)));
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<EventStoreStartup<TContext>>());
        services.AddKeyedScoped<IEventStore>(serviceKey, (sp, _) =>
            new EventStore<TContext>(sp.GetRequiredService<TContext>(), Serializer(sp), declarations));
        return services;
    }

    /// <summary>
    ///     Adds a reader to <typeparamref name="TContext" />'s event store. It gets each event of the types it handles
    ///     once, in order, in the same transaction as its own database work. It needs tables of its own: see the scripts in
    ///     your database's package.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">A fixed name: the bookmark is stored under it.</param>
    /// <param name="start">Where to start if the database doesn't know this reader yet.</param>
    /// <param name="configure">Adds the handlers. They use <typeparamref name="TContext" /> for their work.</param>
    /// <param name="version">
    ///     Raise it when the reader starts or stops handling an event type, or the application doesn't start. From the
    ///     moment a copy with a newer version starts, copies with an older one get no more events for this reader.
    /// </param>
    public static IServiceCollection AddEventReader<TContext>(this IServiceCollection services, string name,
        EventReaderStart start, Action<EventReaderBuilder> configure, int version = 1) where TContext : DbContext
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        ArgumentOutOfRangeException.ThrowIfLessThan(version, 1);
        if (services.Any(d => !d.IsKeyedService && d.ImplementationInstance is EventReader<TContext> r && r.Name == name))
            throw new InvalidOperationException($"{typeof(TContext).Name} already has an event reader '{name}'.");

        var builder = new EventReaderBuilder(services);
        configure(builder);
        if (builder.Handlers.Count == 0)
            throw new InvalidOperationException($"Event reader '{name}' has no handlers.");
        services.AddSingleton(new EventReader<TContext>(name, version, start, builder.Handlers, builder.KeysAtOnce));

        services.AddLogging();
        services.AddOptions();
        services.TryAddSingleton(sp =>
        {
            // It registers the readers in the database when the application starts.
            if (sp.GetService<EventStoreStartup<TContext>>() is null)
                throw new InvalidOperationException(
                    $"{typeof(TContext).Name} has event readers but no event store. Call AddEventStore<{typeof(TContext).Name}>().");
            return new EventReaderProcessor<TContext>(sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetServices<EventReader<TContext>>(), Serializer(sp), Database<TContext>(sp),
                sp.GetRequiredService<IOptionsMonitor<EventReaderOptions>>()
                    .Get(EventReaderService<TContext>.OptionsName),
                sp.GetRequiredService<ILogger<EventReaderProcessor<TContext>>>());
        });
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, EventReaderService<TContext>>());
        return services;
    }

    /// <summary>Changes the settings of <typeparamref name="TContext" />'s event readers.</summary>
    public static IServiceCollection ConfigureEventReaders<TContext>(this IServiceCollection services,
        Action<EventReaderOptions> configure) where TContext : DbContext =>
        services.Configure(EventReaderService<TContext>.OptionsName, configure);

    /// <summary>
    ///     Runs <typeparamref name="TStep" /> for every event of <typeparamref name="TContext" />'s readers, before the
    ///     handlers and their DbContext are created. Several steps run in the order they were added.
    /// </summary>
    public static IServiceCollection AddEventReaderStep<TContext, TStep>(this IServiceCollection services)
        where TContext : DbContext where TStep : class, IEventReaderStep =>
        services.AddKeyedScoped<IEventReaderStep, TStep>(typeof(TContext));

    /// <summary>Adds the event store interceptor to a DbContext's options, so raised events go to its event store.</summary>
    public static DbContextOptionsBuilder UseEventStore(this DbContextOptionsBuilder options,
        IServiceProvider serviceProvider) =>
        options.AddInterceptors(serviceProvider.GetRequiredService<EventStoreInterceptor>());

    private static IEventStoreDatabase Database<TContext>(IServiceProvider services) =>
        services.GetRequiredKeyedService<IEventStoreDatabase>(typeof(TContext));

    // Not registered: a later AddTentaclesOutbox must still be able to add its own, which knows the outbox's events.
    private static IEventSerializer Serializer(IServiceProvider services)
    {
        var serializer = services.GetService<IEventSerializer>() ?? new JsonEventSerializer([]);
        // Readers have to find an event's type by its name.
        if (serializer is JsonEventSerializer json)
            foreach (var type in services.GetServices<EventDeclarations>().SelectMany(d => d.Types))
                json.Register(type);
        return serializer;
    }
}
