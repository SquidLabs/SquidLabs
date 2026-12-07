using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SquidLabs.Tentacles.Application.CQRS;
using SquidLabs.Tentacles.Application.CQRS.DependencyInjection;
using SquidLabs.Tentacles.Application.Messaging;

namespace SquidLabs.Tentacles.Application.DependencyInjection;

public static class ServiceCollectionExtensions
{
    private static readonly Type[] HandlerInterfaces =
    [
        typeof(ICommandHandler<>),
        typeof(ICommandHandler<,>),
        typeof(IQueryHandler<,>),
        typeof(IRequestHandler<>)
    ];

    /// <summary>
    ///     Registers every concrete command, query and request handler in the given assemblies as a scoped service under
    ///     each handler interface it implements. A module calls this once with its own assembly.
    /// </summary>
    public static IServiceCollection AddHandlersFromAssemblies(this IServiceCollection services,
        params Assembly[] assemblies)
    {
        ArgumentNullException.ThrowIfNull(assemblies);

        foreach (var type in assemblies.SelectMany(GetLoadableTypes))
        {
            if (type is not { IsClass: true, IsAbstract: false } || type.ContainsGenericParameters) continue;

            foreach (var service in type.GetInterfaces())
            {
                if (!service.IsGenericType) continue;
                if (!HandlerInterfaces.Contains(service.GetGenericTypeDefinition())) continue;
                services.TryAddEnumerable(ServiceDescriptor.Scoped(service, type));
            }
        }

        return services;
    }

    /// <summary>Registers the handlers in the assembly that contains <typeparamref name="TMarker" />.</summary>
    public static IServiceCollection AddHandlersFromAssemblyContaining<TMarker>(this IServiceCollection services)
    {
        return services.AddHandlersFromAssemblies(typeof(TMarker).Assembly);
    }

    /// <summary>
    ///     Registers the in-process mediator: <see cref="IRequestClient{TRequest}" /> for every request type,
    ///     backed by <see cref="InjectionRequestClient{TRequest}" />. Register handlers with
    ///     <see cref="AddHandlersFromAssemblies" /> and pipeline steps with <see cref="AddRequestPipeline" />.
    /// </summary>
    public static IServiceCollection AddRequestClient(this IServiceCollection services)
    {
        services.AddLogging();
        services.TryAddScoped(typeof(IRequestClient<>), typeof(InjectionRequestClient<>));
        return services;
    }

    /// <summary>
    ///     Adds a pipeline step. Pass an open generic (<c>typeof(LoggingPipeline&lt;&gt;)</c>) to run it for every
    ///     request, or a closed type to run it for one request type. Steps run in the order they are added.
    /// </summary>
    public static IServiceCollection AddRequestPipeline(this IServiceCollection services, Type pipelineType)
    {
        ArgumentNullException.ThrowIfNull(pipelineType);
        if (pipelineType.IsGenericTypeDefinition)
        {
            services.AddScoped(typeof(IRequestPipeline<>), pipelineType);
            return services;
        }

        var implemented = pipelineType.GetInterfaces()
            .Where(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestPipeline<>))
            .ToList();
        if (implemented.Count == 0)
            throw new ArgumentException($"'{pipelineType.Name}' does not implement IRequestPipeline<>.",
                nameof(pipelineType));
        foreach (var service in implemented) services.AddScoped(service, pipelineType);
        return services;
    }

    private static IEnumerable<Type> GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            return e.Types.Where(t => t is not null)!;
        }
    }
}
