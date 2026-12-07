using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests;

public class EntityTests
{
    [Fact]
    public void Entities_with_the_same_id_are_equal()
    {
        var id = StyleId.New();
        Assert.Equal(new Style(id, "A"), new Style(id, "B"));
        Assert.True(new Style(id, "A") == new Style(id, "B"));
        Assert.Equal(new Style(id, "A").GetHashCode(), new Style(id, "B").GetHashCode());
    }

    [Fact]
    public void Entities_with_different_ids_are_not_equal()
    {
        Assert.NotEqual(new Style(StyleId.New(), "A"), new Style(StyleId.New(), "A"));
    }

    [Fact]
    public void Transient_entities_are_only_equal_to_themselves()
    {
        var a = new Colourway();
        var b = new Colourway();
        Assert.NotEqual(a, b);
        Assert.Equal(a, a);
    }

    [Fact]
    public void Constructor_rejects_null_id()
    {
        Assert.Throws<ArgumentNullException>(() => new NullableIdEntity(null!));
    }

    private sealed class NullableIdEntity(string id) : SquidLabs.Tentacles.Domain.Objects.Entity<string>(id);
}
