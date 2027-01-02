using System.Diagnostics;
using System.Text.Json;
using Olve.Pipelines.Kubernetes.Api;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Triggers;
using Olve.Pipelines.Shared.Persistence;
using Olve.Pipelines.Shared.Problems;
using Olve.TypeSpec;
using Contract = Olve.Pipelines.Api;
using Olve.Utilities.Paginations;

namespace Olve.Pipelines.Pipelines.Runs;

[OperationHandler]
public sealed class ListRunsHandler(PipelineService pipelines, RunViewService views) : Contract.IRunsListHandler
{
    public Task<Contract.RunsListResponse> HandleAsync(Contract.RunsListRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (!pipelines.TryGet(id, out _))
            return Task.FromResult<Contract.RunsListResponse>(new Contract.RunsListResponse.NotFound(PipelineViews.NotFound(id)));
        return Task.FromResult<Contract.RunsListResponse>(views.List(id, request.Pagination, request.PushSha).Map(PipelineViews.ToApi));
    }
}

/// <summary>Invalid input is a 400 listing every problem — never a half-started run.</summary>
[OperationHandler]
public sealed class StartRunHandler(RunService runs, RunInputService inputs, RunViewService views, IStateDurability durability, IHttpContextAccessor http) : Contract.IRunsStartHandler
{
    public async Task<Contract.RunsStartResponse> HandleAsync(Contract.RunsStartRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var input = JsonFields.ToJsonObject(request.Body);
        var startedBy = SecretViews.Actor(http.HttpContext?.User);
        var outcome = request.RerunOf is { } rerunOf
            ? RunViews.Find(runs, id, rerunOf).Bind(original => inputs.RerunRun(original, input, startedBy))
            : inputs.StartManual(id, input, startedBy);
        var started = outcome.Bind(o => RunViews.ToApi(views, id, o));
        return (await durability.SavedAsync(started, cancellationToken)).TryPickProblems(out var problems, out var start)
            ? RunViews.Fail<Contract.RunsStartResponse>(problems, p => new Contract.RunsStartResponse.NotFound(p), p => new Contract.RunsStartResponse.Conflict(p), p => new Contract.RunsStartResponse.BadRequest(p), p => new Contract.RunsStartResponse.ServiceUnavailable(p))
            : new Contract.RunsStartResponse.Ok(start);
    }
}

[OperationHandler]
public sealed class GetRunChangesHandler(RunChangesService changes) : Contract.IRunsChangesHandler
{
    public async Task<Contract.RunsChangesResponse> HandleAsync(Contract.RunsChangesRequest request, CancellationToken cancellationToken)
    {
        var listed = await changes.GetAsync(PipelineViews.PipelineId(request.PipelineId), request.From, request.To, cancellationToken);
        return listed.TryPickProblems(out var problems, out var items)
            ? RunViews.Fail<Contract.RunsChangesResponse>(problems, p => new Contract.RunsChangesResponse.NotFound(p), null, p => new Contract.RunsChangesResponse.BadRequest(p))
            : new Contract.RunsChangesResponse.Ok(new Contract.RunChangesList { Items = [.. items.Select(RunViews.ToApi)] });
    }
}

[OperationHandler]
public sealed class GetCriticalPathHandler(CriticalPathService paths) : Contract.IRunsCriticalPathHandler
{
    public Task<Contract.RunsCriticalPathResponse> HandleAsync(Contract.RunsCriticalPathRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var report = paths.Get(id, request.From, request.To, request.IncludeUnsuccessful ?? false, request.SinceVersion);
        return Task.FromResult<Contract.RunsCriticalPathResponse>(report.TryPickProblems(out var problems, out var value)
            ? RunViews.Fail<Contract.RunsCriticalPathResponse>(problems, p => new Contract.RunsCriticalPathResponse.NotFound(p), null, p => new Contract.RunsCriticalPathResponse.BadRequest(p))
            : RunViews.ToApi(value));
    }
}

