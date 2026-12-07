using SquidLabs.Tentacles.Domain.Events;
using SquidLabs.Tentacles.Domain.Objects;
using SquidLabs.Tentacles.Domain.Results;
using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests;

/// <summary>Edge cases of the domain base types that the main tests do not reach.</summary>
public class DomainEdgeCaseTests
{
    [Fact]
    public void Entities_of_different_types_with_the_same_id_are_not_equal()
    {
        var id = Guid.CreateVersion7();
        Entity<Guid> colourway = new Colourway(id);
        Entity<Guid> trim = new Trim(id);

        Assert.False(colourway.Equals(trim));
        Assert.False(colourway == trim);
        Assert.True(colourway != trim);
    }

    [Fact]
    public void Inequality_operator_and_null_comparisons_follow_equality()
    {
        var id = Guid.CreateVersion7();
        Colourway? none = null;

        Assert.False(new Colourway(id) != new Colourway(id));
        Assert.True(new Colourway(id) != new Colourway(Guid.CreateVersion7()));
        Assert.False(new Colourway(id) == none);
        Assert.False(none == new Colourway(id));
        Assert.True(none == null);
        Assert.False(new Colourway(id).Equals((object?)null));
    }

    [Fact]
    public void An_entity_whose_id_is_the_default_value_is_transient()
    {
        // Guid.Empty is the default, so these have no identity yet and must not be equal.
        Assert.NotEqual(new Colourway(Guid.Empty), new Colourway(Guid.Empty));
    }

    [Fact]
    public void Transient_entities_do_not_share_one_hash_code()
    {
        // Without the reference-hash fallback every transient entity would hash to Combine(type, default)
        // and a set of new entities would degrade to a list.
        var hashes = Enumerable.Range(0, 100).Select(_ => new Colourway().GetHashCode()).ToHashSet();

        Assert.True(hashes.Count > 90, $"only {hashes.Count} distinct hash codes for 100 transient entities");
    }

    [Theory]
    [InlineData("conflict", ErrorKind.Conflict)]
    [InlineData("forbidden", ErrorKind.Forbidden)]
    [InlineData("not-found", ErrorKind.NotFound)]
    [InlineData("validation", ErrorKind.Validation)]
    public void Error_factories_set_the_kind(string factory, ErrorKind expected)
    {
        var error = factory switch
        {
            "conflict" => Error.Conflict("c", "m"),
            "forbidden" => Error.Forbidden("c", "m"),
            "not-found" => Error.NotFound("c", "m"),
            _ => Error.Validation("c", "m")
        };

        Assert.Equal(expected, error.Kind);
        Assert.Equal("c", error.Code);
        Assert.Equal("m", error.Message);
    }

    [Fact]
    public void A_plain_result_converts_from_an_error()
    {
        var error = Error.Conflict("style.locked", "Locked.");
        Result result = error;

        Assert.True(result.IsFailure);
        Assert.False(result.IsSuccess);
        Assert.Same(error, result.Error);
    }

    [Fact]
    public void A_successful_result_has_no_error()
    {
        Assert.True(Result.Success().IsSuccess);
        Assert.Null(Result.Success().Error);
        Assert.Equal("x", Result.Success("x").Value);
        Assert.True(Result.Failure<string>(Error.NotFound("c", "m")).IsFailure);
    }

    [Fact]
    public void A_failure_needs_an_error()
    {
        Assert.Throws<ArgumentNullException>(() => Result.Failure(null!));
        Assert.Throws<ArgumentNullException>(() => Result<int>.Failure(null!));
    }

    [Fact]
    public void A_failed_result_names_its_error_code_when_the_value_is_read()
    {
        var result = Result.Failure<int>(Error.NotFound("style.not-found", "No such style."));

        var e = Assert.Throws<InvalidOperationException>(() => result.Value);
        Assert.Contains("style.not-found", e.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void Event_names_must_not_be_blank(string name)
    {
        Assert.Throws<ArgumentException>(() => new DomainEventNameAttribute(name));
    }

    [Fact]
    public void An_aggregate_rejects_a_null_event()
    {
        var aggregate = new Season(Guid.CreateVersion7());

        Assert.Throws<ArgumentNullException>(() => aggregate.RaiseRaw(null!));
        Assert.Empty(aggregate.DomainEvents);
    }

    [Fact]
    public void Events_get_a_utc_timestamp_and_unique_ids()
    {
        var before = DateTimeOffset.UtcNow;
        var a = new StyleRenamed(StyleId.New(), "A");
        var b = new StyleRenamed(StyleId.New(), "B");

        Assert.Equal(TimeSpan.Zero, a.OccurredAt.Offset);
        Assert.InRange(a.OccurredAt, before, DateTimeOffset.UtcNow);
        Assert.NotEqual(a.EventId, b.EventId);
    }

    [Fact]
    public void The_exposed_event_list_cannot_be_cast_back_and_changed()
    {
        var aggregate = new Season(Guid.CreateVersion7());
        aggregate.RaiseRaw(new StyleRenamed(StyleId.New(), "A"));

        Assert.False(aggregate.DomainEvents is List<IDomainEvent>);
        Assert.Throws<NotSupportedException>(() => ((ICollection<IDomainEvent>)aggregate.DomainEvents).Clear());
    }

    private sealed class Trim(Guid id) : Entity<Guid>(id);

    private sealed class Season(Guid id) : AggregateRoot<Guid>(id)
    {
        public void RaiseRaw(IDomainEvent domainEvent)
        {
            Raise(domainEvent);
        }
    }
}
