using SquidLabs.Tentacles.Application.CQRS;
using SquidLabs.Tentacles.Application.Messaging;

namespace SquidLabs.Tentacles.Application.Tests;

public sealed record GetStyle(Guid Id) : IRequest<StyleDto>;
public sealed record StyleDto(Guid Id, string Name);
public sealed record StyleNotFound(Guid Id);

public sealed class GetStyleHandler : IRequestHandler<GetStyle>
{
    public static readonly Guid Missing = Guid.Parse("00000000-0000-0000-0000-00000000dead");

    public Task Handle(IRequestHandlerContext<GetStyle> context)
    {
        return context.Message.Id == Missing
            ? context.RespondAsync(new StyleNotFound(context.Message.Id))
            : context.RespondAsync(new StyleDto(context.Message.Id, "Boxy tee"));
    }
}

public sealed record Slow(TimeSpan Delay) : IRequest<string>;

public sealed class SlowHandler : IRequestHandler<Slow>
{
    public async Task Handle(IRequestHandlerContext<Slow> context)
    {
        await Task.Delay(context.Message.Delay, context.CancellationToken);
        await context.RespondAsync("done");
    }
}

public sealed record Silent : IRequest;

public sealed class SilentHandler : IRequestHandler<Silent>
{
    public Task Handle(IRequestHandlerContext<Silent> context) => Task.CompletedTask;
}

public sealed record Unhandled : IRequest;

public sealed record RenameStyle(Guid Id, string Name) : ICommand<StyleDto>;

public sealed class RenameStyleRequestHandler : IRequestHandler<RenameStyle>
{
    public Task Handle(IRequestHandlerContext<RenameStyle> context) =>
        context.RespondAsync(new StyleDto(context.Message.Id, context.Message.Name));
}

/// <summary>Records the order pipeline steps run in.</summary>
public sealed class Trace
{
    public List<string> Steps { get; } = [];
}

public sealed class OuterPipeline<T>(Trace trace) : IRequestPipeline<T> where T : class, IRequest
{
    public async Task InvokeAsync(IRequestHandlerContext<T> context, RequestPipelineDelegate next)
    {
        trace.Steps.Add("outer:before");
        await next();
        trace.Steps.Add("outer:after");
    }
}

public sealed class InnerPipeline<T>(Trace trace) : IRequestPipeline<T> where T : class, IRequest
{
    public async Task InvokeAsync(IRequestHandlerContext<T> context, RequestPipelineDelegate next)
    {
        trace.Steps.Add("inner:before");
        await next();
        trace.Steps.Add("inner:after");
    }
}

/// <summary>A closed step that answers GetStyle for an empty id without reaching the handler.</summary>
public sealed class EmptyIdGuard : IRequestPipeline<GetStyle>
{
    public Task InvokeAsync(IRequestHandlerContext<GetStyle> context, RequestPipelineDelegate next) =>
        context.Message.Id == Guid.Empty ? context.RespondAsync(new StyleNotFound(Guid.Empty)) : next();
}
