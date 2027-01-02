using System.Text.Json;
using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>
/// What a rollback would do, worked out by the server alone so the CLI and the UI show the same thing. Nothing in it
/// changes state. <see cref="Refusals"/> non-empty = the rollback would rerun nothing.
/// </summary>
/// <param name="Build">The target build (<c>--build</c>); null = no target yet: only <see cref="Candidates"/> to pick from, nothing planned.</param>
/// <param name="Stages">Every stage from the cut on, in pipeline order.</param>
/// <param name="Candidates">The builds to pick the target from: every build in the window on the same version, newest first, the newest one per commit.</param>
/// <param name="Warnings">What the rollback does that may surprise, without refusing (a declared secret that is not set).</param>
public sealed record RollbackPlan(
    StageRef Cut,
    int? Build,
    IReadOnlyList<PlannedStage> Stages,
    IReadOnlyList<RollbackCandidate> Candidates,
    IReadOnlyList<string> Refusals,
    IReadOnlyList<string> Warnings)
{
    /// <summary>The steps to rerun, in the order they run: the last stage first, and within a stage the reverse of when they ran.</summary>
    public IReadOnlyList<PlannedStep> Steps =>
        [.. Stages.Where(s => s.Target is not null).Reverse().SelectMany(s => s.Steps.Where(p => p.Target is not null))];

    /// <summary>The builds the rollback reverts: what the changed steps ran last, and any newer attempt (not the target itself).</summary>
    public IReadOnlyList<int> Reverts =>
        [.. Steps.SelectMany(s => (s.Attempted is { } a ? new[] { s.Current, a } : [s.Current]).Where(b => b > 0 && b != s.Target)).Distinct().Order()];
}

/// <param name="Current">The newest build that started deploying in the stage (null = nothing ran there).</param>
/// <param name="Target">The target build when a step of the stage goes back to it; null when the stage stays as it is (<see cref="Reason"/> says why).</param>
public sealed record PlannedStage(
    Stage Stage,
    int Index,
    int? Current,
    int? Target,
    string? Reason,
    IReadOnlyList<PlannedStep> Steps);

/// <summary>
/// One step from the cut on: the build it ran last and the one it reruns with (null: it stays). Its rollback reruns it
/// with the input the target build ran it with.
/// </summary>
/// <param name="Current">The build the step last ran successfully (<see cref="StepHistory"/>; 0 = none).</param>
/// <param name="Attempted">A newer attempt that started and did not succeed (failed, cancelled, lost or still running): that
/// attempt's build. It may have applied part of it, so it counts as what the step runs when it is newer.</param>
/// <param name="TargetRun">The target build's run, whose recorded input the step reruns with.</param>
/// <param name="Input">The recorded input the step reruns with.</param>
/// <param name="Commit">The commit the target build ran the step with.</param>
/// <param name="Problem">Why the step can't be rerun with the target's input (the plan then refuses); null when it can.</param>
/// <param name="RanAt">When the step last ran: steps of one stage rerun in the reverse of this order.</param>
/// <param name="UnsetSecrets">Secrets the step declares that are not set: it reruns without them (a warning, not a refusal).</param>
/// <param name="Override">The step defines its own rollback action, which runs instead of the rerun (with the same recorded
/// input, plus <see cref="Context"/>).</param>
/// <param name="Context">What a rollback action gets besides the input (<c>$rollback</c> in its <c>input.json</c>): the
/// target build and its recorded output, and the build the step ran last with its output (absent when it never succeeded).</param>
public sealed record PlannedStep(
    string Step,
    int Current,
    int? Attempted,
    int? Target,
    Run? TargetRun,
    string? Input,
    string? Commit,
    string? Problem,
    DateTimeOffset RanAt,
    IReadOnlyList<string>? UnsetSecrets = null,
    bool Override = false,
    string? Context = null)
{
    /// <summary>How the step is rolled back: <c>rerun</c> (with the target's recorded input) or <c>override</c> (its own action).</summary>
    public string Action => Override ? RollbackActions.Override : RollbackActions.Rerun;
}

