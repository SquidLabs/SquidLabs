using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SquidLabs.Tentacles.Application.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Dispatch;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Outbox;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.EventLog;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres.Readers;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.Postgres;

public static class EventLogExtensions
{
    /// <summary>
    ///     Registers the event log of <typeparamref name="TContext" />: declares its event types when the host starts,
    ///     and provides <see cref="IEventLog" />. Also call <see cref="UseEventLog" /> on the DbContext's options and
    ///     <see cref="AddEventLog(ModelBuilder, string?)" /> in its model, and run
    ///     <see cref="EventLogScripts.Create" /> in a migration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="declare">Declares every event type that is saved to this log.</param>
    /// <param name="serviceKey">
    ///     Optional key for <see cref="IEventLog" />. With several logs in one host, give each a key and inject it with
    ///     <c>[FromKeyedServices(key)] IEventLog</c>.
    /// </param>
    public static IServiceCollection AddEventLog<TContext>(this IServiceCollection services,
        Action<EventDeclarations> declare, object? serviceKey = null) where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(declare);
        if (services.Any(d => d.ServiceType == typeof(EventLogStartup<TContext>)))
            throw new InvalidOperationException($"{typeof(TContext).Name} already has an event log.");
        if (services.Any(d => d.ServiceType == typeof(IEventLog) && Equals(d.ServiceKey, serviceKey)))
            throw new InvalidOperationException(
                "Another event log is registered with the same key. Pass a different serviceKey for each.");

        var declarations = new EventDeclarations();
        declare(declarations);

        // The logs share one serializer, which knows each name once.
        foreach (var other in services.Select(d => d.IsKeyedService ? null : d.ImplementationInstance)
                     .OfType<EventDeclarations>())
            other.EnsureNoClash(declarations);
        services.AddSingleton(declarations);

        services.TryAddSingleton(sp => new EventLogInterceptor(Serializer(sp)));
        services.AddSingleton(sp => new EventLogStartup<TContext>(sp.GetRequiredService<IServiceScopeFactory>(),
            declarations, sp.GetServices<EventReader<TContext>>(),
            sp.GetServices<EventHandlerRegistration>(), Serializer(sp),
            // Only registered with AddEventReader.
            sp.GetService<IOptionsMonitor<EventReaderOptions>>()?.Get(EventReaderService<TContext>.OptionsName),
            sp.GetService<ILogger<EventLogStartup<TContext>>>()));
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<EventLogStartup<TContext>>());
        services.AddKeyedScoped<IEventLog>(serviceKey, (sp, _) =>
            new EventLog<TContext>(sp.GetRequiredService<TContext>(), Serializer(sp)));
        return services;
    }

    /// <summary>
    ///     Adds a reader to <typeparamref name="TContext" />'s event log. It gets each event of the types it handles
    ///     once, in order, in the same transaction as its own database work. Run
    ///     <see cref="EventLogScripts.CreateReaders" /> and <see cref="EventLogScripts.CreateFailures" /> in a migration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="name">A fixed name: the bookmark is stored under it.</param>
    /// <param name="start">Where to start if the database doesn't know this reader yet.</param>
    /// <param name="configure">Adds the handlers. They use <typeparamref name="TContext" /> for their work.</param>
    public static IServiceCollection AddEventReader<TContext>(this IServiceCollection services, string name,
        EventReaderStart start, Action<EventReaderBuilder> configure) where TContext : DbContext
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(configure);
        if (services.Any(d => !d.IsKeyedService && d.ImplementationInstance is EventReader<TContext> r && r.Name == name))
            throw new InvalidOperationException($"{typeof(TContext).Name} already has an event reader '{name}'.");

        var builder = new EventReaderBuilder(services);
        configure(builder);
        if (builder.Handlers.Count == 0)
            throw new InvalidOperationException($"Event reader '{name}' has no handlers.");
        services.AddSingleton(new EventReader<TContext>(name, start, builder.Handlers));

        services.AddLogging();
        services.AddOptions();
        services.TryAddSingleton(sp =>
        {
            // It registers the readers in the database when the application starts.
            if (sp.GetService<EventLogStartup<TContext>>() is null)
                throw new InvalidOperationException(
                    $"{typeof(TContext).Name} has event readers but no event log. Call AddEventLog<{typeof(TContext).Name}>().");
            return new EventReaderProcessor<TContext>(sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetServices<EventReader<TContext>>(), Serializer(sp),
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

    /// <summary>Adds the event log interceptor to a DbContext's options, so raised events go to its event log.</summary>
    public static DbContextOptionsBuilder UseEventLog(this DbContextOptionsBuilder options,
        IServiceProvider serviceProvider) =>
        options.AddInterceptors(serviceProvider.GetRequiredService<EventLogInterceptor>());

    /// <summary>
    ///     Maps <see cref="EventLogEntry" /> to the table that <see cref="EventLogScripts.Create" /> creates. The table
    ///     is left out of generated migrations.
    /// </summary>
    /// <param name="modelBuilder">The model builder.</param>
    /// <param name="schema">The log's schema. By default the model's default schema, or else <c>public</c>.</param>
    public static ModelBuilder AddEventLog(this ModelBuilder modelBuilder, string? schema = null)
    {
        modelBuilder.Entity<EventLogEntry>(b =>
        {
            b.ToTable("event_log", schema, t => t.ExcludeFromMigrations());
            // EF Core inserts in key order, and event ids increase in the order events are created.
            b.HasKey(e => e.EventId);
            b.Property(e => e.EventId).HasColumnName("event_id").ValueGeneratedNever();
            b.Property(e => e.RecordType).HasColumnName("record_type");
            b.Property(e => e.RecordId).HasColumnName("record_id");
            b.Property(e => e.Type).HasColumnName("type");
            b.Property(e => e.Payload).HasColumnName("payload");
            b.Property(e => e.OccurredAt).HasColumnName("occurred_at");
            // Not sent and not read back. "Generated on add" would use RETURNING, which needs permission to read.
            b.Property(e => e.Position).HasColumnName("position")
                .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
            b.Property(e => e.OrderNumber).HasColumnName("order_number")
                .Metadata.SetBeforeSaveBehavior(PropertySaveBehavior.Ignore);
        });
        return modelBuilder;
    }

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
