using System.Text.Json;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Shared.Problems;
using Olve.TypeSpec;
using Olve.Utilities.Paginations;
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
            .Select(e => DeploymentViews.ToApi(e, names[e.Shown.PipelineId], deployments, request.View))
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
        var page = new OffsetPagination(request.Offset ?? 0, request.Limit ?? DeploymentService.DefaultHistoryLimit);
        if (page.Validate(DeploymentService.MaxHistoryLimit).TryPickProblems(out _))
            return Task.FromResult<Contract.EnvironmentsHistoryResponse>(new Contract.EnvironmentsHistoryResponse.BadRequest(ApiProblems.Of(
                DeploymentService.PagingProblems(page))));
        var slice = deployments.History(id, request.Env, page);
        return Task.FromResult<Contract.EnvironmentsHistoryResponse>(new Contract.DeploymentSlice
        {
            Items = [.. slice.Items.Select(d => DeploymentViews.ToApi(d, pipeline.Name, deployments.StageOf(d), request.View))],
            Offset = slice.Offset,
            Limit = slice.Limit,
            TotalCount = slice.TotalCount,
        });
    }
}

public static class DeploymentViews
{
    /// <summary>An environment's row: its last success (else its newest attempt), its state and a newer attempt.</summary>
    public static Contract.Deployment ToApi(EnvironmentView e, string pipelineName, DeploymentService deployments, Contract.DeploymentView? view = null) =>
        ToApi(e.Shown, pipelineName, deployments.StageOf(e.Shown), view) with
        {
            State = e.State switch
            {
                EnvironmentState.Ok => Contract.EnvironmentState.Ok,
                EnvironmentState.Deploying => Contract.EnvironmentState.Deploying,
                _ => Contract.EnvironmentState.Unknown,
            },
            Attempted = e.Attempted is { } attempted && attempted != e.Shown
                ? ToApi(attempted, pipelineName, deployments.StageOf(attempted), view)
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
    /// <param name="view">Summary leaves out the input and output; null is full.</param>
    public static Contract.Deployment ToApi(Deployment d, string pipelineName, Stages.Stage? stage = null, Contract.DeploymentView? view = null)
    {
        var full = view is not Contract.DeploymentView.Summary;
        return new Contract.Deployment
        {
            Id = d.Id.Value.Value,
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
            Input = full ? Json(d.Input) : null,
            Output = full ? Json(d.Output) : null,
            Images = ImagesOf(d.Input),
            Links = RunViews.ToApi(d.Links),
            DeployedAt = d.DeployedAt,
            StageId = stage is { } s && s.Id != default ? s.Id.Value.Value : null,
            StageName = stage?.SystemName,
            StageDisplayName = stage?.DisplayName,
            Outcome = ToApi(d.EffectiveOutcome),
        };
    }

    /// <summary>The tags of the registry images an input deployed: its top-level <c>{tag, digest}</c> values, in order, once each.</summary>
    public static IReadOnlyList<string> ImagesOf(string? input)
    {
        if (input is null) return [];
        try
        {
            using var doc = JsonDocument.Parse(input);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return [];
            return doc.RootElement.EnumerateObject()
                .Where(p => !p.Name.StartsWith('$') && p.Value.ValueKind == JsonValueKind.Object
                            && p.Value.TryGetProperty("tag", out var tag) && tag.ValueKind == JsonValueKind.String
                            && p.Value.TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String)
                .Select(p => p.Value.GetProperty("tag").GetString()!)
                .Distinct(StringComparer.Ordinal)
                .ToList();
        }
        catch (JsonException)
        {
            return [];
        }
    }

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