public static class RollbackActions
{
    public const string Rerun = "rerun";
    public const string Override = "override";
}

public sealed record RollbackCandidate(int Run, string VersionStamp, string? Commit, DateTimeOffset DeployedAt);

/// <summary>
/// Works out a rollback plan (<c>pl rollback &lt;pipeline&gt; --until-stage &lt;stage&gt; [--build &lt;run&gt;]</c>).
/// <list type="bullet">
/// <item><b>Cut.</b> The stage is named by systemName or <c>Id&lt;Stage&gt;</c> in the version of the build that ran last.</item>
/// <item><b>From run history alone</b> (<see cref="StepHistory"/>): every stage and step is treated alike; nothing records
/// which steps deploy.</item>
/// <item><b>Every step from the cut on is considered</b>, whatever it does: one that goes back reruns with the input the
/// target build ran it with, on that build's pinned version and config snapshot (or runs its own rollback action).</item>
/// <item><b>One target build</b> (<c>--build</c>, required to plan anything): each step goes back to it only when it is
/// older than the newest build that started deploying there (its last success, or a newer attempt that started and did
/// not succeed); every other step stays. Without a build the plan lists the builds to pick from and plans nothing.</item>
/// <item><b>Refusals</b> (nothing changes): a step that needs the target never ran it successfully; the target's run, version or config snapshot is gone;
/// another pipeline version; a recorded input that is missing or can't be run again (a built image tarball rather than a
/// registry digest).</item>
/// <item><b>Warnings</b>: a secret a step declares that is not set. A declared secret is optional (unset = its variable
/// is unset), and nothing records whether it was set when the target ran, so the step reruns without it, as runs do
/// while it is unset.</item>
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
    /// <param name="setSecrets">The pipeline's set secret names; null when they can't be read (no warnings then).</param>
    public Result<RollbackPlan> Plan(Id<Pipeline> pipelineId, string untilStage, int? build, IReadOnlySet<string>? setSecrets)
    {
        if (string.IsNullOrWhiteSpace(untilStage))
            return ValidationProblem.ForField("untilStage", "Name the stage to roll back until (its systemName or id).");

        var pipelineRuns = runs.ListByPipeline(pipelineId);
        if (ReferencePlan(pipelineId, pipelineRuns).TryPickProblems(out var refProblems, out var reference))
            return refProblems;
        var (refVersion, refPlan) = reference;
        if (RollbackCut.Resolve(refPlan, untilStage) is not { } cutStage)
            return ValidationProblem.ForField("untilStage", "Version {0} has no stage '{1}' (a stage's systemName or id).", refVersion.Number, untilStage);
        var cut = StageRef.Of(cutStage.Stage, refVersion, cutStage.Steps.Select(s => s.Name));

        if (build is { } b)
        {
            if (!runs.TryGetByNumber(pipelineId, b, out var buildRun))
                return ValidationProblem.ForField("build", "Run #{0} not found.", b);
            if (buildRun.Rollback is not null)
                return ValidationProblem.ForField("build", "Run #{0} is a rollback run, not a build: name the build it went back to.", b);
        }

        var refusals = new List<string>();
        var stages = new List<PlannedStage>();

        foreach (var stage in refPlan.Stages.Where(s => s.Index >= cutStage.Index))
        {
            var ran = stage.Units.Select(u => LastRan(u, pipelineRuns)).OfType<Ran>().ToList();
            if (ran.Count == 0)
            {
                stages.Add(new PlannedStage(stage.Stage, stage.Index, null, null, "nothing ran here yet", []));
                continue;
            }

            var now = ran.Max(r => r.Newest);
            var planned = new List<PlannedStep>();
            foreach (var r in ran)
            {
                // The one rule: a step goes back only when the target is older than the newest build that started
                // deploying there (its last success, or a newer attempt that started and did not succeed).
                if (build is not { } t || t >= r.Newest)
                {
                    planned.Add(new PlannedStep(r.Unit.Name, r.Current, r.Attempted, null, null, null, null, null, r.At,
                        Override: r.Unit.Step.RollbackAction));
                    continue;
                }
                var step = Rerun(pipelineId, r, t, setSecrets);
                if (step.Problem is { } problem)
                    refusals.Add($"'{r.Unit.Name}' can't go back to #{t}: {problem}");
                planned.Add(step);
            }
            // Within a stage, the reverse of when they ran.
            planned = [.. planned.OrderByDescending(p => p.RanAt)];
            var target = planned.Any(p => p.Target is not null) ? build : null;
            var reason = build is { } chosen && target is null
                ? now == chosen ? $"already on #{now}" : $"already on #{now}, older than #{chosen}"
                : null;
            stages.Add(new PlannedStage(stage.Stage, stage.Index, now, target, reason, planned));
        }

        var candidates = CandidatesFor(pipelineRuns, refVersion, cutStage);
        var warnings = stages.SelectMany(st => st.Steps)
            .Where(p => p.Target is not null)
            .SelectMany(p => (p.UnsetSecrets ?? []).Select(secret => (Secret: secret, p.Step)))
            .GroupBy(x => x.Secret, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"secret {g.Key} is not set: {string.Join(", ", g.Select(x => $"'{x.Step}'").Distinct())} roll back without it, as runs do while it is unset")
            .ToList();
        return new RollbackPlan(cut, build, stages, candidates, refusals.Distinct().ToList(), warnings);
    }

    /// <summary>
    /// What last ran a step (a matrix cell), from run history (<see cref="StepHistory"/>): its newest successful attempt
    /// and any newer attempt that started and did not succeed (a rollback run's counts as the build it went back to).
    /// </summary>
    /// <param name="Current">The build of the last success; 0 when it never succeeded (only <see cref="Attempted"/>).</param>
    /// <param name="CurrentOutput">The output of the last success (null when none or it had none).</param>
    private sealed record Ran(PlanUnit Unit, int Current, int? Attempted, Id<PipelineVersion>? VersionId, DateTimeOffset At,
        string? CurrentOutput = null, string? CurrentStamp = null)
    {
        /// <summary>The newest build that may have reached the step's target.</summary>
        public int Newest => Math.Max(Current, Attempted ?? 0);
    }

    private Run? RunOf(Id<Run> id) => runs.TryGet(id, out var run) ? run : null;

    private StepHistory.Last History(string step, IReadOnlyList<Run> pipelineRuns)
    {
        var byId = pipelineRuns.ToDictionary(r => r.Id);
        return StepHistory.Of(
            pipelineRuns.SelectMany(r => attempts.ListForStep(r.Id, step)),
            a => byId.TryGetValue(a.RunId, out var run) ? StepHistory.BuildOf(run, step, RunOf) : null);
    }

    private Ran? LastRan(PlanUnit unit, IReadOnlyList<Run> pipelineRuns)
    {
        var last = History(unit.Name, pipelineRuns);
        if (last.Success is null && last.Unsettled is null)
            return null;
        var at = last.Unsettled?.StartedAt() ?? last.Success!.FinishedAt()!.Value;
        return new Ran(unit, last.SuccessBuild?.Number ?? 0, last.UnsettledBuild?.Number,
            last.SuccessBuild?.VersionId ?? last.UnsettledBuild?.VersionId, at,
            last.Success?.Output?.Json, last.SuccessBuild?.VersionStamp);
    }

    /// <summary>Step <paramref name="ran"/> going back to build <paramref name="target"/>: the input to rerun it with, or why it can't.</summary>
    private PlannedStep Rerun(Id<Pipeline> pipelineId, Ran ran, int target, IReadOnlySet<string>? setSecrets)
    {
        var unit = ran.Unit;
        IReadOnlyList<string>? unset = setSecrets is null ? null : [.. unit.Step.Secrets.Where(s => !setSecrets.Contains(s))];
        var isOverride = unit.Step.RollbackAction;
        string? targetOutput = null;
        PlannedStep Step(Run? targetRun, string? input, string? problem) =>
            new(unit.Name, ran.Current, ran.Attempted, target, targetRun, input,
                targetRun is null ? null : StepHistory.CommitOf(input, StepHistory.PushShaOf(targetRun, RunOf)), problem, ran.At,
                unset is { Count: > 0 } ? unset : null, isOverride,
                isOverride && targetRun is not null && problem is null ? ContextJson(targetRun, targetOutput, ran) : null);

        if (!runs.TryGetByNumber(pipelineId, target, out var targetRun))
            return Step(null, null, $"the run of build #{target} is gone");

        var attempt = attempts.ListForStep(targetRun.Id, unit.Name).LastOrDefault(a => a.Status is AttemptStatus.Succeeded);
        if (attempt is null)
            return Step(targetRun, null, $"build #{target} never ran it successfully");
        var input = attempt.Input;
        targetOutput = attempt.Output?.Json;

        if (ran.VersionId is { } current && targetRun.VersionId != current)
            return Step(targetRun, input,
                $"build #{target} ran on pipeline version {targetRun.VersionNumber}, #{ran.Newest} on another; " +
                "a rollback only goes back within one pipeline version (use helm rollback to cross versions)");
        if (!versions.TryGet(targetRun.VersionId, out var version) || string.IsNullOrEmpty(version.BinaryKey))
            return Step(targetRun, input, $"the compiled pipeline version {targetRun.VersionNumber} of build #{target} is gone");
        if (targetRun.ConfigSnapshot is { } snapshot && !snapshots.TryGetByNumber(targetRun.PipelineId, snapshot, out _))
            return Step(targetRun, input, $"config #{snapshot} of build #{target} is gone");
        // A rollback action decides itself what to do with an image tarball; it still needs the recorded input.
        return Step(targetRun, input, isOverride ? Readable(input) : Reproducible(input));
    }

    /// <summary>
    /// A rollback action's <c>$rollback</c>: <c>{target: {run, version, output}, current: {run, version, output} | null}</c>.
    /// An output is null when the step had none (or it was not recorded).
    /// </summary>
    private static string ContextJson(Run targetRun, string? targetOutput, Ran ran)
    {
        static JsonNode? Parse(string? json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try { return JsonNode.Parse(json); }
            catch (JsonException) { return null; }
        }
        var context = new JsonObject
        {
            ["target"] = new JsonObject
            {
                ["run"] = targetRun.Number,
                ["version"] = targetRun.VersionStamp,
                ["output"] = Parse(targetOutput),
            },
            ["current"] = ran.Current > 0
                ? new JsonObject
                {
                    ["run"] = ran.Current,
                    ["version"] = ran.CurrentStamp,
                    ["output"] = Parse(ran.CurrentOutput),
                }
                : null,
        };
        return context.ToJsonString();
    }

    /// <summary>The plan to resolve the stage name in: the version of the build that ran last, else the active version.</summary>
    private Result<(PipelineVersion Version, RunPlan Plan)> ReferencePlan(Id<Pipeline> pipelineId, IReadOnlyList<Run> pipelineRuns)
    {
        var byId = pipelineRuns.ToDictionary(r => r.Id);
        var newest = pipelineRuns
            .SelectMany(r => attempts.ListByRun(r.Id))
            .Where(a => a.Status is AttemptStatus.Succeeded && a.FinishedAt() is not null)
            .OrderByDescending(a => a.FinishedAt())
            .Select(a => byId.TryGetValue(a.RunId, out var r) ? StepHistory.BuildOf(r, a.StepName, RunOf) : null)
            .FirstOrDefault(r => r is not null);
        if (newest is { } run)
        {
            if (!versions.TryGet(run.VersionId, out var version))
                return new ConflictProblem("Version {0} of run #{1} is gone.", run.VersionNumber, run.Number);
            return plans.ForRun(run).Map(p => (version, p));
        }
        if (!activations.TryGet(pipelineId, out var activation) || activation is not PipelineActivation.Active active
            || !versions.TryGet(active.VersionId, out var activeVersion))
            return new ConflictProblem("The pipeline has no active version.");
        return plans.ForCurrentConfig(activeVersion.Id, snapshots).Map(p => (activeVersion, p));
    }

    /// <summary>
    /// Why a recorded input can't be run again, or null: missing or not JSON, or an image given as a built tarball
    /// rather than a registry digest.
    /// </summary>
    public static string? Reproducible(string? input) => Readable(input) ?? ImageProblem(input!);

    /// <summary>Why a recorded input can't be given to the step at all (missing, truncated, not an object), or null.</summary>
    public static string? Readable(string? input)
    {
        if (string.IsNullOrEmpty(input))
            return "its recorded input is missing";
        try
        {
            using var doc = JsonDocument.Parse(input);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? null : "its recorded input is not an object";
        }
        catch (JsonException)
        {
            return "its recorded input is truncated or not JSON";
        }
    }

    private static string? ImageProblem(string input)
    {
        if (string.IsNullOrEmpty(input))
            return "its recorded input is missing";
        try
        {
            using var doc = JsonDocument.Parse(input);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return "its recorded input is not an object";
            foreach (var field in doc.RootElement.EnumerateObject())
            {
                var v = field.Value;
                if (v.ValueKind != JsonValueKind.Object || !v.TryGetProperty("repository", out _))
                    continue;
                if (v.TryGetProperty("tar", out var tar) && tar.ValueKind == JsonValueKind.Object)
                    return $"its image '{field.Name}' is a built image tarball, not a registry digest";
                if (!v.TryGetProperty("digest", out var digest) || digest.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(digest.GetString()))
                    return $"its image '{field.Name}' has no digest";
            }
            return null;
        }
        catch (JsonException)
        {
            return "its recorded input is truncated or not JSON";
        }
    }

    /// <summary>
    /// The builds a rollback can name with <c>--build</c>: every build (not a rollback run) in the window on the version
    /// the pipeline runs now, newest first, the newest one per commit (owner decided 2026-12-16), at most 20. Health is
    /// not a filter (owner decided 2027-01-02): the plan refuses a step that never ran the build.
    /// </summary>
    private IReadOnlyList<RollbackCandidate> CandidatesFor(IReadOnlyList<Run> pipelineRuns, PipelineVersion version, PlanStage cutStage) =>
        [.. pipelineRuns
            .Where(r => r.Rollback is null && r.VersionId == version.Id)
            .OrderByDescending(r => r.Number)
            .Select(r =>
            {
                // The cut stage's steps in that build: the commit its input names, and when the last of them finished.
                var done = cutStage.Units
                    .Select(u => attempts.ListForStep(r.Id, u.Name).LastOrDefault(a => a.Status is AttemptStatus.Succeeded))
                    .OfType<Attempt>().ToList();
                var commit = done.Select(a => StepHistory.CommitOf(a.Input, null)).FirstOrDefault(c => c is not null)
                    ?? StepHistory.PushShaOf(r, RunOf);
                return new RollbackCandidate(r.Number, r.VersionStamp, commit, done.Select(a => a.FinishedAt()).Max() ?? r.FinishedAt ?? r.CreatedAt);
            })
            // A build with no known commit is its own.
            .DistinctBy(c => c.Commit ?? $"#{c.Run}")
            .Take(20)];
}
