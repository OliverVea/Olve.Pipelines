using Olve.Pipelines.Kubernetes.Api;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Shared;
using Olve.Pipelines.Shared.Persistence;
using Olve.TypeSpec;
using Olve.Utilities.Paginations;
using Contract = Olve.Pipelines.Api;

namespace Olve.Pipelines.Pipelines.Rollbacks;

[OperationHandler]
public sealed class ListRollbackBuildsHandler(RollbackService rollbacks) : Contract.IRollbacksBuildsHandler
{
    public Task<Contract.RollbacksBuildsResponse> HandleAsync(Contract.RollbacksBuildsRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult(rollbacks.Candidates(id, request.UntilStage).TryPickProblems(out var problems, out var builds)
            ? RunViews.Fail<Contract.RollbacksBuildsResponse>(problems, p => new Contract.RollbacksBuildsResponse.NotFound(p), p => new Contract.RollbacksBuildsResponse.Conflict(p), p => new Contract.RollbacksBuildsResponse.BadRequest(p))
            : new Contract.RollbacksBuildsResponse.Ok(builds
                .OrderByDescending(r => r.Number).ThenBy(r => r.Id.Value.Value)
                .Paginate(request.Pagination)
                .Map(r => new Contract.RollbackCandidate
                {
                    Id = r.Id.Value.Value,
                    Run = r.Number,
                    VersionStamp = r.VersionStamp,
                    Status = Enum.Parse<Contract.RunStatus>(r.Status.ToString()),
                    Commit = r.Trigger.Origin?.PushSha,
                    CreatedAt = r.CreatedAt,
                    FinishedAt = r.FinishedAt,
                })));
    }
}

[OperationHandler]
public sealed class PreviewRollbackHandler(RollbackService rollbacks) : Contract.IRollbacksPreviewHandler
{
    public Task<Contract.RollbacksPreviewResponse> HandleAsync(Contract.RollbacksPreviewRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult(rollbacks.Preview(id, request.UntilStage, request.Build).TryPickProblems(out var problems, out var plan)
            ? RunViews.Fail<Contract.RollbacksPreviewResponse>(problems, p => new Contract.RollbacksPreviewResponse.NotFound(p), p => new Contract.RollbacksPreviewResponse.Conflict(p), p => new Contract.RollbacksPreviewResponse.BadRequest(p))
            : new Contract.RollbacksPreviewResponse.Ok(new Contract.RollbackPreview
            {
                Cut = RollbackViews.ToApi(plan.Cut),
                Target = plan.Target.Number,
                Steps = [.. plan.Steps.Select(s => new Contract.RollbackPreviewStep
                {
                    Step = s.Unit,
                    Stage = RollbackPlanner.NameOf(s.Stage),
                    Action = Enum.Parse<Contract.RollbackStepAction>(s.Action.ToString()),
                    Publishes = s.Publishes,
                })],
                Pauses = [.. plan.Pauses.Select(p => p.Run.Number)],
            }));
    }
}

[OperationHandler]
public sealed class ExecuteRollbackHandler(RollbackService rollbacks, IStateDurability durability, IHttpContextAccessor http) : Contract.IRollbacksExecuteHandler
{
    public async Task<Contract.RollbacksExecuteResponse> HandleAsync(Contract.RollbacksExecuteRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var by = SecretViews.Actor(http.HttpContext?.User);
        var started = rollbacks.Execute(id, request.Body.UntilStage, request.Body.Build, by);
        return (await durability.SavedAsync(started, cancellationToken)).TryPickProblems(out var problems, out var run)
            ? RunViews.Fail<Contract.RollbacksExecuteResponse>(problems, p => new Contract.RollbacksExecuteResponse.NotFound(p), p => new Contract.RollbacksExecuteResponse.Conflict(p), p => new Contract.RollbacksExecuteResponse.BadRequest(p), p => new Contract.RollbacksExecuteResponse.ServiceUnavailable(p))
            : new Contract.RollbacksExecuteResponse.Ok(RollbackViews.ToApi(run));
    }
}

[OperationHandler]
public sealed class GetRollbackStatusHandler(RollbackService rollbacks) : Contract.IRollbacksStatusHandler
{
    public Task<Contract.RollbacksStatusResponse> HandleAsync(Contract.RollbacksStatusRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Contract.RollbacksStatusResponse>(rollbacks.State(id).TryPickProblems(out var problems, out var state)
            ? new Contract.RollbacksStatusResponse.NotFound(ApiProblems.Of([.. problems]))
            : new Contract.RollbacksStatusResponse.Ok(new Contract.RollbackStatus { Latest = state.Latest is { } run ? RollbackViews.ToApi(run) : null }));
    }
}

/// <summary>Maps rollback runs to the contract.</summary>
public static class RollbackViews
{
    public static Contract.RollbackRun ToApi(Run run)
    {
        var info = run.Rollback!;
        return new Contract.RollbackRun
        {
            Number = run.Number,
            Status = Enum.Parse<Contract.RunStatus>(run.Status.ToString()),
            Cut = ToApi(info.Cut),
            Target = info.TargetRunNumber,
            Paused = [.. info.Paused ?? []],
            HeldAt = run.HeldAt,
            StartedBy = run.Trigger.StartedBy,
            CreatedAt = run.CreatedAt,
            FinishedAt = run.FinishedAt,
        };
    }

    /// <summary>A run view's <c>rollback</c>: null for a run that isn't a rollback.</summary>
    public static Contract.RunRollback? ToApi(RollbackInfo? rollback) =>
        rollback is null ? null : new() { Cut = ToApi(rollback.Cut), Target = rollback.TargetRunNumber };

    public static Contract.RollbackCut ToApi(StageRef cut) => new()
    {
        Id = cut.StageId.Value.Value,
        SystemName = cut.SystemName,
        DisplayName = cut.DisplayName,
        VersionNumber = cut.VersionNumber,
        Steps = [.. cut.Steps],
    };
}
