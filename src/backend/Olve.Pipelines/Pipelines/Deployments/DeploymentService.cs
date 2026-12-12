using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.Shared.Problems;
using Olve.Utilities.Paginations;

namespace Olve.Pipelines.Pipelines.Deployments;

/// <summary>
/// Records every attempt of a step that declares <c>env</c> that starts deploying (the env is read from the run's
/// effective plan, so a step in a <c>select</c> case is judged by the case the run took), and how it ends; answers what
/// each environment runs now, what state it is in and what it ran before.
/// </summary>
public class DeploymentService(
    EntityStore<Deployment> store,
    RunService runs,
    RunPlanCache plans,
    PipelineService pipelines,
    PipelineActivationService activations,
    ILogger<DeploymentService> logger)
{
    public const int DefaultHistoryLimit = 20;
    public const int MaxHistoryLimit = 500;

    public static readonly string LimitRule = $"limit must be an integer from 1 to {MaxHistoryLimit}.";
    public const string OffsetRule = "offset must be an integer from 0 up.";
    public const string ViewRule = "view must be full or summary.";

    /// <summary>What is wrong with a history slice request that <see cref="OffsetPagination.Validate"/> refused, per field.</summary>
    public static IReadOnlyList<ResultProblem> PagingProblems(OffsetPagination page)
    {
        var problems = new List<ResultProblem>();
        if (page.Offset < 0) problems.Add(ValidationProblem.ForField("offset", OffsetRule));
        if (page.Limit is < 1 or > MaxHistoryLimit) problems.Add(ValidationProblem.ForField("limit", LimitRule));
        return problems;
    }

    /// <summary>
    /// Follows an attempt of a deploy step: it starts deploying when it goes InProgress past its preflight (a preflight
    /// only checks, so it never touches the env), and its record then takes the outcome it ends with. A success is
    /// recorded whatever came before. An attempt that ends before it started deploying (launch failure, a cancel while
    /// scheduled or waiting, a failed preflight) records nothing; a handler that skips after it started deployed nothing,
    /// so its record is dropped.
    /// </summary>
    public void HandleAttemptChanged(Attempt before, Attempt after)
    {
        var wasDeploying = IsDeploying(before);
        if (IsDeploying(after))
        {
            if (!wasDeploying || !store.TryGet(Deployment.IdOf(after.Id), out _))
                Record(after, DeploymentOutcome.InProgress);
            return;
        }

        var id = Deployment.IdOf(after.Id);
        var known = store.TryGet(id, out var existing);
        if (after.Status is AttemptStatus.Succeeded)
        {
            if (!known || existing!.Outcome is not DeploymentOutcome.Succeeded and not null)
                Record(after, DeploymentOutcome.Succeeded, existing);
            return;
        }

        if (!after.Status.IsTerminal() || !(wasDeploying || known && existing!.Outcome is DeploymentOutcome.InProgress))
            return;
        if (after.Status is AttemptStatus.Skipped)
        {
            if (known)
                _ = store.Delete(id);
            return;
        }

        Record(after, OutcomeOf(after.Status), existing);
    }

    /// <summary>The attempt runs its step's Job, past any preflight.</summary>
    private static bool IsDeploying(Attempt attempt) => attempt.Status is AttemptStatus.InProgress && !attempt.InPreflight;

    /// <summary>How a terminal, non-succeeded attempt that had started deploying ended.</summary>
    public static DeploymentOutcome OutcomeOf(AttemptStatus status) => status switch
    {
        AttemptStatus.Succeeded => DeploymentOutcome.Succeeded,
        AttemptStatus.Failed { } failed when AttemptFailures.KindOf(failed) is AttemptFailureKind.JobLost or AttemptFailureKind.Evicted
            => DeploymentOutcome.Lost,
        AttemptStatus.Failed => DeploymentOutcome.Failed,
        AttemptStatus.InProgress => DeploymentOutcome.InProgress,
        _ => DeploymentOutcome.Cancelled,
    };

    private void Record(Attempt attempt, DeploymentOutcome outcome, Deployment? existing = null)
    {
        if (!runs.TryGet(attempt.RunId, out var run))
            return;
        if (plans.ForRun(run).TryPickProblems(out var problems, out var plan))
        {
            logger.LogProblems(LogLevel.Warning, problems,
                "Could not read the plan of run #{RunNumber} of pipeline '{PipelineName}' ('{PipelineId}') to record a deployment of step '{StepName}'",
                run.Number, NameOf(run.PipelineId), run.PipelineId, attempt.StepName);
            return;
        }
        if (!plan.TryGetStep(attempt.StepName, out var stage, out var step) || step.Env is not { } env)
            return;

        var startedAt = existing?.StartedAt ?? attempt.StartedAt();
        var deployedAt = outcome is DeploymentOutcome.InProgress
            ? startedAt ?? attempt.CreatedAt
            : attempt.FinishedAt() ?? startedAt ?? attempt.CreatedAt;
        var deployment = new Deployment(
            Deployment.IdOf(attempt.Id),
            run.PipelineId,
            env,
            attempt.StepName,
            run.Id,
            run.Number,
            run.VersionStamp,
            attempt.Id,
            attempt.Number,
            run.VersionId,
            run.VersionNumber,
            run.ConfigSnapshot,
            Deployment.CommitOf(attempt.Input, PushShaOf(run)),
            attempt.Input,
            attempt.Output?.Json,
            attempt.Links,
            deployedAt,
            stage.Stage.Id,
            stage.Stage.SystemName,
            stage.Stage.DisplayName,
            outcome,
            startedAt);
        store.Set(deployment);
        if (outcome is DeploymentOutcome.Succeeded)
            logger.LogInformation(
                "Recorded deployment of {Env} by step '{StepName}' in run #{RunNumber} (attempt {AttemptNumber}) of pipeline '{PipelineName}' ('{PipelineId}')",
                env, attempt.StepName, run.Number, attempt.Number, NameOf(run.PipelineId), run.PipelineId);
        else
            logger.LogInformation(
                "Recorded deploy attempt of {Env} by step '{StepName}' in run #{RunNumber} (attempt {AttemptNumber}) of pipeline '{PipelineName}' ('{PipelineId}'): {Outcome}",
                env, attempt.StepName, run.Number, attempt.Number, NameOf(run.PipelineId), run.PipelineId, outcome);
    }

    /// <summary>
    /// The branch head the run's push trigger fired for. A rerun (<c>pl run rerun</c>) is a manual run, so it takes the
    /// pushed head of the run it re-runs, as long as its input is the same (a changed input may name another commit).
    /// </summary>
    private string? PushShaOf(Run run)
    {
        var seen = new HashSet<Id<Run>>();
        while (run.Trigger.Origin?.PushSha is null && run.RerunOf is { } of && seen.Add(run.Id)
               && runs.TryGet(of, out var original) && original.Input == run.Input)
            run = original;
        return run.Trigger.Origin?.PushSha;
    }

    private string NameOf(Id<Pipeline> id) => pipelines.TryGet(id, out var p) ? p.Name : "(unknown)";

    public void HandleRunDeleted(Run run)
    {
        foreach (var deployment in ListByRun(run.Id))
            _ = store.Delete(deployment.Id);
    }

    public IReadOnlyList<Deployment> ListByRun(Id<Run> runId) => store.List().Where(d => d.RunId == runId).ToList();

    /// <summary>
    /// The newest successful deployment of each (pipeline, env, step), by when it finished: what each environment runs
    /// now, as far as the service knows (<see cref="Environments"/> says whether a newer attempt put that in doubt). A
    /// step the pipeline's active version no longer deploys to that env (renamed, removed, moved to another env or no
    /// longer declaring one) runs nothing there now, so its old records are left out.
    /// </summary>
    public IReadOnlyList<Deployment> Current(Id<Pipeline>? pipelineId = null) =>
        Environments(pipelineId).Where(e => e.LastSucceeded is not null).Select(e => e.LastSucceeded!).ToList();

    /// <summary>
    /// The newest attempt of each (pipeline, env, step) that did not succeed and is newer than its last success (the
    /// environment's state is not <see cref="EnvironmentState.Ok"/>): what rollback must see was attempted.
    /// </summary>
    public IReadOnlyList<Deployment> Attempted(Id<Pipeline>? pipelineId = null) =>
        Environments(pipelineId).Where(e => e.Attempted is not null).Select(e => e.Attempted!).ToList();

    /// <summary>
    /// Each (pipeline, env, step) with a record, its state, last success and newer attempt; steps the active version no
    /// longer deploys there are left out (see <see cref="Current(Id{Pipeline}?)"/>).
    /// </summary>
    public IReadOnlyList<EnvironmentView> Environments(Id<Pipeline>? pipelineId = null)
    {
        var steps = new Dictionary<Id<Pipeline>, IReadOnlySet<(string Step, string Env)>?>();
        IReadOnlySet<(string Step, string Env)>? StepsOf(Id<Pipeline> id)
        {
            if (steps.TryGetValue(id, out var known)) return known;
            IReadOnlySet<(string Step, string Env)>? names = null;
            if (activations.TryGet(id, out var activation) && activation is PipelineActivation.Active active
                && !plans.Get(active.VersionId).TryPickProblems(out _, out var plan))
                names = ManifestSteps.Deploys(plan.Manifest.Stages);
            return steps[id] = names;
        }

        return Environments(store.List(), pipelineId)
            .Where(e => StepsOf(e.Newest.PipelineId) is not { } names || names.Contains((e.Newest.StepName, e.Newest.Env)))
            .ToList();
    }

    /// <summary>
    /// The stage a deployment's step ran in: as recorded, else (a record from before stages had ids) worked out from its
    /// run's plan; null when neither is known (the run's version is gone).
    /// </summary>
    public Stage? StageOf(Deployment deployment)
    {
        if (deployment.StageId is { } id)
            return new Stage(id, "", deployment.StageName, deployment.StageDisplayName);
        if (!runs.TryGet(deployment.RunId, out var run) || plans.ForRun(run).TryPickProblems(out _, out var plan))
            return null;
        return plan.TryGetStep(deployment.StepName, out var stage, out _) ? stage.Stage : null;
    }

    /// <summary>The newest successful deployment of each (pipeline, env, step), whatever the active version deploys.</summary>
    public static IReadOnlyList<Deployment> Current(IEnumerable<Deployment> deployments, Id<Pipeline>? pipelineId = null) =>
        Environments(deployments, pipelineId).Where(e => e.LastSucceeded is not null).Select(e => e.LastSucceeded!).ToList();

    /// <summary>Each (pipeline, env, step) with a record, whatever the active version deploys.</summary>
    public static IReadOnlyList<EnvironmentView> Environments(IEnumerable<Deployment> deployments, Id<Pipeline>? pipelineId = null) =>
        deployments
            .Where(d => pipelineId is null || d.PipelineId == pipelineId)
            .GroupBy(d => (d.PipelineId, d.Env, d.StepName))
            .Select(g => EnvironmentView.Of(Newest(g)))
            .ToList();

    /// <summary>Records newest first: by when they finished (a running one by when it started), then by run.</summary>
    private static IReadOnlyList<Deployment> Newest(IEnumerable<Deployment> deployments) =>
        deployments.OrderByDescending(d => d.DeployedAt).ThenByDescending(d => d.RunNumber).ThenByDescending(d => d.AttemptNumber).ToList();

    /// <summary>
    /// A slice of the environment's deploy attempts of a pipeline, succeeded or not, newest first by when they started
    /// deploying (<see cref="ByStart"/>), so a record keeps its place when it finishes.
    /// </summary>
    public Slice<Deployment> History(Id<Pipeline> pipelineId, string env, OffsetPagination page) =>
        ByStart(store.List().Where(d => d.PipelineId == pipelineId && d.Env == env)).Paginate(page);

    /// <summary>
    /// Records newest first by when they started deploying, then by run, attempt and id. A record from before starts
    /// were recorded has only its finish time, which never changes either.
    /// </summary>
    public static IReadOnlyList<Deployment> ByStart(IEnumerable<Deployment> deployments) =>
        deployments
            .OrderByDescending(d => d.StartedAt ?? d.DeployedAt)
            .ThenByDescending(d => d.RunNumber)
            .ThenByDescending(d => d.AttemptNumber)
            .ThenBy(d => d.Id.Value.Value)
            .ToList();
}

/// <summary>
/// One deploy step's environment: its newest record, its last success, and the state the newest says it is in.
/// </summary>
/// <param name="Newest">The newest attempt, succeeded or not.</param>
/// <param name="LastSucceeded">The newest successful deployment; null when the step never deployed there successfully.</param>
public sealed record EnvironmentView(Deployment Newest, Deployment? LastSucceeded)
{
    public EnvironmentState State => Newest.EffectiveOutcome switch
    {
        DeploymentOutcome.Succeeded => EnvironmentState.Ok,
        DeploymentOutcome.InProgress => EnvironmentState.Deploying,
        _ => EnvironmentState.Unknown,
    };

    /// <summary>The newest attempt when it did not succeed: newer than <see cref="LastSucceeded"/>.</summary>
    public Deployment? Attempted => Newest.Succeeded ? null : Newest;

    /// <summary>What a row shows: the last success, else the newest attempt.</summary>
    public Deployment Shown => LastSucceeded ?? Newest;

    /// <param name="newestFirst">One (pipeline, env, step)'s records, newest first; not empty.</param>
    public static EnvironmentView Of(IReadOnlyList<Deployment> newestFirst) =>
        new(newestFirst[0], newestFirst.FirstOrDefault(d => d.Succeeded));
}
