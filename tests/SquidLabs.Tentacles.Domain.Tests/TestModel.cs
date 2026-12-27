using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Domain.Results;

namespace SquidLabs.Tentacles.Domain.Tests;

public readonly record struct StyleId(Guid Value)
{
    public static StyleId New() => new(Guid.CreateVersion7());
}

public sealed record Money : ValueObject
{
    public Money(decimal amount, string currency)
    {
        if (currency.Length != 3) throw new ArgumentException("Currency must be an ISO 4217 code.", nameof(currency));
        Amount = amount;
        Currency = currency.ToUpperInvariant();
    }

    public decimal Amount { get; }
    public string Currency { get; }
}

public sealed record PriceRange(Money Low, Money High) : ValueObject;

public sealed record StyleRenamed(StyleId StyleId, string Name) : DomainEvent;

public sealed class Style : AggregateRoot<StyleId>
{
    public Style(StyleId id, string name) : base(id)
    {
        Name = name;
    }

    public string Name { get; private set; }

    public Result Rename(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Error.Validation("style.name-required", "A style needs a name.");
        if (name == Name) return Result.Success();
        Name = name;
        Raise(new StyleRenamed(Id, name));
        return Result.Success();
    }
}

public sealed class Colourway : Entity<Guid>
{
    public Colourway(Guid id) : base(id)
    {
    }

    public Colourway()
    {
    }
}
