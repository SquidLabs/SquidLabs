using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests;

public class AggregateRootTests
{
    [Fact]
    public void Raising_an_event_queues_it_until_cleared()
    {
        var style = new Style(StyleId.New(), "Tee");

        style.Rename("Boxy tee");

        var e = Assert.IsType<StyleRenamed>(Assert.Single(style.DomainEvents));
        Assert.Equal("Boxy tee", e.Name);
        Assert.NotEqual(Guid.Empty, e.EventId);
        Assert.Equal(7, e.EventId.Version);

        style.ClearDomainEvents();
        Assert.Empty(style.DomainEvents);
    }

    [Fact]
    public void A_failed_rule_returns_an_error_and_raises_nothing()
    {
        var style = new Style(StyleId.New(), "Tee");

        var result = style.Rename(" ");

        Assert.True(result.IsFailure);
        Assert.Equal("style.name-required", result.Error.Code);
        Assert.Empty(style.DomainEvents);
    }

    [Fact]
    public void New_aggregates_start_at_version_zero()
    {
        Assert.Equal(0, new Style(StyleId.New(), "Tee").Version);
    }
}
