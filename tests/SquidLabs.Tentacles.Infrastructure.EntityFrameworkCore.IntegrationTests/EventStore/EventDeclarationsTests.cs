using System.Reflection;
using System.Reflection.Emit;
using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.EventStore;
using SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.Events;
using Xunit;

namespace SquidLabs.Tentacles.Infrastructure.EntityFrameworkCore.IntegrationTests.EventStore;

public sealed class EventDeclarationsTests
{
    [Fact]
    public void The_general_package_does_not_depend_on_a_database()
    {
        var references = typeof(EventDeclarations).Assembly.GetReferencedAssemblies().Select(a => a.Name!);
        Assert.DoesNotContain(references, n => n.Contains("Npgsql", StringComparison.OrdinalIgnoreCase));
    }

    private abstract record Base : DomainEvent;

    public abstract class PlainEvent : IDomainEvent
    {
        public Guid EventId => Guid.Empty;
        public DateTimeOffset OccurredAt => default;
    }

    [Fact]
    public void Every_event_that_is_not_declared_is_listed()
    {
        var declarations = new EventDeclarations().Add<OrderChanged>();

        var missing = declarations.FindUndeclared(typeof(OrderChanged).Assembly);

        Assert.Contains(typeof(NeverDeclared), missing);
        // It has no [EventName] either, and is still found.
        Assert.Contains(typeof(MaterialPriceChanged), missing);
        Assert.DoesNotContain(typeof(OrderChanged), missing);
        Assert.DoesNotContain(typeof(Base), missing);
        // Integration events don't go to the event store.
        Assert.DoesNotContain(typeof(MaterialPriceChangedV1), missing);

        Assert.DoesNotContain(typeof(NeverDeclared),
            declarations.Add<NeverDeclared>().FindUndeclared(typeof(OrderChanged).Assembly));
    }

    [Fact]
    public void An_event_without_a_fixed_name_is_rejected()
    {
        var error = Assert.Throws<ArgumentException>(() => new EventDeclarations().Add<MaterialPriceChanged>());
        Assert.Contains("needs an [EventName]", error.Message);
        Assert.Throws<ArgumentException>(() => new EventDeclarations().AddFrom(typeof(MaterialPriceChanged).Assembly));
    }

    [Fact]
    public void Two_events_cannot_share_a_name()
    {
        var declarations = new EventDeclarations().Add<OrderChanged>().Add<OrderChanged>();

        Assert.Throws<ArgumentException>(() => declarations.Add(ClashWithOrderChanged()));
        Assert.Single(declarations.Types);
    }

    /// <summary>An event type with the same name as <see cref="OrderChanged" />.</summary>
    internal static Type ClashWithOrderChanged()
    {
        // Built at run time: a real class would clash in the other tests that scan this assembly.
        var type = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("Clash"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("Clash").DefineType("Clash", TypeAttributes.Public, typeof(PlainEvent));
        type.SetCustomAttribute(new CustomAttributeBuilder(typeof(EventNameAttribute).GetConstructor([typeof(string)])!,
            ["sales.order-changed.v1"]));
        return type.CreateType();
    }

    [Fact]
    public void Only_concrete_events_can_be_declared()
    {
        Assert.Throws<ArgumentException>(() => new EventDeclarations().Add(typeof(Base)));
        Assert.Throws<ArgumentException>(() => new EventDeclarations().Add(typeof(string)));
    }
}
