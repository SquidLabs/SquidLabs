using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.CQRS;
using SquidLabs.Tentacles.Application.DependencyInjection;
using SquidLabs.Tentacles.Application.Messaging;
using Xunit;

namespace SquidLabs.Tentacles.Application.Tests;

public sealed record ArchiveStyle(Guid Id) : ICommand;

public sealed record CopyStyle(Guid Id) : ICommand<Guid>;

public sealed record CountStyles : IQuery<int>;

/// <summary>One class that handles a command, a command with a result and a query.</summary>
public sealed class StyleHandlers : ICommandHandler<ArchiveStyle>, ICommandHandler<CopyStyle, Guid>,
    IQueryHandler<CountStyles, int>, IEquatable<StyleHandlers>
{
    public Task HandleAsync(ArchiveStyle command, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<Guid> HandleAsync(CopyStyle command, CancellationToken cancellationToken = default) =>
        Task.FromResult(Guid.Empty);

    public Task<int> HandleAsync(CountStyles query, CancellationToken cancellationToken = default) =>
        Task.FromResult(3);

    public bool Equals(StyleHandlers? other) => ReferenceEquals(this, other);

    public override bool Equals(object? obj) => Equals(obj as StyleHandlers);

    public override int GetHashCode() => 0;
}

/// <summary>Must be skipped: cannot be constructed.</summary>
public abstract class AbstractArchiveHandler : ICommandHandler<ArchiveStyle>
{
    public abstract Task HandleAsync(ArchiveStyle command, CancellationToken cancellationToken = default);
}

/// <summary>Must be skipped: an open generic cannot be registered under a closed interface.</summary>
public sealed class GenericQueryHandler<T> : IQueryHandler<CountStyles, int>
{
    public Task<int> HandleAsync(CountStyles query, CancellationToken cancellationToken = default) =>
        Task.FromResult(typeof(T).Name.Length);
}

public class HandlerRegistrationTests
{
    private static ServiceDescriptor[] HandlerDescriptors(IServiceCollection services) =>
        services.Where(d => d.ServiceType.IsGenericType &&
                            d.ServiceType.Namespace == typeof(ICommand).Namespace).ToArray();

    [Fact]
    public void A_class_is_registered_under_every_handler_interface_it_implements()
    {
        var services = new ServiceCollection().AddHandlersFromAssemblyContaining<HandlerRegistrationTests>();

        var descriptors = HandlerDescriptors(services);
        Assert.Equal(3, descriptors.Length);
        Assert.All(descriptors, d =>
        {
            Assert.Equal(typeof(StyleHandlers), d.ImplementationType);
            Assert.Equal(ServiceLifetime.Scoped, d.Lifetime);
        });
        Assert.Equal(
            new[] { typeof(ICommandHandler<ArchiveStyle>), typeof(ICommandHandler<CopyStyle, Guid>), typeof(IQueryHandler<CountStyles, int>) }
                .OrderBy(t => t.FullName),
            descriptors.Select(d => d.ServiceType).OrderBy(t => t.FullName));
    }

    [Fact]
    public void Non_handler_interfaces_are_not_registered()
    {
        var services = new ServiceCollection().AddHandlersFromAssemblyContaining<HandlerRegistrationTests>();

        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IEquatable<StyleHandlers>));
        // Nothing but handler interfaces comes out of the scan.
        Type[] handlerInterfaces =
        [
            typeof(ICommandHandler<>), typeof(ICommandHandler<,>), typeof(IQueryHandler<,>), typeof(IRequestHandler<>)
        ];
        Assert.All(services, d => Assert.Contains(d.ServiceType.GetGenericTypeDefinition(), handlerInterfaces));
    }

    [Fact]
    public async Task Registered_handlers_resolve_and_run()
    {
        await using var provider = new ServiceCollection()
            .AddHandlersFromAssemblyContaining<HandlerRegistrationTests>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();

        var count = await scope.ServiceProvider.GetRequiredService<IQueryHandler<CountStyles, int>>()
            .HandleAsync(new CountStyles());

        Assert.Equal(3, count);
        // The abstract and open generic handlers are skipped, so there is exactly one archive handler.
        Assert.Single(scope.ServiceProvider.GetServices<ICommandHandler<ArchiveStyle>>());
    }

    [Fact]
    public void Scanning_the_same_assembly_twice_registers_each_handler_once()
    {
        var services = new ServiceCollection()
            .AddHandlersFromAssemblyContaining<HandlerRegistrationTests>()
            .AddHandlersFromAssemblies(typeof(HandlerRegistrationTests).Assembly);

        Assert.Equal(3, HandlerDescriptors(services).Length);
    }

    [Fact]
    public void Null_assemblies_are_rejected()
    {
        Assert.Throws<ArgumentNullException>(() => new ServiceCollection().AddHandlersFromAssemblies(null!));
    }
}