[OperationHandler]
public sealed class GetRunHandler(RunViewService views) : Contract.IRunsGetHandler
{
    public Task<Contract.RunsGetResponse> HandleAsync(Contract.RunsGetRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Contract.RunsGetResponse>(views.Get(id, request.Number).TryPickProblems(out var problems, out var detail)
            ? new Contract.RunsGetResponse.NotFound(ApiProblems.Of([.. problems]))
            : RunViews.ToApi(detail));
    }
}

/// <summary>Cancels the run and its scheduled/in-progress attempts (their K8s Jobs are deleted).</summary>
[OperationHandler]
public sealed class CancelRunHandler(RunService runs, RunCancellationService cancellation, RunViewService views, IStateDurability durability) : Contract.IRunsCancelHandler
{
    public async Task<Contract.RunsCancelResponse> HandleAsync(Contract.RunsCancelRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var cancelled = RunViews.Find(runs, id, request.Number).Bind(run => cancellation.Cancel(run.Id)).Bind(run => views.Get(id, run.Number));
        return (await durability.SavedAsync(cancelled, cancellationToken)).TryPickProblems(out var problems, out var detail)
            ? RunViews.Fail<Contract.RunsCancelResponse>(problems, p => new Contract.RunsCancelResponse.NotFound(p), p => new Contract.RunsCancelResponse.Conflict(p), p => new Contract.RunsCancelResponse.BadRequest(p), p => new Contract.RunsCancelResponse.ServiceUnavailable(p))
            : new Contract.RunsCancelResponse.Ok(RunViews.ToApi(detail));
    }
}

/// <summary>Pauses a deploying run: its current stage finishes, no later stage starts until it is unpaused.</summary>
[OperationHandler]
public sealed class PauseRunHandler(RunService runs, RunPauseService pauses, RunViewService views, IStateDurability durability, IHttpContextAccessor http) : Contract.IRunsPauseHandler
{
    public async Task<Contract.RunsPauseResponse> HandleAsync(Contract.RunsPauseRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var actor = SecretViews.Actor(http.HttpContext?.User);
        var paused = RunViews.Find(runs, id, request.Number).Bind(run => pauses.Pause(run.Id, actor)).Bind(run => views.Get(id, run.Number));
        return (await durability.SavedAsync(paused, cancellationToken)).TryPickProblems(out var problems, out var detail)
            ? RunViews.Fail<Contract.RunsPauseResponse>(problems, p => new Contract.RunsPauseResponse.NotFound(p), p => new Contract.RunsPauseResponse.Conflict(p), p => new Contract.RunsPauseResponse.BadRequest(p), p => new Contract.RunsPauseResponse.ServiceUnavailable(p))
            : new Contract.RunsPauseResponse.Ok(RunViews.ToApi(detail));
    }
}

/// <summary>Lifts a run's pause: it carries on from the stage where it stopped.</summary>
[OperationHandler]
public sealed class UnpauseRunHandler(RunService runs, RunPauseService pauses, RunViewService views, IStateDurability durability) : Contract.IRunsUnpauseHandler
{
    public async Task<Contract.RunsUnpauseResponse> HandleAsync(Contract.RunsUnpauseRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var unpaused = RunViews.Find(runs, id, request.Number).Bind(run => pauses.Unpause(run.Id)).Bind(run => views.Get(id, run.Number));
        return (await durability.SavedAsync(unpaused, cancellationToken)).TryPickProblems(out var problems, out var detail)
            ? RunViews.Fail<Contract.RunsUnpauseResponse>(problems, p => new Contract.RunsUnpauseResponse.NotFound(p), p => new Contract.RunsUnpauseResponse.Conflict(p), p => new Contract.RunsUnpauseResponse.BadRequest(p), p => new Contract.RunsUnpauseResponse.ServiceUnavailable(p))
            : new Contract.RunsUnpauseResponse.Ok(RunViews.ToApi(detail));
    }
}

