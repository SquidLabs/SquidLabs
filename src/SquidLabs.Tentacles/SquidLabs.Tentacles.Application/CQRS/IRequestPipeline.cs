namespace SquidLabs.Tentacles.Application.CQRS;

/// <summary>Continues to the next pipeline step, or to the handler when this is the last step.</summary>
public delegate Task RequestPipelineDelegate();

/// <summary>
///     A step that runs around every handler of <typeparamref name="TRequest" />, like ASP.NET Core middleware.
///     Register it open (<c>typeof(LoggingPipeline&lt;&gt;)</c>) to run for every request, or closed for one request
///     type. Steps run in registration order; a step can stop the request by not calling <c>next</c>,
///     or respond itself through the context.
/// </summary>
public interface IRequestPipeline<TRequest> : IPipeline where TRequest : class, IRequest
{
    Task InvokeAsync(IRequestHandlerContext<TRequest> context, RequestPipelineDelegate next);
}
