using Olve.Pipelines.Kubernetes.Api;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Triggers;
using Olve.Pipelines.Shared.Persistence;
using Olve.TypeSpec;
using Api = Olve.Pipelines.Api;
using Olve.Utilities.Paginations;

namespace Olve.Pipelines.Pipelines;

[OperationHandler]
public sealed class DisablePipelineHandler(
    PipelineService pipelines,
    PipelineAvailabilityService availability,
    IStateDurability durability,
    IHttpContextAccessor http,
    ILogger<DisablePipelineHandler> logger) : Api.IPipelinesDisableHandler
{
    public async Task<Api.PipelinesDisableResponse> HandleAsync(Api.PipelinesDisableRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var by = SecretViews.Actor(http.HttpContext?.User);
        var disabled = await durability.SavedAsync(availability.Disable(id, request.Body.Reason, request.Body.EnableAt, by), cancellationToken);
        if (disabled.TryPickProblems(out var problems, out var disable))
            return RunViews.Fail<Api.PipelinesDisableResponse>(problems, p => new Api.PipelinesDisableResponse.NotFound(p), null,
                p => new Api.PipelinesDisableResponse.BadRequest(p), p => new Api.PipelinesDisableResponse.ServiceUnavailable(p));

        logger.LogInformation("Pipeline '{PipelineName}' ({PipelineId}) disabled by {Actor} until {EnableAt}: {Reason}",
            pipelines.TryGet(id, out var p) ? p.Name : null, id, by, disable.EnableAt?.ToString("u") ?? "enabled", disable.Reason);
        return new Api.PipelinesDisableResponse.Ok(PipelineViews.ToApi(disable));
    }
}

/// <summary>With <c>push</c>, the push is checked before anything changes, then fired in the background once enabled.</summary>
[OperationHandler]
public sealed class EnablePipelineHandler(
    PipelineService pipelines,
    PipelineAvailabilityService availability,
    PushTriggerService pushes,
    IStateDurability durability,
    IHttpContextAccessor http,
    ILogger<EnablePipelineHandler> logger) : Api.IPipelinesEnableHandler
{
    public async Task<Api.PipelinesEnableResponse> HandleAsync(Api.PipelinesEnableRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (!pipelines.TryGet(id, out var pipeline))
            return new Api.PipelinesEnableResponse.NotFound(PipelineViews.NotFound(id));
        var push = request.Body.Push == true;
        if (push && pushes.CanPushHead(id).TryPickProblems(out var pushProblems))
            return new Api.PipelinesEnableResponse.Conflict(ApiProblems.Of([.. pushProblems]));

        var by = SecretViews.Actor(http.HttpContext?.User);
        var enabled = await durability.SavedAsync(availability.Enable(id, by), cancellationToken);
        if (enabled.TryPickProblems(out var problems, out var changed))
            return RunViews.Fail<Api.PipelinesEnableResponse>(problems, p => new Api.PipelinesEnableResponse.NotFound(p),
                p => new Api.PipelinesEnableResponse.Conflict(p), p => new Api.PipelinesEnableResponse.Conflict(p),
                p => new Api.PipelinesEnableResponse.ServiceUnavailable(p));

        if (changed)
            logger.LogInformation("Pipeline '{PipelineName}' ({PipelineId}) enabled by {Actor}", pipeline.Name, id, by);
        if (push)
            pushes.RequestPushHead(id);
        return new Api.PipelinesEnableResponse.Ok();
    }
}

[OperationHandler]
public sealed class GetPipelineAvailabilityHandler(PipelineService pipelines, PipelineAvailabilityService availability) : Api.IPipelinesAvailabilityHandler
{
    public Task<Api.PipelinesAvailabilityResponse> HandleAsync(Api.PipelinesAvailabilityRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Api.PipelinesAvailabilityResponse>(pipelines.TryGet(id, out _)
            ? new Api.PipelinesAvailabilityResponse.Ok(availability.History(id)
                .OrderByDescending(e => e.At).ThenBy(PipelineViews.AvailabilityId, StringComparer.Ordinal)
                .Paginate(request.Pagination).Map(PipelineViews.ToApi))
            : new Api.PipelinesAvailabilityResponse.NotFound(PipelineViews.NotFound(id)));
    }
}