/// <summary>A new run with the same input on the active version, linked via rerunOf.</summary>
[OperationHandler]
public sealed class RerunRunHandler(RunService runs, RunInputService inputs, RunViewService views, IStateDurability durability, IHttpContextAccessor http) : Contract.IRunsRerunHandler
{
    public async Task<Contract.RunsRerunResponse> HandleAsync(Contract.RunsRerunRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var startedBy = SecretViews.Actor(http.HttpContext?.User);
        var started = RunViews.Find(runs, id, request.Number).Bind(r => inputs.RerunRun(r, startedBy: startedBy)).Bind(outcome => RunViews.ToApi(views, id, outcome));
        return (await durability.SavedAsync(started, cancellationToken)).TryPickProblems(out var problems, out var start)
            ? RunViews.Fail<Contract.RunsRerunResponse>(problems, p => new Contract.RunsRerunResponse.NotFound(p), p => new Contract.RunsRerunResponse.Conflict(p), p => new Contract.RunsRerunResponse.BadRequest(p), p => new Contract.RunsRerunResponse.ServiceUnavailable(p))
            : new Contract.RunsRerunResponse.Ok(start);
    }
}

/// <summary>Keeps completed stages, re-evaluates the rest; the input changes are merged over the stored input (only fields no completed step consumed may change).</summary>
[OperationHandler]
public sealed class ContinueRunHandler(RunService runs, RunInputService inputs, RunViewService views, IStateDurability durability) : Contract.IRunsContinueHandler
{
    public async Task<Contract.RunsContinueResponse> HandleAsync(Contract.RunsContinueRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        var continued = RunViews.Find(runs, id, request.Number)
            .Bind(run => inputs.Continue(run, JsonFields.ToJsonObject(request.Body.Input)))
            .Bind(run => views.Get(id, run.Number));
        return (await durability.SavedAsync(continued, cancellationToken)).TryPickProblems(out var problems, out var detail)
            ? RunViews.Fail<Contract.RunsContinueResponse>(problems, p => new Contract.RunsContinueResponse.NotFound(p), p => new Contract.RunsContinueResponse.Conflict(p), p => new Contract.RunsContinueResponse.BadRequest(p), p => new Contract.RunsContinueResponse.ServiceUnavailable(p))
            : new Contract.RunsContinueResponse.Ok(RunViews.ToApi(detail));
    }
}

[OperationHandler]
public sealed class ListRunAttemptsHandler(RunService runs, AttemptService attempts) : Contract.IRunsAttemptsHandler
{
    public Task<Contract.RunsAttemptsResponse> HandleAsync(Contract.RunsAttemptsRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        return Task.FromResult<Contract.RunsAttemptsResponse>(RunViews.Find(runs, id, request.Number).TryPickProblems(out var problems, out var run)
            ? new Contract.RunsAttemptsResponse.NotFound(ApiProblems.Of([.. problems]))
            : new Contract.RunsAttemptsResponse.Ok(attempts.ListByRun(run.Id)
                .OrderBy(a => a.StepName, StringComparer.Ordinal).ThenBy(a => a.Number).ThenBy(a => a.Id)
                .Paginate(request.Pagination).Map(RunViews.ToApi)));
    }
}

/// <summary>What's running (active) or waiting for input (waiting), on this instance, oldest first, by address.</summary>
[OperationHandler]
public sealed class ListActiveAttemptsHandler(ActiveAttemptQuery query) : Contract.IAttemptsListHandler
{
    public Task<Contract.AttemptsListResponse> HandleAsync(Contract.AttemptsListRequest request, CancellationToken cancellationToken)
    {
        var list = query.List(waitingOnly: request.Status == Contract.AttemptFilter.Waiting);
        return Task.FromResult<Contract.AttemptsListResponse>(new Contract.AttemptsListResponse.Ok(list.Paginate(request.Pagination).Map(RunViews.ToApi)));
    }
}

