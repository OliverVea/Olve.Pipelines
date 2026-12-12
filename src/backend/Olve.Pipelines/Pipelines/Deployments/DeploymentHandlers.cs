using System.Text.Json;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Shared.Problems;
using Olve.TypeSpec;
using Contract = Olve.Pipelines.Api;

namespace Olve.Pipelines.Pipelines.Deployments;

[OperationHandler]
public sealed class ListEnvironmentsHandler(DeploymentService deployments, PipelineService pipelines) : Contract.IEnvironmentsListHandler
{
    public Task<Contract.EnvironmentsListResponse> HandleAsync(Contract.EnvironmentsListRequest request, CancellationToken cancellationToken)
    {
        var names = pipelines.List().ToDictionary(p => p.Id, p => p.Name);
        var filter = request.PipelineId is { } id ? PipelineViews.PipelineId(id) : (Id<Pipeline>?)null;
        var current = deployments.Current(filter)
            .Where(d => names.ContainsKey(d.PipelineId))
            .Select(d => DeploymentViews.ToApi(d, names[d.PipelineId], deployments.StageOf(d)))
            .OrderBy(d => d.Pipeline, StringComparer.Ordinal).ThenBy(d => d.Env, StringComparer.Ordinal).ThenBy(d => d.Step, StringComparer.Ordinal)
            .ToList();
        return Task.FromResult<Contract.EnvironmentsListResponse>(new Contract.EnvironmentsListResponse.Ok(current));
    }
}

[OperationHandler]
public sealed class GetEnvironmentHistoryHandler(DeploymentService deployments, PipelineService pipelines) : Contract.IEnvironmentsHistoryHandler
{
    public Task<Contract.EnvironmentsHistoryResponse> HandleAsync(Contract.EnvironmentsHistoryRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (!pipelines.TryGet(id, out var pipeline))
            return Task.FromResult<Contract.EnvironmentsHistoryResponse>(new Contract.EnvironmentsHistoryResponse.NotFound(PipelineViews.NotFound(id)));
        var limit = request.Limit ?? DeploymentService.DefaultHistoryLimit;
        if (limit is < 1 or > DeploymentService.MaxHistoryLimit)
            return Task.FromResult<Contract.EnvironmentsHistoryResponse>(new Contract.EnvironmentsHistoryResponse.BadRequest(ApiProblems.Of(
                ValidationProblem.ForField("limit", "limit must be between 1 and {0}.", DeploymentService.MaxHistoryLimit))));
        var history = deployments.History(id, request.Env, limit).Select(d => DeploymentViews.ToApi(d, pipeline.Name, deployments.StageOf(d))).ToList();
        return Task.FromResult<Contract.EnvironmentsHistoryResponse>(new Contract.EnvironmentsHistoryResponse.Ok(history));
    }
}

public static class DeploymentViews
{
    /// <param name="stage">The stage the step ran in (<see cref="DeploymentService.StageOf"/>); null when unknown.</param>
    public static Contract.Deployment ToApi(Deployment d, string pipelineName, Stages.Stage? stage = null) => new()
    {
        PipelineId = d.PipelineId.Value.Value,
        Pipeline = pipelineName,
        Env = d.Env,
        Step = d.StepName,
        RunNumber = d.RunNumber,
        VersionStamp = d.VersionStamp,
        AttemptNumber = d.AttemptNumber,
        VersionNumber = d.VersionNumber,
        ConfigSnapshot = d.ConfigSnapshot,
        Commit = d.Commit,
        Input = Json(d.Input),
        Output = Json(d.Output),
        Links = RunViews.ToApi(d.Links),
        DeployedAt = d.DeployedAt,
        StageId = stage is { } s && s.Id != default ? s.Id.Value.Value : null,
        StageName = stage?.SystemName,
        StageDisplayName = stage?.DisplayName,
    };

    private static JsonElement? Json(string? text)
    {
        if (text is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
