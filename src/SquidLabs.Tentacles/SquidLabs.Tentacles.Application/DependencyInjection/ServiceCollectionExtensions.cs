using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SquidLabs.Tentacles.Application.Messaging;

namespace SquidLabs.Tentacles.Application.DependencyInjection;

public static class ServiceCollectionExtensions
{
    private static readonly Type[] HandlerInterfaces =
    [
        typeof(ICommandHandler<>),
        typeof(ICommandHandler<,>),
        typeof(IQueryHandler<,>)
    ];

    /// <summary>
    ///     Registers every concrete command and query handler in the given assemblies as a scoped service under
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