/// <summary>The contract's view of runs and attempts.</summary>
public static class RunViews
{
    public static Result<Run> Find(RunService runs, Id<Pipeline> pipelineId, int number)
        => runs.TryGetByNumber(pipelineId, number, out var run)
            ? run
            : new NotFoundProblem("Run #{0} not found in pipeline '{1}'.", number, pipelineId);

    /// <summary>The declared variant for the problems' status: 404, 409 and 503 (when declared) or 400.</summary>
    public static T Fail<T>(ResultProblemCollection problems, Func<ApiProblem, T> notFound, Func<ApiProblem, T>? conflict, Func<ApiProblem, T> badRequest, Func<ApiProblem, T>? unavailable = null)
    {
        var problem = ApiProblems.Of([.. problems]);
        return problem.Status switch
        {
            StatusCodes.Status404NotFound => notFound(problem),
            StatusCodes.Status409Conflict when conflict is not null => conflict(problem),
            StatusCodes.Status503ServiceUnavailable when unavailable is not null => unavailable(problem),
            _ => badRequest(problem),
        };
    }

    public static Result<Contract.RunStart> ToApi(RunViewService views, Id<Pipeline> pipelineId, RunStartOutcome outcome) => outcome switch
    {
        RunStartOutcome.Started s => views.Get(pipelineId, s.Run.Number).Map<RunDetail, Contract.RunStart>(d => new Contract.RunStartStarted { Run = ToApi(d) }),
        RunStartOutcome.Deduplicated d => views.Get(pipelineId, d.Existing.Number).Map<RunDetail, Contract.RunStart>(x => new Contract.RunStartDeduplicated { Run = ToApi(x) }),
        _ => new Contract.RunStartQueued(),
    };

    public static Contract.Run ToApi(RunDetail d)
    {
        var r = d.Run;
        return new Contract.Run
        {
            Id = r.Id.Value.Value,
            Number = r.Number,
            Status = PipelineViews.ToApi(r.Status),
            TriggerKind = PipelineViews.ToApi(r.TriggerKind),
            VersionNumber = r.VersionNumber,
            VersionStamp = r.VersionStamp,
            CreatedAt = r.CreatedAt,
            FinishedAt = r.FinishedAt,
            HeldAt = r.HeldAt,
            SupersededByNumber = r.SupersededByNumber,
            RerunOfNumber = r.RerunOfNumber,
            ConfigSnapshot = r.ConfigSnapshot,
            PushSha = r.PushSha,
            Rollback = Rollbacks.RollbackViews.ToApi(r.Rollback),
            PausedAt = r.PausedAt,
            VersionId = d.VersionId.Value.Value,
            CommitSha = d.CommitSha,
            Input = JsonFields.ToDictionary(d.Input),
            Continuable = d.Continuable,
            Stages = [.. d.Stages.Select(ToApi)],
            Config = d.Config,
            Origin = ToApi(d.Trigger),
        };
    }

    public static Contract.RunChanges ToApi(RunChanges c) => new()
    {
        Number = c.Number,
        SinceNumber = c.Since?.Number,
        SinceVersionNumber = c.Since?.VersionNumber,
        SinceConfigSnapshot = c.Since?.ConfigSnapshot,
        Commits = c.Comparison?.Commits.Select(x => new Contract.RunCommit
        {
            Sha = x.Sha,
            Title = x.Title,
            Author = x.Author,
            CommittedAt = x.CommittedAt,
            Url = x.Url,
        }).ToArray(),
        TotalCommits = c.Comparison?.TotalCommits,
        CompareUrl = c.Comparison?.Url,
        CommitsError = c.CommitsError,
    };

