using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>What a rollback does with a unit (a step or a matrix cell).</summary>
public enum RollbackStepAction
{
    /// <summary>Before the cut: the target's output is reused.</summary>
    Reuse,

    /// <summary>The target's input leaves the step out.</summary>
    Excluded,

    /// <summary>The target ran the step: it runs again.</summary>
    Rerun,

    /// <summary>The target ran the step and the step has a rollback action: the action runs.</summary>
    RollbackAction,

    /// <summary>The target never ran the step: it runs for the first time.</summary>
    FirstRun,
}

/// <param name="Publishes">A step with a rollback action that the target never ran: it publishes for the first time.</param>
public sealed record RollbackPreviewStep(string Unit, PlanStage Stage, RollbackStepAction Action, bool Publishes = false);

/// <summary>
/// A rollback that passed every check: build <see cref="Target"/> deployed again from <see cref="CutStage"/> on, in the
/// active version's plan under today's config.
/// </summary>
/// <param name="Pauses">The Running builds the rollback pauses, each at the highest stage it started.</param>
public sealed record RollbackPlan(
    PipelineVersion Version,
    RunPlan Plan,
    PlanStage CutStage,
    StageRef Cut,
    Run Target,
    IReadOnlyList<RollbackPreviewStep> Steps,
    IReadOnlyList<(Run Run, int Stage)> Pauses)
{
    public IReadOnlyList<string> Actions =>
        [.. Steps.Where(s => s.Action is RollbackStepAction.RollbackAction).Select(s => s.Unit)];
}

