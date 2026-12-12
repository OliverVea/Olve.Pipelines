using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Deployments;

/// <summary>
/// Records a deployment when an attempt of a step that declares <c>env</c> succeeds (the env is read from the run's
/// effective plan, so a step in a <c>select</c> case is judged by the case the run took), and answers what each
/// environment runs now and what it ran before.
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

    public void HandleAttemptSucceeded(Attempt attempt)
    {
        if (attempt.Status is not AttemptStatus.Succeeded succeeded || store.TryGet(Deployment.IdOf(attempt.Id), out _))
            return;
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
            succeeded.FinishedAt,
            stage.Stage.Id,
            stage.Stage.SystemName,
            stage.Stage.DisplayName);
        store.Set(deployment);
        logger.LogInformation(
            "Recorded deployment of {Env} by step '{StepName}' in run #{RunNumber} (attempt {AttemptNumber}) of pipeline '{PipelineName}' ('{PipelineId}')",
            env, attempt.StepName, run.Number, attempt.Number, NameOf(run.PipelineId), run.PipelineId);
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
    /// The newest deployment of each (pipeline, env, step), by when it finished: what each environment runs now. A step
    /// the pipeline's active version no longer deploys to that env (renamed, removed, moved to another env or no longer
    /// declaring one) runs nothing there now, so its old record is left out.
    /// </summary>
    public IReadOnlyList<Deployment> Current(Id<Pipeline>? pipelineId = null)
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

        return Current(store.List(), pipelineId)
            .Where(d => StepsOf(d.PipelineId) is not { } names || names.Contains((d.StepName, d.Env)))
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

    public static IReadOnlyList<Deployment> Current(IEnumerable<Deployment> deployments, Id<Pipeline>? pipelineId = null) =>
        deployments
            .Where(d => pipelineId is null || d.PipelineId == pipelineId)
            .GroupBy(d => (d.PipelineId, d.Env, d.StepName))
            .Select(g => g.OrderByDescending(d => d.DeployedAt).ThenByDescending(d => d.RunNumber).First())
            .ToList();

    /// <summary>The environment's deployments of a pipeline, newest first.</summary>
    public IReadOnlyList<Deployment> History(Id<Pipeline> pipelineId, string env, int limit) =>
        store.List()
            .Where(d => d.PipelineId == pipelineId && d.Env == env)
            .OrderByDescending(d => d.DeployedAt).ThenByDescending(d => d.RunNumber)
            .Take(limit)
            .ToList();
}