    private static Contract.RunOrigin ToApi(RunTrigger? t)
    {
        var o = t?.Origin;
        return new Contract.RunOrigin
        {
            Trigger = t?.Name,
            StartedBy = t?.StartedBy,
            Via = o?.Via,
            PushedAt = o?.PushedAt,
            NoticedAt = o?.NoticedAt,
            ConfigReadyAt = o?.ConfigReadyAt,
            MapStartedAt = o?.MapStartedAt,
            MapFinishedAt = o?.MapFinishedAt,
            Event = o?.Event is { } json ? JsonDocument.Parse(json).RootElement.Clone() : null,
        };
    }

    private static Contract.RunStage ToApi(RunStageView s) => new()
    {
        Index = s.Index,
        SystemName = s.SystemName,
        DisplayName = s.DisplayName,
        When = [.. s.When.Select(c => new Contract.RunStageCondition { Field = c.Field, Values = c.Values })],
        Steps = [.. s.Steps.Select(ToApi)],
    };

    private static Contract.RunStep ToApi(RunStepView s) => new()
    {
        Name = s.Name,
        StepVersion = s.StepVersion,
        Status = s.Status,
        Reason = s.Reason,
        AttemptCount = s.AttemptCount,
        LatestAttempt = s.LatestAttempt,
        SucceededAttempt = s.SucceededAttempt,
        StartedAt = s.StartedAt,
        FinishedAt = s.FinishedAt,
        Blocked = s.Blocked,
        Phases = s.Phases is null ? null : StepViews.ToApi(s.Phases),
        WaitingFor = s.WaitingFor,
        Links = ToApi(s.Links),
        Cells = s.Cells?.Select(ToApi).ToArray(),
    };

