using System.Text.Json;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.Shared;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.Pipelines.Scheduling;

/// <summary>
/// Explicit reruns and continues within a run. All require the run to be pinned to the
/// pipeline's Active version: after a switch, old runs are un-continuable (re-trigger instead).
/// <list type="bullet">
/// <item><see cref="RerunStep"/> adds an attempt of one step (or matrix cell) with the same pinned version and the
/// current pool input. Allowed when the run has finished, or the step's latest attempt failed or was
/// cancelled (the run is then still at that stage's barrier). <b>Rerun only</b> on a finished run leaves
/// the run's status alone; <b>rerun and continue</b> re-opens it, and the scheduler re-evaluates every
/// later stage against the latest successful attempts (steps whose input changed run again). In a run
/// that is still Running, a rerun always behaves as continue (the barrier picks it up).</item>
/// <item><see cref="ContinueRun"/> re-opens a run with a changed input, keeping completed stages and
/// re-evaluating <c>when</c> for the rest. A field may change only if no completed step consumed it:
/// consumed = the <c>input.*</c> refs of every completed step's mappings (<c>{ref:"input"}</c> = all
/// fields) plus the <c>when</c> fields enclosing it.</item>
/// </list>
/// Continuing also retries the not-yet-completed stages' failed/cancelled steps (via <see cref="Run.ResumedAt"/>).
/// Both are refused while the pipeline is disabled: they start new work.
/// </summary>
public class RunContinuationService(
    RunService runs,
    AttemptService attempts,
    RunPlanCache plans,
    StepBlockService blocks,
    PipelineActivationService activations,
    StageScheduler scheduler,
    RunSchedulingLock schedulingLock,
    PipelineAvailabilityService availability,
    AttachmentStore<Pipeline, Rollbacks.PipelineRollbackBlock> rollbackBlocks,
    ILogger<RunContinuationService> logger)
{
    /// <summary>
    /// Reruns one step, or one cell of a matrix step by its cell name. A matrix step's own name reruns every cell
    /// (each checked first, so a refusal schedules nothing); the first cell's new attempt is returned.
    /// </summary>
    public Result<Attempt> RerunStep(Id<Run> runId, string stepName, bool continueAfter) => schedulingLock.Run<Result<Attempt>>(() =>
    {
        if (!runs.TryGet(runId, out var run))
            return new NotFoundProblem("Run '{0}' not found.", runId);
        if (run.Rollback is not null)
            return new ConflictProblem("Run #{0} is a rollback run; `pl rollback <pipeline> --continue` resumes a failed or cancelled one.", run.Number);
        if (availability.EnsureEnabled(run.PipelineId).TryPickProblems(out var disabled))
            return disabled;
        if (RequireActiveVersion(run) is { } versionProblem)
            return versionProblem;
        if (plans.ForRun(run).TryPickProblems(out var planProblems, out var plan))
            return planProblems;

        PlanStage? stage;
        IReadOnlyList<PlanUnit> units;
        if (plan.TryGetUnit(stepName, out stage, out var unit))
            units = [unit];
        else if (plan.TryGetStep(stepName, out stage, out var matrixStep) && matrixStep.Matrix is not null)
            units = [.. stage.Units.Where(u => ReferenceEquals(u.Step, matrixStep))];
        else
            return new NotFoundProblem("Run #{0} has no step '{1}'.", run.Number, stepName);

        var step = units[0].Step;
        if (blocks.IsBlocked(run.PipelineId, step.Name))
            return new ConflictProblem("Step '{0}' is blocked; unblock it first.", step.Name);
        // Nothing is promoted into a cut a rollback blocked, not even by rerunning a step of an older run.
        if (run.Rollback is null && rollbackBlocks.TryGet(run.PipelineId, out var rollbackBlock)
            && Rollbacks.RollbackCut.IndexIn(plan, rollbackBlock.Cut) is var cutIndex and >= 0 && stage.Index >= cutIndex)
            return new ConflictProblem("Step '{0}' is at or after stage '{1}', which a rollback blocked; `pl unblock` first.",
                step.Name, rollbackBlock.Cut.Name);

        foreach (var name in units.Select(u => u.Name))
        {
            var stepAttempts = attempts.ListForStep(run.Id, name);
            if (stepAttempts.Any(a => a.Status.IsActive()))
                return new ConflictProblem("Step '{0}' already has an active attempt in run #{1}.", name, run.Number);

            var latest = stepAttempts.LastOrDefault();
            if (run.Status is RunStatus.Running && latest?.Status is not (Failed or Cancelled))
                return new ConflictProblem("Step '{0}' can be rerun only once run #{1} has finished or the step's latest attempt failed.", name, run.Number);
        }
        if (continueAfter && run.Status is RunStatus.Superseded)
            return new ConflictProblem("Run #{0} was superseded by a newer run and cannot be continued.", run.Number);

        if (!StageScheduler.TryParseInput(run.Input, out var input))
            return new ResultProblem("Run #{0} has malformed input.", run.Number);

        switch (StageScheduler.Decide(stage, step, new RunPool(run.Id, input, plan, attempts)))
        {
            case StepDecision.Excluded excluded:
                return new ConflictProblem("Step '{0}' is not part of run #{1} ({2}).", stepName, run.Number, excluded.Reason);
            case StepDecision.Skip skip:
                return new ConflictProblem("Step '{0}' cannot run in run #{1}: {2}.", stepName, run.Number, skip.Reason);
            case StepDecision.Fail fail:
                return new ConflictProblem("Step '{0}' cannot run in run #{1}: {2}.", stepName, run.Number, fail.Reason);
            case StepDecision.Schedule schedule:
                if (continueAfter && run.Status.IsTerminal() && runs.Reopen(run.Id).TryPickProblems(out var reopenProblems))
                    return reopenProblems;

                Attempt? first = null;
                foreach (var name in units.Select(u => u.Name))
                {
                    if (attempts.Schedule(run.Id, name, schedule.Hash, schedule.Json, awaitsInput: step.ExternalInputs.Count > 0,
                            links: WaitingLinks.For(step, schedule.Json, run, name, logger), preflight: step.Preflight)
                        .TryPickProblems(out var problems, out var attempt))
                        return problems;
                    first ??= attempt;
                }

                scheduler.Advance(run.Id);
                return first!;
            default:
                return new ResultProblem("Unknown decision for step '{0}'.", stepName);
        }
    });

    public Result<Run> ContinueRun(Id<Run> runId, string newInputJson) => schedulingLock.Run<Result<Run>>(() =>
    {
        if (!runs.TryGet(runId, out var run))
            return new NotFoundProblem("Run '{0}' not found.", runId);
        if (run.Rollback is not null)
            return new ConflictProblem("Run #{0} is a rollback run; `pl rollback <pipeline> --continue` resumes a failed or cancelled one.", run.Number);
        if (run.Status is RunStatus.Superseded)
            return new ConflictProblem("Run #{0} was superseded by a newer run and cannot be continued.", run.Number);
        if (availability.EnsureEnabled(run.PipelineId).TryPickProblems(out var disabled))
            return disabled;
        if (RequireActiveVersion(run) is { } versionProblem)
            return versionProblem;
        if (attempts.HasActiveAttempts(run.Id))
            return new ConflictProblem("Run #{0} still has active attempts; continue it once they finish.", run.Number);
        if (plans.ForRun(run).TryPickProblems(out var planProblems, out var plan))
            return planProblems;
        if (!StageScheduler.TryParseInput(run.Input, out var oldInput))
            return new ResultProblem("Run #{0} has malformed input.", run.Number);
        if (!StageScheduler.TryParseInput(newInputJson, out var newInput))
            return new ResultProblem("Run input must be a JSON object.");

        var consumers = ConsumedFields(run, plan);
        var violations = new List<ResultProblem>();
        foreach (var field in ChangedFields(oldInput, newInput))
        {
            var by = consumers.TryGetValue(field, out var direct) ? direct : [];
            if (consumers.TryGetValue(AttemptInputBuilder.WholeInput, out var whole))
                by = [.. by, .. whole];
            if (by.Count > 0)
                violations.Add(ConflictProblem.ForField($"input.{field}", "Field '{0}' cannot change: completed step(s) {1} consumed it.",
                    field, string.Join(", ", by.Distinct().Order(StringComparer.Ordinal))));
        }

        if (violations.Count > 0)
            return Result.Failure<Run>(violations);

        if (runs.Reopen(run.Id, newInputJson).TryPickProblems(out var problems, out var reopened))
            return problems;

        scheduler.Advance(run.Id);
        return runs.TryGet(run.Id, out var current) ? current : reopened;
    });

    /// <summary>
    /// Pipeline-input field → completed steps that consumed it. Completed = latest attempt succeeded or
    /// skipped by its own handler (i.e. it ran). Includes the <c>when</c> fields enclosing such a step.
    /// </summary>
    public IReadOnlyDictionary<string, List<string>> ConsumedFields(Run run, RunPlan plan)
    {
        var consumers = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var stage in plan.Stages)
        {
            foreach (var (step, cell) in stage.Units)
            {
                var latest = attempts.ListForStep(run.Id, cell?.Name ?? step.Name).LastOrDefault();
                if (latest is null || latest.Status is not (Succeeded or Skipped) || latest.IsSchedulerSkip())
                    continue;

                foreach (var field in AttemptInputBuilder.ConsumedInputFields(step).Concat(stage.ConditionFields))
                {
                    if (!consumers.TryGetValue(field, out var list))
                        consumers[field] = list = [];
                    list.Add(step.Name);
                }
            }
        }

        return consumers;
    }

    private static IEnumerable<string> ChangedFields(JsonElement before, JsonElement after)
    {
        var names = before.EnumerateObject().Select(p => p.Name)
            .Concat(after.EnumerateObject().Select(p => p.Name))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal);

        foreach (var name in names)
        {
            var hadBefore = before.TryGetProperty(name, out var b);
            var hasAfter = after.TryGetProperty(name, out var a);
            if (hadBefore != hasAfter || (hadBefore && !JsonElement.DeepEquals(a, b)))
                yield return name;
        }
    }

    private ConflictProblem? RequireActiveVersion(Run run)
    {
        if (activations.TryGet(run.PipelineId, out var activation)
            && activation is PipelineActivation.Active active
            && active.VersionId == run.VersionId)
            return null;

        return new ConflictProblem(
            "Run #{0} is pinned to version {1}, which is not the pipeline's active version; re-trigger the pipeline instead.",
            run.Number, run.VersionNumber);
    }
}
