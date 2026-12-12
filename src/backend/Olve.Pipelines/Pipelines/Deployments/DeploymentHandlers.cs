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
        var current = deployments.Environments(filter)
            .Where(e => names.ContainsKey(e.Shown.PipelineId))
            .Select(e => DeploymentViews.ToApi(e, names[e.Shown.PipelineId], deployments))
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
    /// <summary>An environment's row: its last success (else its newest attempt), its state and a newer attempt.</summary>
    public static Contract.Deployment ToApi(EnvironmentView e, string pipelineName, DeploymentService deployments) =>
        ToApi(e.Shown, pipelineName, deployments.StageOf(e.Shown)) with
        {
            State = e.State switch
            {
                EnvironmentState.Ok => Contract.EnvironmentState.Ok,
                EnvironmentState.Deploying => Contract.EnvironmentState.Deploying,
                _ => Contract.EnvironmentState.Unknown,
            },
            Attempted = e.Attempted is { } attempted && attempted != e.Shown
                ? ToApi(attempted, pipelineName, deployments.StageOf(attempted))
                : null,
        };

    public static Contract.DeploymentOutcome ToApi(DeploymentOutcome outcome) => outcome switch
    {
        DeploymentOutcome.InProgress => Contract.DeploymentOutcome.InProgress,
        DeploymentOutcome.Succeeded => Contract.DeploymentOutcome.Succeeded,
        DeploymentOutcome.Failed => Contract.DeploymentOutcome.Failed,
        DeploymentOutcome.Cancelled => Contract.DeploymentOutcome.Cancelled,
        _ => Contract.DeploymentOutcome.Lost,
    };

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
        Outcome = ToApi(d.EffectiveOutcome),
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