/// <summary>
/// Checks a rollback until a stage to a build and works out what it does; the preview and the rollback itself both go
/// through <see cref="Plan"/>, so they refuse alike.
/// <list type="bullet">
/// <item><b>Plan:</b> the active version with today's config. A build of an older version is refused.</item>
/// <item><b>Eligible build:</b> finished (not Running), not a rollback run, its input includes the cut stage, and every
/// unit before the cut has a latest attempt that succeeded or was skipped, or is excluded by the build's input.</item>
/// <item><b>From the cut on:</b> a unit the build ran successfully runs its rollback action when its step has one, else
/// it runs again; a unit the build never ran runs for the first time.</item>
/// <item><b>Pauses:</b> every other Running build that started a stage at or after the cut (found in its own plan).</item>
/// </list>
/// Stateless query (transient).
/// </summary>
public class RollbackPlanner(
    RunService runs,
    AttemptService attempts,
    RunPlanCache plans,
    PipelineVersionService versions,
    PipelineActivationService activations,
    ConfigSnapshotService snapshots)
{
    public Result<RollbackPlan> Plan(Id<Pipeline> pipelineId, string untilStage, int build)
    {
        if (Cut(pipelineId, untilStage).TryPickProblems(out var cutProblems, out var resolved))
            return cutProblems;
        var (version, plan, cutStage) = resolved;

        if (!runs.TryGetByNumber(pipelineId, build, out var target))
            return ValidationProblem.ForField("build", "Run #{0} not found.", build);
        if (Refusal(target, version, plan, cutStage) is { } refusal)
            return refusal;
        if (string.IsNullOrEmpty(version.BinaryKey))
            return new ConflictProblem("The compiled pipeline version {0} of build #{1} is gone.", version.Number, build);

        var input = ParseInput(target);
        var steps = new List<RollbackPreviewStep>();
        foreach (var stage in plan.Stages)
            foreach (var unit in stage.Units)
            {
                var action = stage.EvaluateWhen(input) is not null ? RollbackStepAction.Excluded
                    : stage.Index < cutStage.Index ? RollbackStepAction.Reuse
                    : !attempts.TryGetLatestSucceeded(target.Id, unit.Name, out _) ? RollbackStepAction.FirstRun
                    : unit.Step.RollbackAction ? RollbackStepAction.RollbackAction
                    : RollbackStepAction.Rerun;
                steps.Add(new RollbackPreviewStep(unit.Name, stage, action, action is RollbackStepAction.FirstRun && unit.Step.RollbackAction));
            }

        var cut = StageRef.Of(cutStage.Stage, version, cutStage.Steps.Select(s => s.Name));
        return new RollbackPlan(version, plan, cutStage, cut, target, steps, Pauses(pipelineId, cut));
    }

    /// <summary>The builds a rollback until <paramref name="untilStage"/> can deploy, newest first.</summary>
    public Result<IReadOnlyList<Run>> Candidates(Id<Pipeline> pipelineId, string untilStage)
    {
        if (Cut(pipelineId, untilStage).TryPickProblems(out var problems, out var resolved))
            return problems;
        var (version, plan, cutStage) = resolved;
        return Result.Success<IReadOnlyList<Run>>(
            [.. runs.ListByPipeline(pipelineId).Where(r => Refusal(r, version, plan, cutStage) is null).OrderByDescending(r => r.Number)]);
    }

    /// <summary>The pipeline's running rollback run, if any.</summary>
    public Run? Running(Id<Pipeline> pipelineId) =>
        runs.ListByPipeline(pipelineId).Where(r => r.Rollback is not null && r.Status is RunStatus.Running).MaxBy(r => r.Number);

    private Result<(PipelineVersion Version, RunPlan Plan, PlanStage CutStage)> Cut(Id<Pipeline> pipelineId, string untilStage)
    {
        if (string.IsNullOrWhiteSpace(untilStage))
            return ValidationProblem.ForField("untilStage", "Name the stage to roll back until (its systemName or id).");
        if (!activations.TryGet(pipelineId, out var activation))
            return new ConflictProblem("The pipeline has no active version.");
        if (activation is not PipelineActivation.Active active)
            return new ConflictProblem("The pipeline is switching versions; roll back once the switch completes.");
        if (!versions.TryGet(active.VersionId, out var version))
            return new ConflictProblem("The active version {0} is gone.", active.VersionNumber);
        if (plans.ForCurrentConfig(version.Id, snapshots).TryPickProblems(out var planProblems, out var plan))
            return planProblems;
        if (RollbackCut.Resolve(plan, untilStage) is not { } cutStage)
            return ValidationProblem.ForField("untilStage", "Version {0} has no stage '{1}' (a stage's systemName or id).", version.Number, untilStage);
        return (version, plan, cutStage);
    }

    /// <summary>Why <paramref name="build"/> can't be deployed from <paramref name="cutStage"/> on, or null.</summary>
    private ResultProblem? Refusal(Run build, PipelineVersion version, RunPlan plan, PlanStage cutStage)
    {
        if (build.Rollback is { } rollback)
            return new ConflictProblem("Run #{0} is a rollback run, not a build: name the build it deployed, #{1}.", build.Number, rollback.TargetRunNumber);
        if (build.Status is RunStatus.Running)
            return new ConflictProblem("Build #{0} is still running; a rollback deploys a finished build.", build.Number);
        if (build.VersionId != version.Id)
            return new ConflictProblem("Build #{0} ran on pipeline version {1}; a rollback deploys a build of the active version {2}.",
                build.Number, build.VersionNumber, version.Number);

        var input = ParseInput(build);
        if (cutStage.EvaluateWhen(input) is { } excluded)
            return new ConflictProblem("Build #{0} doesn't include stage '{1}': {2}.", build.Number, NameOf(cutStage), excluded);
        foreach (var stage in plan.Stages.Where(s => s.Index < cutStage.Index && s.EvaluateWhen(input) is null))
            foreach (var unit in stage.Units)
            {
                var latest = attempts.ListForStep(build.Id, unit.Name).LastOrDefault();
                if (latest?.Status is AttemptStatus.Succeeded && unit.Step.Output is not null && latest.Output is null)
                    return new ConflictProblem("The output of step '{0}' in build #{1} is gone.", unit.Name, build.Number);
                if (latest?.Status is AttemptStatus.Succeeded or AttemptStatus.Skipped)
                    continue;
                return new ConflictProblem("Build #{0} didn't finish step '{1}' before stage '{2}': {3}.",
                    build.Number, unit.Name, NameOf(cutStage), latest is null ? "it never ran" : $"it is {latest.Status.Discriminator()}");
            }
        return null;
    }

    /// <summary>Every other Running build that started a stage at or after the cut, with the highest stage it started.</summary>
    private List<(Run Run, int Stage)> Pauses(Id<Pipeline> pipelineId, StageRef cut)
    {
        var pauses = new List<(Run, int)>();
        foreach (var run in runs.ListByPipeline(pipelineId).Where(r => r.Status is RunStatus.Running && r.Rollback is null).OrderBy(r => r.Number))
        {
            if (plans.ForRun(run).TryPickProblems(out _, out var plan) || RollbackCut.IndexIn(plan, cut) is not (var cutIndex and >= 0))
                continue;
            var started = attempts.ListByRun(run.Id)
                .Where(a => a.Status is not AttemptStatus.Obsolete && !a.IsSchedulerSkip())
                .Select(a => plan.TryGetUnit(a.StepName, out var stage, out _) ? stage.Index : -1)
                .DefaultIfEmpty(-1)
                .Max();
            if (started >= cutIndex)
                pauses.Add((run, started));
        }
        return pauses;
    }

    public static string NameOf(PlanStage stage) => stage.Stage.SystemName ?? stage.Stage.Id.Value.Value.ToString("D");

    private static System.Text.Json.JsonElement ParseInput(Run run) =>
        StageScheduler.TryParseInput(run.Input, out var input) ? input : default;
}
