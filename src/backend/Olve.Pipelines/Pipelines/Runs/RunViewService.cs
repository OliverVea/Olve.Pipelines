using System.Text.Json;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Utilities.Paginations;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

using Contract = Olve.Pipelines.Api;

namespace Olve.Pipelines.Pipelines.Runs;

/// <summary>
/// Read models of the run API: run list, run detail with the pinned stage layout, step
/// history by identity. Stateless queries over runs, attempts, versions, blocked steps and activation. Transient.
/// </summary>
public class RunViewService(
    RunService runs,
    AttemptService attempts,
    PipelineVersionService versions,
    PipelineActivationService activations,
    RunPlanCache plans,
    StepBlockService blocks)
{
    /// <param name="pushSha">Only runs a push trigger started for a branch head starting with it (any case).</param>
    /// <summary>The pipeline's runs, newest first by number (a field that never changes), paged; only the items of the page are summarized.</summary>
    public Slice<RunSummary> List(Id<Pipeline> pipelineId, OffsetPagination pagination, string? pushSha = null)
    {
        IEnumerable<Run> all = runs.ListByPipeline(pipelineId);
        if (!string.IsNullOrEmpty(pushSha))
            all = all.Where(r => r.Trigger.Origin?.PushSha?.StartsWith(pushSha, StringComparison.OrdinalIgnoreCase) == true);
        return all.OrderByDescending(r => r.Number).ThenBy(r => r.Id).Paginate(pagination).Map(Summarize);
    }

    public RunSummary Summarize(Run run) => new(
        run.Id,
        run.Number,
        run.Status,
        run.Trigger.Kind,
        run.VersionNumber,
        run.VersionStamp,
        run.CreatedAt,
        run.FinishedAt,
        run.HeldAt,
        run.SupersededBy is { } s && runs.TryGet(s, out var newer) ? newer.Number : null,
        run.RerunOf is { } r && runs.TryGet(r, out var original) ? original.Number : null,
        run.ConfigSnapshot,
        run.Trigger.Origin?.PushSha,
        run.Rollback,
        run.Pause?.At,
        run.Pause?.By,
        run.Pause?.Stage,
        run.Pause?.Rollback is { } rb && runs.TryGet(rb, out var rollback) ? rollback.Number : null);

    public Result<RunDetail> Get(Id<Pipeline> pipelineId, int number)
    {
        if (!runs.TryGetByNumber(pipelineId, number, out var run))
            return new NotFoundProblem("Run #{0} not found in pipeline '{1}'.", number, pipelineId);

        versions.TryGet(run.VersionId, out var version);
        var continuable = run.Status is not RunStatus.Superseded
                          && activations.TryGet(pipelineId, out var activation)
                          && activation is PipelineActivation.Active active
                          && active.VersionId == run.VersionId;

        JsonElement input;
        using (var doc = JsonDocument.Parse(run.Input))
            input = doc.RootElement.Clone();

        var stages = plans.ForRun(run).TryPickProblems(out _, out var plan)
            ? []
            : BuildStages(run, input, plan, version);

        return new RunDetail(Summarize(run), run.VersionId, version?.CommitSha, input, continuable, stages, run.Config, run.Trigger);
    }

    private RunStageView[] BuildStages(Run run, JsonElement input, RunPlan plan, PipelineVersion? version)
    {
        var byStep = attempts.ListByRun(run.Id).GroupBy(a => a.StepName).ToDictionary(g => g.Key, g => g.OrderBy(a => a.Number).ToList());
        var blocked = blocks.ListBlocked(run.PipelineId).ToHashSet(StringComparer.Ordinal);
        int? heldStage = run.HeldAt is { } held && plan.TryGetStep(held, out var hs, out _) ? hs.Index : null;
        var reusedBefore = run.Rollback is { } rollback ? Rollbacks.RollbackCut.IndexIn(plan, rollback.Cut) : -1;

        return plan.Stages.Select(stage => new RunStageView(
            stage.Index,
            stage.Conditions
                .SelectMany(c => c.Fields.OrderBy(f => f.Key, StringComparer.Ordinal))
                .Select(f => new RunStageCondition(f.Key, f.Value.ToArray()))
                .ToArray(),
            stage.Steps.Select(step =>
            {
                var isBlocked = blocked.Contains(step.Name);
                var excluded = stage.EvaluateWhen(input);
                var units = stage.Units.Where(u => ReferenceEquals(u.Step, step))
                    .Select(u => stage.Index < reusedBefore && excluded is null
                        ? new UnitState(u, Contract.RunStepStatus.Reused, $"reused from #{run.Rollback!.TargetRunNumber}", [], null)
                        : Unit(run, u, byStep.TryGetValue(u.Name, out var l) ? l : [], excluded, isBlocked, heldStage == stage.Index))
                    .ToList();
                if (step.Matrix is null)
                    return units[0].View(step.Name, StepVersion(version, step.Name), isBlocked) with
                    {
                        WaitingFor = units[0].Latest?.Status is Waiting
                            ? step.ExternalInputs.Where(i => units[0].Latest!.Answers?.ContainsKey(i.Key) != true)
                                .SelectMany(i => i.Value.From.Select(f => f.Kind)).Distinct().Order(StringComparer.Ordinal).ToArray()
                            : null,
                    };

                var cells = units.Select(u => u.CellView()).ToArray();
                return new RunStepView(
                    step.Name,
                    StepVersion(version, step.Name),
                    MatrixRollUp.Status(cells.Select(c => c.Status).ToList()),
                    MatrixRollUp.Reason([.. units.Select(u => (u.Unit.Cell!, u.Status, u.Reason))]),
                    cells.Sum(c => c.AttemptCount),
                    null,
                    null,
                    cells.Min(c => c.StartedAt),
                    cells.All(c => c.FinishedAt is not null) ? cells.Max(c => c.FinishedAt) : null,
                    isBlocked)
                { Cells = cells };
            }).ToArray(),
            stage.Stage.SystemName,
            stage.Stage.DisplayName)).ToArray();
    }

    /// <summary>One step or cell of a run: its latest attempt's state, or without one held / pending / not-run / excluded.</summary>
    private static UnitState Unit(Run run, PlanUnit unit, List<Attempt> list, string? excluded, bool blocked, bool atHeldStage)
    {
        // Not part of the run: no attempt, whatever an older scheduler recorded for it.
        if (excluded is not null)
            return new UnitState(unit, Contract.RunStepStatus.Excluded, excluded, [], null);

        var latest = list.LastOrDefault();
        var status = latest?.Status.State().ToStepStatus()
                     ?? (run.Status is RunStatus.Running && (run.HeldAt == unit.Step.Name || (blocked && atHeldStage))
                         ? Contract.RunStepStatus.Held
                         : run.Status is RunStatus.Running ? Contract.RunStepStatus.Pending : Contract.RunStepStatus.NotRun);
        return new UnitState(unit, status, latest is null ? null : Reason(latest.Status), list, latest);
    }

    private sealed record UnitState(PlanUnit Unit, Contract.RunStepStatus Status, string? Reason, List<Attempt> Attempts, Attempt? Latest)
    {
        private Attempt? Succeeded => Attempts.LastOrDefault(a => a.Status is AttemptStatus.Succeeded);

        /// <summary>A waiting (or preflighting) attempt's links, else the succeeded attempt's, else the latest's.</summary>
        private IReadOnlyList<AttemptLink>? Links => Latest is { Links: not null } && (Latest.Status is AttemptStatus.Waiting || Latest.InPreflight)
            ? Latest.Links
            : (Succeeded ?? Latest)?.Links;

        public RunStepView View(string name, int? stepVersion, bool blocked) => new(
            name, stepVersion, Status, Reason, Attempts.Count, Latest?.Number, Succeeded?.Number,
            Latest?.StartedAt(), Latest?.FinishedAt(), blocked, Latest is null ? null : AttemptPhases.From(Latest))
        {
            Links = Links,
        };

        public RunCellView CellView() => new(
            Unit.Name, Unit.Cell!.Values, Status, Reason, Attempts.Count, Latest?.Number, Succeeded?.Number,
            Latest?.StartedAt(), Latest?.FinishedAt(), Latest is null ? null : AttemptPhases.From(Latest))
        {
            Links = Links,
        };
    }

    private static int? StepVersion(PipelineVersion? version, string stepName) =>
        version is not null && version.StepVersions.TryGetValue(stepName, out var v) ? v : null;

    /// <summary>
    /// History of one step identity across runs, newest first (by run number, then attempt number, then id: fields
    /// that never change, so pages keep their order), with definition-change markers, paged. Runs the step was not part
    /// of (its <c>when</c> did not match) are left out.
    /// </summary>
    public Slice<StepHistoryItem> History(Id<Pipeline> pipelineId, string stepName, OffsetPagination pagination)
    {
        var stepVersionsByVersion = new Dictionary<Id<PipelineVersion>, int?>();
        var isCell = MatrixCells.TryParseName(stepName, out var declared);
        var listed = new List<(Run Run, Attempt Attempt)>();
        foreach (var attempt in isCell ? attempts.ListByStepName(pipelineId, stepName) : attempts.ListByDeclaredStep(pipelineId, stepName))
        {
            if (runs.TryGet(attempt.RunId, out var run) && !IsExcluded(run, attempt.StepName))
                listed.Add((run, attempt));
        }

        var ordered = listed
            .OrderByDescending(x => x.Run.Number).ThenByDescending(x => x.Attempt.Number).ThenBy(x => x.Attempt.Id)
            .ToList();
        // One extra row past the page, so the page's oldest row still knows whether the definition changed.
        var page = ordered.Skip(pagination.Offset).Take(pagination.Limit + 1).Select(x =>
        {
            var (run, attempt) = x;
            if (!stepVersionsByVersion.TryGetValue(run.VersionId, out var stepVersion))
            {
                stepVersion = versions.TryGet(run.VersionId, out var version) && version.StepVersions.TryGetValue(declared, out var sv) ? sv : null;
                stepVersionsByVersion[run.VersionId] = stepVersion;
            }

            return new StepHistoryItem(run.Number, run.Status, run.VersionNumber, run.VersionStamp, attempt.Id, attempt.Number,
                attempt.Status.State(), Reason(attempt.Status), attempt.CreatedAt, attempt.StartedAt(), attempt.FinishedAt(),
                stepVersion, StepVersionChanged: false, AttemptPhases.From(attempt))
            { Links = attempt.Links, Cell = attempt.StepName == stepName ? null : attempt.StepName };
        }).ToList();

        for (var i = 0; i < page.Count - 1; i++)
        {
            if (page[i].StepVersion != page[i + 1].StepVersion)
                page[i] = page[i] with { StepVersionChanged = true };
        }

        return new Slice<StepHistoryItem>([.. page.Take(pagination.Limit)], pagination.Offset, pagination.Limit, ordered.Count);
    }

    /// <summary>
    /// The newest <paramref name="limit"/> attempts of one step identity across runs, in the order they are stored
    /// (newest first), with definition-change markers; stops reading once it has them (the pipeline summary's latest
    /// attempts). Runs the step was not part of (its <c>when</c> did not match) are left out.
    /// </summary>
    public IReadOnlyList<StepHistoryItem> History(Id<Pipeline> pipelineId, string stepName, int limit)
    {
        var rows = new List<StepHistoryItem>();
        var stepVersionsByVersion = new Dictionary<Id<PipelineVersion>, int?>();
        // One extra row so the oldest returned row still knows whether it changed.
        var isCell = MatrixCells.TryParseName(stepName, out var declared);
        foreach (var attempt in isCell ? attempts.ListByStepName(pipelineId, stepName) : attempts.ListByDeclaredStep(pipelineId, stepName))
        {
            if (rows.Count > limit)
                break;
            if (!runs.TryGet(attempt.RunId, out var run) || IsExcluded(run, attempt.StepName))
                continue;

            if (!stepVersionsByVersion.TryGetValue(run.VersionId, out var stepVersion))
            {
                stepVersion = versions.TryGet(run.VersionId, out var version) && version.StepVersions.TryGetValue(declared, out var sv) ? sv : null;
                stepVersionsByVersion[run.VersionId] = stepVersion;
            }

            rows.Add(new StepHistoryItem(run.Number, run.Status, run.VersionNumber, run.VersionStamp, attempt.Id, attempt.Number,
                attempt.Status.State(), Reason(attempt.Status), attempt.CreatedAt, attempt.StartedAt(), attempt.FinishedAt(),
                stepVersion, StepVersionChanged: false, AttemptPhases.From(attempt))
            { Links = attempt.Links, Cell = attempt.StepName == stepName ? null : attempt.StepName });
        }

        for (var i = 0; i < rows.Count - 1; i++)
        {
            if (rows[i].StepVersion != rows[i + 1].StepVersion)
                rows[i] = rows[i] with { StepVersionChanged = true };
        }

        return rows.Take(limit).ToList();
    }

    private bool IsExcluded(Run run, string stepName)
    {
        if (plans.ForRun(run).TryPickProblems(out _, out var plan) || !StageScheduler.TryParseInput(run.Input, out var input))
            return false;
        return plan.ExcludedReason(stepName, input) is not null;
    }

    private static string? Reason(AttemptStatus status) => status switch
    {
        Skipped s => s.Reason,
        Failed f => f.Reason,
        Cancelled c => c.Reason,
        _ => null,
    };
}