    private static Contract.RunStepCell ToApi(RunCellView c) => new()
    {
        Name = c.Name,
        Cell = c.Cell.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal),
        Status = c.Status,
        Reason = c.Reason,
        AttemptCount = c.AttemptCount,
        LatestAttempt = c.LatestAttempt,
        SucceededAttempt = c.SucceededAttempt,
        StartedAt = c.StartedAt,
        FinishedAt = c.FinishedAt,
        Phases = c.Phases is null ? null : StepViews.ToApi(c.Phases),
        Links = ToApi(c.Links),
    };

    public static Contract.Attempt ToApi(Attempt a) => new()
    {
        Id = a.Id.Value.Value,
        PipelineId = a.PipelineId.Value.Value,
        RunId = a.RunId.Value.Value,
        RunNumber = a.RunNumber,
        StepName = a.StepName,
        Number = a.Number,
        Status = ToApi(a.Status),
        CreatedAt = a.CreatedAt,
        InputHash = a.InputHash,
        Output = a.Output is null ? null : new Contract.AttemptOutput { Key = a.Output.Key, Json = a.Output.Json },
        Input = a.Input,
        Timings = a.Timings is null ? null : ToApi(a.Timings),
        Answers = a.Answers?.ToDictionary(x => x.Key, x => new Contract.ExternalAnswer
        {
            Value = x.Value.Value,
            AnsweredBy = x.Value.AnsweredBy,
            AnsweredAt = x.Value.AnsweredAt,
            Source = x.Value.Source,
        }),
        Links = ToApi(a.Links),
        Image = a.Image,
    };

    public static Contract.AttemptLink[]? ToApi(IReadOnlyList<AttemptLink>? links)
        => links is null ? null : [.. links.Select(l => new Contract.AttemptLink { Url = l.Url, Label = l.Label })];

    public static Contract.AttemptStatus ToApi(AttemptStatus s) => s switch
    {
        AttemptStatus.Waiting x => new Contract.AttemptStatusWaiting { Since = x.Since },
        AttemptStatus.Scheduled x => new Contract.AttemptStatusScheduled { SubmissionAttempts = x.SubmissionAttempts },
        AttemptStatus.InProgress x => new Contract.AttemptStatusInProgress { StartedAt = x.StartedAt },
        AttemptStatus.Succeeded x => new Contract.AttemptStatusSucceeded { StartedAt = x.StartedAt, FinishedAt = x.FinishedAt },
        AttemptStatus.Failed x => new Contract.AttemptStatusFailed { StartedAt = x.StartedAt, FinishedAt = x.FinishedAt, Reason = x.Reason },
        AttemptStatus.Skipped x => new Contract.AttemptStatusSkipped { Reason = x.Reason, StartedAt = x.StartedAt, FinishedAt = x.FinishedAt },
        AttemptStatus.Cancelled x => new Contract.AttemptStatusCancelled { StartedAt = x.StartedAt, CancelledAt = x.CancelledAt, Reason = x.Reason },
        AttemptStatus.Obsolete x => new Contract.AttemptStatusObsolete { SupersedingAttemptId = x.SupersedingAttemptId.Value.Value },
        _ => throw new UnreachableException(),
    };

    internal static Contract.AttemptTimings ToApi(AttemptTimings t) => new()
    {
        PodCreatedAt = t.PodCreatedAt,
        InitStartedAt = t.InitStartedAt,
        InitFinishedAt = t.InitFinishedAt,
        StepStartedAt = t.StepStartedAt,
        StepFinishedAt = t.StepFinishedAt,
        ObservedAt = t.ObservedAt,
    };

    public static Contract.ActiveAttempt ToApi(ActiveAttempt a) => new()
    {
        Id = a.Id.Value.Value,
        PipelineId = a.PipelineId.Value.Value,
        PipelineName = a.PipelineName,
        Run = a.Run,
        Step = a.Step,
        Attempt = a.Attempt,
        Status = a.Status,
        CreatedAt = a.CreatedAt,
        StartedAt = a.StartedAt,
    };

    public static Contract.StepFiles ToApi(AttemptFilesResponse f) => new()
    {
        Run = f.Run,
        Step = f.Step,
        Attempt = f.Attempt,
        Files = [.. f.Files.Select(e => new Contract.StepFile { Path = e.Path, Size = e.Size, LastModified = e.LastModified })],
    };

    public static Contract.CriticalPathReport ToApi(CriticalPathReport r) => new()
    {
        From = r.From,
        To = r.To,
        Runs = [.. r.Runs.Select(ToApi)],
        Steps = [.. r.Steps.Select(s => new Contract.CriticalPathStep
        {
            Step = s.Step,
            Runs = s.Runs,
            Seconds = s.Seconds,
            Share = s.Share,
            AverageSeconds = s.AverageSeconds,
            WaitSeconds = s.WaitSeconds,
            RunNumbers = s.RunNumbers,
            OverheadSeconds = s.OverheadSeconds,
        })],
        Skipped = [.. r.Skipped.Select(s => new Contract.CriticalPathSkip { Number = s.Number, Reason = s.Reason })],
        TotalSeconds = r.TotalSeconds,
        AverageSeconds = r.AverageSeconds,
    };

    private static Contract.CriticalPathRun ToApi(CriticalPathRun r) => new()
    {
        Number = r.Number,
        Status = PipelineViews.ToApi(r.Status),
        VersionNumber = r.VersionNumber,
        VersionStamp = r.VersionStamp,
        Seconds = r.Seconds,
        IdleSeconds = r.IdleSeconds,
        InputSeconds = r.InputSeconds,
        Path = [.. r.Path.Select(p => new Contract.CriticalPathStage
        {
            Stage = p.Stage,
            Step = p.Step,
            Attempts = p.Attempts,
            Seconds = p.Seconds,
            WaitSeconds = p.WaitSeconds,
            ActiveSeconds = p.ActiveSeconds,
        })],
        Notes = r.Notes,
        ActiveSeconds = r.ActiveSeconds,
        Lead = r.Lead is null ? null : new Contract.CriticalPathLead
        {
            Seconds = r.Lead.Seconds,
            Via = r.Lead.Via,
            Detect = r.Lead.Detect,
            Check = r.Lead.Check,
            Map = r.Lead.Map,
            Start = r.Lead.Start,
        },
    };
}
