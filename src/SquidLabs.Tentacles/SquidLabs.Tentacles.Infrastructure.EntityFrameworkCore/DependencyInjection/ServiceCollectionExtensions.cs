using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Application.Persistence;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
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
        services.TryAddSingleton<IEventSerializer>(_ => new JsonEventSerializer(eventAssemblies));
        services.TryAddSingleton<OutboxSignal>();
        services.TryAddSingleton<DomainEventOutboxInterceptor>();
        return services;
    }

    /// <summary>
    ///     Registers <see cref="IEventPublisher" />, which adds integration events to <typeparamref name="TContext" />'s
    ///     outbox so they commit with the next save of that context.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="serviceKey">
    ///     Optional key. With several modules in one host, give each module's publisher a key and inject it with
    ///     <c>[FromKeyedServices(key)] IEventPublisher</c>, so each module writes to its own outbox.
    /// </param>
    public static IServiceCollection AddEventPublisher<TContext>(this IServiceCollection services,
        object? serviceKey = null) where TContext : DbContext
    {
        if (serviceKey is null)
            services.TryAddScoped<IEventPublisher, OutboxEventPublisher<TContext>>();
        else
            services.TryAddKeyedScoped<IEventPublisher, OutboxEventPublisher<TContext>>(serviceKey);
        return services;
    }

    /// <summary>Registers one handler, with duplicate protection through <typeparamref name="TContext" />'s inbox.</summary>
    public static IServiceCollection AddEventHandler<THandler, TContext>(this IServiceCollection services)
        where THandler : class where TContext : DbContext
    {
        return AddEventHandler(services, typeof(THandler), typeof(TContext));
    }

    /// <summary>Registers one handler without an inbox. It must be safe to run twice for the same event.</summary>
    public static IServiceCollection AddEventHandlerWithoutInbox<THandler>(this IServiceCollection services)
        where THandler : class
    {
        return AddEventHandler(services, typeof(THandler), null);
    }

    /// <summary>
    ///     Registers every <see cref="IEventHandler{TEvent}" /> in the assemblies, with duplicate protection
    ///     through <typeparamref name="TContext" />'s inbox (map it with <c>modelBuilder.AddInbox()</c>). The
    ///     dispatcher records each delivery and commits <typeparamref name="TContext" /> after the handler, so a
    ///     handler's changes to that context and its inbox record commit together. A module calls this with its
    ///     own DbContext and assembly.
    /// </summary>
    public static IServiceCollection AddEventHandlers<TContext>(this IServiceCollection services,
        params Assembly[] assemblies) where TContext : DbContext
    {
        return AddEventHandlers(services, typeof(TContext), assemblies);
    }

    /// <summary>
    ///     Registers every <see cref="IEventHandler{TEvent}" /> in the assemblies without an inbox. Delivery is
    ///     at least once, so these handlers must be safe to run twice for the same event.
    /// </summary>
    public static IServiceCollection AddEventHandlersWithoutInbox(this IServiceCollection services,
        params Assembly[] assemblies)
    {
        return AddEventHandlers(services, null, assemblies);
    }

    /// <summary>
    ///     Runs a background <see cref="OutboxDispatcher{TContext}" /> that delivers <typeparamref name="TContext" />'s
    ///     outbox to the registered handlers. Call once per DbContext that has an outbox.
    /// </summary>
    public static IServiceCollection AddOutboxDispatcher<TContext>(this IServiceCollection services,
        Action<OutboxDispatcherOptions>? configure = null) where TContext : DbContext
    {
        services.AddLogging();
        services.AddOptions<OutboxDispatcherOptions>(OutboxProcessor<TContext>.OptionsName)
            .Configure(o => configure?.Invoke(o));
        services.TryAddSingleton<OutboxSignal>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<OutboxProcessor<TContext>>();
        services.AddHostedService<OutboxDispatcher<TContext>>();
        return services;
    }

    private static IServiceCollection AddEventHandlers(IServiceCollection services, Type? contextType,
        Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);
        foreach (var type in assemblies.SelectMany(a => a.GetTypes()))
        {
            if (type is not { IsClass: true, IsAbstract: false } || type.ContainsGenericParameters) continue;
            if (HandledEvents(type).Count > 0) AddEventHandler(services, type, contextType);
        }

        return services;
    }

    private static IServiceCollection AddEventHandler(IServiceCollection services, Type handlerType,
        Type? contextType)
    {
        var events = HandledEvents(handlerType);
        if (events.Count == 0)
            throw new ArgumentException($"'{handlerType.Name}' does not implement IEventHandler<T>.",
                nameof(handlerType));

        services.TryAddScoped(handlerType);
        foreach (var eventType in events)
            services.AddSingleton(new EventHandlerRegistration(handlerType, eventType, contextType));
        return services;
    }

    private static List<Type> HandledEvents(Type type) => type.GetInterfaces()
        .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEventHandler<>))
        .Select(i => i.GetGenericArguments()[0])
        .ToList();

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
