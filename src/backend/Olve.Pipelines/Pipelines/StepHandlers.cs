using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Shared.Problems;
using Olve.TypeSpec;
using Contract = Olve.Pipelines.Api;
using Olve.Utilities.Paginations;

namespace Olve.Pipelines.Pipelines;

[OperationHandler]
public sealed class ListBlockedStepsHandler(PipelineService pipelines, StepBlockService blocks) : Contract.IStepsBlockedHandler
{
    public Task<Contract.StepsBlockedResponse> HandleAsync(Contract.StepsBlockedRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Contract.StepsBlockedResponse>(pipelines.TryGet(id, out _)
            ? new Contract.StepsBlockedResponse.Ok(blocks.ListBlocked(id)
                .Order(StringComparer.Ordinal)
                .Paginate(request.Pagination)
                .Map(step => new Contract.BlockedStep { Id = step, Step = step }))
            : new Contract.StepsBlockedResponse.NotFound(PipelineViews.NotFound(id)));
    }
}

/// <summary>Blocking holds runs at the step (no attempt is created); unblocking resumes held runs.</summary>
[OperationHandler]
public sealed class BlockStepHandler(StepBlockService blocks) : Contract.IStepsBlockHandler
{
    public Task<Contract.StepsBlockResponse> HandleAsync(Contract.StepsBlockRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (StepViews.ChangeBlock(blocks, id, request.Step, block: true).TryPickProblems(out var problems, out var blocked))
        {
            var problem = ApiProblems.Of([.. problems]);
            return Task.FromResult<Contract.StepsBlockResponse>(problem.Status == StatusCodes.Status404NotFound
                ? new Contract.StepsBlockResponse.NotFound(problem)
                : new Contract.StepsBlockResponse.BadRequest(problem));
        }

        return Task.FromResult<Contract.StepsBlockResponse>(new Contract.StepsBlockResponse.Ok(blocked));
    }
}

[OperationHandler]
public sealed class UnblockStepHandler(StepBlockService blocks) : Contract.IStepsUnblockHandler
{
    public Task<Contract.StepsUnblockResponse> HandleAsync(Contract.StepsUnblockRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (StepViews.ChangeBlock(blocks, id, request.Step, block: false).TryPickProblems(out var problems, out var blocked))
        {
            var problem = ApiProblems.Of([.. problems]);
            return Task.FromResult<Contract.StepsUnblockResponse>(problem.Status == StatusCodes.Status404NotFound
                ? new Contract.StepsUnblockResponse.NotFound(problem)
                : new Contract.StepsUnblockResponse.BadRequest(problem));
        }

        return Task.FromResult<Contract.StepsUnblockResponse>(new Contract.StepsUnblockResponse.Ok(blocked));
    }
}

/// <summary>The step's attempts across runs, by identity.</summary>
[OperationHandler]
public sealed class GetStepHistoryHandler(PipelineService pipelines, RunViewService views) : Contract.IStepsHistoryHandler
{
    public Task<Contract.StepsHistoryResponse> HandleAsync(Contract.StepsHistoryRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (!pipelines.TryGet(id, out _))
            return Task.FromResult<Contract.StepsHistoryResponse>(new Contract.StepsHistoryResponse.NotFound(PipelineViews.NotFound(id)));
        return Task.FromResult<Contract.StepsHistoryResponse>(views.History(id, request.Step, request.Pagination).Map(StepViews.ToApi));
    }
}

/// <summary>Read-only, and only ever asked for: no gate or scheduling decision consults it.</summary>
[OperationHandler]
public sealed class GetStepReliabilityHandler(PipelineService pipelines, StepReliabilityService reliability) : Contract.IStepsReliabilityHandler
{
    public Task<Contract.StepsReliabilityResponse> HandleAsync(Contract.StepsReliabilityRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (!pipelines.TryGet(id, out _))
            return Task.FromResult<Contract.StepsReliabilityResponse>(new Contract.StepsReliabilityResponse.NotFound(PipelineViews.NotFound(id)));
        return Task.FromResult<Contract.StepsReliabilityResponse>(reliability.Get(id, request.Runs).TryPickProblems(out var problems, out var report)
            ? new Contract.StepsReliabilityResponse.BadRequest(ApiProblems.Of([.. problems]))
            : new Contract.StepsReliabilityResponse.Ok(StepViews.ToApi(report)));
    }
}

