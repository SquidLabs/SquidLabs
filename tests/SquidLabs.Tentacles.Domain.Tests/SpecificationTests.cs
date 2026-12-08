using SquidLabs.Tentacles.Domain.Specification;
using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests;

public class SpecificationTests
{
    private sealed class NameStartsWith : Specification<Style>
    {
        public NameStartsWith(string prefix)
        {
            Where(s => s.Name.StartsWith(prefix));
            OrderBy(s => s.Name);
            Page(2, 10);
            ReadOnly();
        }
    }

    private sealed class NameLongerThan : Specification<Style>
    {
        public NameLongerThan(int length) => Where(s => s.Name.Length > length);
    }

    private sealed class Everything : Specification<Style>;

    private static Style S(string name) => new(StyleId.New(), name);

    [Fact]
    public void IsSatisfiedBy_checks_the_criteria_in_memory()
    {
        var spec = new NameStartsWith("Tee");
        Assert.True(spec.IsSatisfiedBy(S("Tee shirt")));
        Assert.False(spec.IsSatisfiedBy(S("Hoodie")));
    }

    [Fact]
    public void And_Or_Not_combine_criteria()
    {
        var tee = new NameStartsWith("Tee");
        var longName = new NameLongerThan(5);

        Assert.True(tee.And(longName).IsSatisfiedBy(S("Tee shirt")));
        Assert.False(tee.And(longName).IsSatisfiedBy(S("Tee")));
        Assert.True(tee.Or(longName).IsSatisfiedBy(S("Hoodie zip")));
        Assert.False(tee.Or(longName).IsSatisfiedBy(S("Cap")));
        Assert.True(tee.Not().IsSatisfiedBy(S("Hoodie")));
    }

    [Fact]
    public void Combined_criteria_have_a_single_parameter_so_providers_can_translate_them()
    {
        var combined = new NameStartsWith("Tee").And(new NameLongerThan(5));
        Assert.Single(combined.Criteria!.Parameters);
        Assert.DoesNotContain("Invoke", combined.Criteria.ToString());
    }

    [Fact]
    public void Combining_keeps_the_left_specifications_shape()
    {
        var combined = new NameStartsWith("Tee").Or(new NameLongerThan(5));
        Assert.Equal(10, combined.Skip);
        Assert.Equal(10, combined.Take);
        Assert.Single(combined.Ordering);
        Assert.False(combined.AsTracking);
    }

    [Fact]
    public void A_specification_without_criteria_matches_everything()
    {
        Assert.True(new Everything().IsSatisfiedBy(S("Anything")));
        Assert.False(new Everything().Not().IsSatisfiedBy(S("Anything")));
        Assert.True(new Everything().And(new NameLongerThan(2)).IsSatisfiedBy(S("Cap")));
    }
}
