using Microsoft.Extensions.DependencyInjection;
using SquidLabs.Tentacles.Application.CQRS;
using SquidLabs.Tentacles.Application.DependencyInjection;
using Xunit;

namespace SquidLabs.Tentacles.Application.Tests;

public sealed class RequestClientTests : IDisposable
{
    private readonly ServiceProvider _root;
    private readonly IServiceScope _scope;

    public RequestClientTests()
    {
        var services = new ServiceCollection();
        services.AddScoped<Trace>();
        services.AddRequestClient();
        services.AddHandlersFromAssemblyContaining<RequestClientTests>();
        services.AddRequestPipeline(typeof(OuterPipeline<>));
        services.AddRequestPipeline(typeof(InnerPipeline<>));
        services.AddRequestPipeline(typeof(EmptyIdGuard));
        _root = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        _scope = _root.CreateScope();
    }

    private IRequestClient<T> Client<T>() where T : class, IRequest =>
        _scope.ServiceProvider.GetRequiredService<IRequestClient<T>>();

    public void Dispose()
    {
        _scope.Dispose();
        _root.Dispose();
    }

    [Fact]
    public async Task Request_reaches_the_handler_and_returns_its_response()
    {
        var id = Guid.NewGuid();

        var response = await Client<GetStyle>().GetResponse<StyleDto>(new GetStyle(id));

        Assert.Equal(new StyleDto(id, "Boxy tee"), response.Message);
        Assert.NotNull(response.RequestId);
        Assert.NotNull(response.MessageId);
        Assert.NotEqual(response.RequestId, response.MessageId);
        Assert.Equal(response.RequestId, response.InitiatorId);
        Assert.Equal("loopback", response.SourceAddress.Scheme);
        Assert.NotNull(response.SentTime);
    }

    [Fact]
    public async Task Pipeline_steps_run_around_the_handler_in_registration_order()
    {
        await Client<GetStyle>().GetResponse<StyleDto>(new GetStyle(Guid.NewGuid()));

        Assert.Equal(["outer:before", "inner:before", "inner:after", "outer:after"],
            _scope.ServiceProvider.GetRequiredService<Trace>().Steps);
    }

    [Fact]
    public async Task A_pipeline_step_can_answer_without_calling_the_handler()
    {
        var response = await Client<GetStyle>().GetResponse<StyleDto, StyleNotFound>(new GetStyle(Guid.Empty));

        Assert.True(response.Is(out IResponse<StyleNotFound>? notFound));
        Assert.Equal(Guid.Empty, notFound!.Message.Id);
        Assert.False(response.Is(out IResponse<StyleDto>? _));
    }

    [Fact]
    public async Task Two_response_types_return_whichever_the_handler_sent()
    {
        var found = await Client<GetStyle>().GetResponse<StyleDto, StyleNotFound>(new GetStyle(Guid.NewGuid()));
        var missing = await Client<GetStyle>()
            .GetResponse<StyleDto, StyleNotFound>(new GetStyle(GetStyleHandler.Missing));

        Assert.IsType<StyleDto>(found.Message);
        Assert.IsType<StyleNotFound>(missing.Message);
    }

    [Fact]
    public async Task Responding_with_a_type_the_client_did_not_ask_for_faults()
    {
        await Assert.ThrowsAsync<RequestFaultException>(() =>
            Client<GetStyle>().GetResponse<StyleDto>(new GetStyle(GetStyleHandler.Missing)));
    }

    [Fact]
    public async Task A_handler_that_never_responds_faults()
    {
        await Assert.ThrowsAsync<RequestFaultException>(() => Client<Silent>().GetResponse<string>(new Silent()));
    }

    [Fact]
    public async Task A_request_without_a_handler_faults()
    {
        await Assert.ThrowsAsync<RequestFaultException>(() =>
            Client<Unhandled>().GetResponse<string>(new Unhandled()));
    }

    [Fact]
    public async Task A_slow_handler_times_out()
    {
        var e = await Assert.ThrowsAsync<RequestTimeoutException>(() =>
            Client<Slow>().GetResponse<string>(new Slow(TimeSpan.FromSeconds(5)),
                timeout: TimeSpan.FromMilliseconds(50)));
        Assert.Equal(TimeSpan.FromMilliseconds(50), e.Timeout);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_a_timeout()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Client<Slow>().GetResponse<string>(new Slow(TimeSpan.FromSeconds(5)), cts.Token, RequestTimeout.None));
    }

    [Fact]
    public async Task Commands_can_go_through_the_mediator()
    {
        var id = Guid.NewGuid();
        var response = await Client<RenameStyle>().GetResponse<StyleDto>(new RenameStyle(id, "Crop tee"));
        Assert.Equal("Crop tee", response.Message.Name);
    }

    [Fact]
    public void Default_timeout_is_thirty_seconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), default(RequestTimeout).Value);
        Assert.Equal(Timeout.InfiniteTimeSpan, RequestTimeout.None.Value);
        Assert.Throws<ArgumentOutOfRangeException>(() => RequestTimeout.After(TimeSpan.Zero));
    }
}