public static class StepViews
{
    public static Result<Contract.StepBlock> ChangeBlock(StepBlockService blocks, Id<Pipeline> pipelineId, string step, bool block)
    {
        if (!ManifestValidator.IsValidStepName(step))
            return ValidationProblem.ForField("step", "'{0}' is not a valid step name.", step);

        var changed = block ? blocks.Block(pipelineId, step) : blocks.Unblock(pipelineId, step);
        return changed.TryPickProblems(out var problems)
            ? Result.Failure<Contract.StepBlock>(problems)
            : Result.Success(new Contract.StepBlock { Step = step, Blocked = block });
    }

    public static Contract.StepHistoryItem ToApi(StepHistoryItem h) => new()
    {
        Id = h.AttemptId.Value.Value,
        RunNumber = h.RunNumber,
        RunStatus = PipelineViews.ToApi(h.RunStatus),
        VersionNumber = h.VersionNumber,
        VersionStamp = h.VersionStamp,
        AttemptId = h.AttemptId.Value.Value,
        AttemptNumber = h.AttemptNumber,
        Status = h.Status,
        Reason = h.Reason,
        CreatedAt = h.CreatedAt,
        StartedAt = h.StartedAt,
        FinishedAt = h.FinishedAt,
        StepVersion = h.StepVersion,
        StepVersionChanged = h.StepVersionChanged,
        Phases = h.Phases is null ? null : ToApi(h.Phases),
        Links = RunViews.ToApi(h.Links),
        Cell = h.Cell,
    };

    public static Contract.ReliabilityReport ToApi(ReliabilityReport r) => new()
    {
        Window = new Contract.ReliabilityWindow
        {
            FromRun = r.Window.FromRun,
            ToRun = r.Window.ToRun,
            Runs = r.Window.Runs,
            RequestedRuns = r.Window.RequestedRuns,
            From = r.Window.From,
            To = r.Window.To,
            LimitedByRetention = r.Window.LimitedByRetention,
        },
        Runs = new Contract.ReliabilityRuns
        {
            Settled = r.Runs.Settled,
            FailedForNoReason = r.Runs.FailedForNoReason,
            Rate = r.Runs.Rate,
            Absorbed = r.Runs.Absorbed,
            RunNumbers = r.Runs.RunNumbers,
        },
        Steps = [.. r.Steps.Select(s => new Contract.StepReliability
        {
            Step = s.Step,
            Attempts = s.Attempts,
            Failures = s.Failures,
            OwnFailures = s.OwnFailures,
            InfrastructureFailures = s.InfrastructureFailures,
            Timeouts = s.Timeouts,
            FailureRate = s.FailureRate,
            RecentFailureRate = s.RecentFailureRate,
            UsualFailureRate = s.UsualFailureRate,
            AboveUsual = s.AboveUsual,
            FlakyFailures = s.FlakyFailures,
            ReproducedFailures = s.ReproducedFailures,
            UnverifiedFailures = s.UnverifiedFailures,
            FlakyRate = s.FlakyRate,
            FlakyRuns = s.FlakyRuns,
        })],
        Notes = r.Notes,
    };

    public static Contract.AttemptPhases ToApi(AttemptPhases p) => new()
    {
        Queued = p.Queued,
        PodStart = p.PodStart,
        Fetch = p.Fetch,
        Image = p.Image,
        Active = p.Active,
        Collect = p.Collect,
        Notice = p.Notice,
        Preflight = p.Preflight,
        Input = p.Input,
    };
}
