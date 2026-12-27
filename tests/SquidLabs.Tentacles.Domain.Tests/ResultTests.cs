using SquidLabs.Tentacles.Domain.Results;
using Xunit;

namespace SquidLabs.Tentacles.Domain.Tests;

public class ResultTests
{
    [Fact]
    public void Success_carries_a_value()
    {
        Result<int> result = 42;
        Assert.True(result.IsSuccess);
        Assert.Equal(42, result.Value);
    }

    [Fact]
    public void Failure_carries_an_error_and_no_value()
    {
        Result<int> result = Error.NotFound("style.not-found", "No such style.");
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorKind.NotFound, result.Error.Kind);
        Assert.Throws<InvalidOperationException>(() => result.Value);
    }
}
