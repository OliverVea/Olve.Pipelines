using System.Text.Json;
using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Deployments;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>
/// What a rollback would do, worked out by the server alone so the CLI and the UI show the same thing. Nothing in it
/// changes state. <see cref="Refusals"/> non-empty = the rollback would rerun nothing.
/// </summary>
/// <param name="Build">The build asked for with <c>--build</c>; null = each stage's default target.</param>
/// <param name="Stages">Every stage from the cut on, in pipeline order.</param>
/// <param name="Candidates">The other builds the cut stage could go back to (healthy there, same version, older than what it runs now), newest first: the UI's picker.</param>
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

    /// <summary>The plan the cut was resolved in, and the cut's index in it.</summary>
    public RunPlan? Reference { get; init; }

    public int CutIndex { get; init; }

    /// <summary>This cut is earlier in the pipeline than <paramref name="other"/> (so this rollback covers more stages).</summary>
    public bool CutsBefore(StageRef other)
    {
        if (Reference is null) return false;
        var index = RollbackCut.IndexIn(Reference, other);
        return index < 0 || CutIndex < index;
    }
}

/// <param name="Current">The newest build that ran in the stage (null = nothing ran there).</param>
/// <param name="Target">The build it goes back to; null when it stays as it is (<see cref="Reason"/> says why).</param>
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
/// <param name="Env">The environment a deploy step declares; null for other steps.</param>
/// <param name="Current">The build the step ran last (for a deploy: the environment's last successful deploy; 0 = none).</param>
/// <param name="Attempted">A deploy whose newest attempt did not succeed (failed, cancelled, lost or still running): that
/// attempt's build. The environment may run it, or part of it, so the step reruns even when <see cref="Current"/> is the target.</param>
/// <param name="TargetRun">The target build's run, whose recorded input the step reruns with.</param>
/// <param name="TargetDeployment">A deploy step's target record.</param>
/// <param name="Input">The recorded input the step reruns with.</param>
/// <param name="Commit">The commit the target build deployed (deploy steps).</param>
/// <param name="Problem">Why the step can't be rerun with the target's input (the plan then refuses); null when it can.</param>
/// <param name="RanAt">When the step last ran: steps of one stage rerun in the reverse of this order.</param>
/// <param name="UnsetSecrets">Secrets the step declares that are not set: it reruns without them (a warning, not a refusal).</param>
/// <param name="Override">The step defines its own rollback action, which runs instead of the rerun (with the same recorded
/// input, plus <see cref="Context"/>).</param>
/// <param name="Context">What a rollback action gets besides the input (<c>$rollback</c> in its <c>input.json</c>): the
/// target build and its recorded output, and the build the step ran last with its output (absent when it never succeeded).</param>
public sealed record PlannedStep(
    string Step,
    string? Env,
    int Current,
    int? Attempted,
    int? Target,
    Run? TargetRun,
    Deployment? TargetDeployment,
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
/// <item><b>Cut.</b> The stage is named by systemName or <c>Id&lt;Stage&gt;</c> in the version of the newest current deployment.</item>
/// <item><b>Every step from the cut on is rolled back</b>: its rollback reruns it with the input the target build ran it
/// with, on that build's pinned version and config snapshot. No step is left out.</item>
/// <item><b>Target per stage.</b> Each stage goes to the newest build healthy there that is older than what it ran last,
/// and never newer than the target of an earlier stage. A stage already on that bound, or older, stays as it is, unless a
/// deploy there did not finish (its environment's state is unknown or deploying): that stage goes back to the build it last
/// ran successfully, never forward. <c>--build</c> uses one build for every stage that runs a newer one.</item>
/// <item><b>Healthy</b> (until checks exist): in that run every step of the stage succeeded, and each deploy step there
/// applied (a successful deployment record). Whatever happened later in that run does not matter.</item>
/// <item><b>Refusals</b> (nothing changes): no healthy target; the target's run, version or config snapshot is gone;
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
    ConfigSnapshotService snapshots,
    DeploymentService deployments,
    EntityStore<Deployment> deploymentStore)
{
    /// <param name="setSecrets">The pipeline's set secret names; null when they can't be read (no warnings then).</param>
    public Result<RollbackPlan> Plan(Id<Pipeline> pipelineId, string untilStage, int? build, IReadOnlySet<string>? setSecrets)
    {
        if (string.IsNullOrWhiteSpace(untilStage))
            return ValidationProblem.ForField("untilStage", "Name the stage to roll back until (its systemName or id).");

        var environments = deployments.Environments(pipelineId).Where(e => e.Newest.PipelineId == pipelineId).ToList();
        if (ReferencePlan(pipelineId, environments).TryPickProblems(out var refProblems, out var reference))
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

        var pipelineRuns = runs.ListByPipeline(pipelineId);
        var refusals = new List<string>();
        var stages = new List<PlannedStage>();
        int? bound = build;

        foreach (var stage in refPlan.Stages.Where(s => s.Index >= cutStage.Index))
        {
            var ran = stage.Units.Select(u => LastRan(u, environments, pipelineRuns)).OfType<Ran>().ToList();
            if (ran.Count == 0)
            {
                stages.Add(new PlannedStage(stage.Stage, stage.Index, null, null, "nothing ran here yet", []));
                continue;
            }

            var now = ran.Max(r => r.Newest);
            var unsettled = ran.Any(r => r.Attempted is not null);
            int? target;
            string? reason = null;
            if (bound is { } upTo && now <= upTo && !unsettled)
            {
                target = null;
                reason = now == upTo ? $"already on #{now}" : $"already on #{now}, older than #{upTo}";
            }
            else if (build is { } chosen)
            {
                target = chosen;
                if (!runs.TryGetByNumber(pipelineId, chosen, out var chosenRun) || !Healthy(chosenRun, cut, stage))
                    refusals.Add($"build #{chosen} was never healthy in stage {Label(stage.Stage)}");
            }
            else if (unsettled && ran.Where(r => r.Attempted is not null).Min(r => r.Current) is var lastGood and > 0)
            {
                // A deploy that didn't finish goes back to the build the stage last ran successfully (healthy, at or before
                // the deploy's last success), never forward to a newer build that happens to be older than the attempt.
                target = Healthy(pipelineRuns, cut, stage, below: lastGood, orAt: true, atMost: bound).FirstOrDefault()?.Number;
                if (target is null)
                    refusals.Add($"stage {Label(stage.Stage)} has no healthy build at or before #{lastGood}{(bound is { } u ? $" and not newer than #{u}" : "")}");
            }
            else
            {
                target = Healthy(pipelineRuns, cut, stage, below: now, orAt: unsettled, atMost: bound).FirstOrDefault()?.Number;
                if (target is null)
                    refusals.Add($"stage {Label(stage.Stage)} has no healthy build older than #{now}{(bound is { } u ? $" and not newer than #{u}" : "")}");
            }

            var planned = new List<PlannedStep>();
            foreach (var r in ran)
            {
                if (target is not { } t || r.Current == t && r.Attempted is null)
                {
                    planned.Add(new PlannedStep(r.Unit.Name, r.Unit.Step.Env, r.Current, r.Attempted, null, null, null, null, null, null, r.At,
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
            stages.Add(new PlannedStage(stage.Stage, stage.Index, now, target, reason, planned));
            if (target is not null)
                bound = target;
        }

        var candidates = CandidatesFor(pipelineRuns, cut, refPlan, cutStage, environments);
        // The default target can't be redeployed (owner decided 2026-12-16: refuse, and say which builds --build can take instead).
        var unreproducible = stages.SelectMany(st => st.Steps).Where(p => p.Problem is not null).Select(p => p.Target).OfType<int>().ToHashSet();
        if (build is null && unreproducible.Count > 0)
        {
            var others = candidates.Select(c => c.Run).Where(r => !unreproducible.Contains(r)).ToList();
            refusals.Add(others.Count > 0
                ? $"pick another build with --build <run>; stage {Label(cutStage.Stage)} could also go back to {string.Join(", ", others.Select(r => $"#{r}"))}"
                : $"no other build is healthy in stage {Label(cutStage.Stage)} to pick with --build");
        }
        var warnings = stages.SelectMany(st => st.Steps)
            .Where(p => p.Target is not null)
            .SelectMany(p => (p.UnsetSecrets ?? []).Select(secret => (Secret: secret, p.Step)))
            .GroupBy(x => x.Secret, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => $"secret {g.Key} is not set: {string.Join(", ", g.Select(x => $"'{x.Step}'").Distinct())} roll back without it, as runs do while it is unset")
            .ToList();
        return new RollbackPlan(cut, build, stages, candidates, refusals.Distinct().ToList(), warnings)
        {
            Reference = refPlan,
            CutIndex = cutStage.Index,
        };
    }

    private static string Label(Stage stage) => stage.SystemName is { } n ? $"'{n}'" : $"'{stage.Id.Value.Value:D}'";

    /// <summary>
    /// What last ran a step (a matrix cell): for a deploy step, its environment's last successful deploy and any newer
    /// attempt that did not succeed; for any other step, its newest successful attempt (a rollback run's counts as the
    /// build it went back to).
    /// </summary>
    /// <param name="Current">The build of the last success; 0 when it never succeeded (only <see cref="Attempted"/>).</param>
    /// <param name="CurrentOutput">The output of the last success (null when none or it had none).</param>
    private sealed record Ran(PlanUnit Unit, int Current, int? Attempted, Id<PipelineVersion>? VersionId, DateTimeOffset At,
        string? CurrentOutput = null, string? CurrentStamp = null)
    {
        /// <summary>The newest build that may have reached the step's target.</summary>
        public int Newest => Math.Max(Current, Attempted ?? 0);
    }

    private Ran? LastRan(PlanUnit unit, IReadOnlyList<EnvironmentView> environments, IReadOnlyList<Run> pipelineRuns)
    {
        if (unit.Step.Env is { } env)
        {
            var view = environments.FirstOrDefault(e => e.Newest.StepName == unit.Name && e.Newest.Env == env);
            if (view is null)
                return null;
            var good = view.LastSucceeded;
            return new Ran(unit, good?.Build ?? 0, view.Attempted?.Build, good?.VersionId ?? view.Newest.VersionId, view.Newest.DeployedAt,
                good?.Output, good?.VersionStamp);
        }

        Ran? last = null;
        foreach (var run in pipelineRuns)
        {
            var attempt = attempts.ListForStep(run.Id, unit.Name).LastOrDefault(a => a.Status is AttemptStatus.Succeeded);
            if (attempt?.FinishedAt() is not { } at || last is not null && at <= last.At)
                continue;
            var buildRun = run;
            if (run.Rollback is { } rollback)
            {
                if (!rollback.TryGetStep(unit.Name, out var step) || !runs.TryGet(step.TargetRunId, out var target))
                    continue;
                buildRun = target;
            }
            last = new Ran(unit, buildRun.Number, null, buildRun.VersionId, at, attempt.Output?.Json, buildRun.VersionStamp);
        }
        return last;
    }

    /// <summary>Step <paramref name="ran"/> going back to build <paramref name="target"/>: the input to rerun it with, or why it can't.</summary>
    private PlannedStep Rerun(Id<Pipeline> pipelineId, Ran ran, int target, IReadOnlySet<string>? setSecrets)
    {
        var unit = ran.Unit;
        IReadOnlyList<string>? unset = setSecrets is null ? null : [.. unit.Step.Secrets.Where(s => !setSecrets.Contains(s))];
        var isOverride = unit.Step.RollbackAction;
        string? targetOutput = null;
        PlannedStep Step(Run? targetRun, Deployment? deployment, string? input, string? problem) =>
            new(unit.Name, unit.Step.Env, ran.Current, ran.Attempted, target, targetRun, deployment, input, deployment?.Commit, problem, ran.At,
                unset is { Count: > 0 } ? unset : null, isOverride,
                isOverride && targetRun is not null && problem is null ? ContextJson(targetRun, targetOutput, ran) : null);

        if (!runs.TryGetByNumber(pipelineId, target, out var targetRun))
            return Step(null, null, null, $"the run of build #{target} is gone");

        Deployment? deployment = null;
        string? input;
        if (unit.Step.Env is not null)
        {
            deployment = TargetDeployment(pipelineId, unit.Name, target);
            if (deployment is null)
                return Step(targetRun, null, null, $"build #{target} has no successful deploy of it on record");
            input = deployment.Input;
            targetOutput = deployment.Output;
        }
        else
        {
            var attempt = attempts.ListForStep(targetRun.Id, unit.Name).LastOrDefault(a => a.Status is AttemptStatus.Succeeded);
            if (attempt is null)
                return Step(targetRun, null, null, $"build #{target} never ran it successfully");
            input = attempt.Input;
            targetOutput = attempt.Output?.Json;
        }

        if (ran.VersionId is { } current && targetRun.VersionId != current)
            return Step(targetRun, deployment, input,
                $"build #{target} ran on pipeline version {targetRun.VersionNumber}, #{ran.Newest} on another; " +
                "a rollback only goes back within one pipeline version (use helm rollback to cross versions)");
        if (!versions.TryGet(targetRun.VersionId, out var version) || string.IsNullOrEmpty(version.BinaryKey))
            return Step(targetRun, deployment, input, $"the compiled pipeline version {targetRun.VersionNumber} of build #{target} is gone");
        if (targetRun.ConfigSnapshot is { } snapshot && !snapshots.TryGetByNumber(targetRun.PipelineId, snapshot, out _))
            return Step(targetRun, deployment, input, $"config #{snapshot} of build #{target} is gone");
        // A rollback action decides itself what to do with an image tarball; it still needs the recorded input.
        return Step(targetRun, deployment, input, isOverride ? Readable(input) : Reproducible(input));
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

    /// <summary>The plan to resolve the stage name in: the version of what was deployed last, else the active version.</summary>
    private Result<(PipelineVersion Version, RunPlan Plan)> ReferencePlan(Id<Pipeline> pipelineId, IReadOnlyList<EnvironmentView> environments)
    {
        if (environments.Select(e => e.LastSucceeded).OfType<Deployment>().MaxBy(d => d.DeployedAt) is { } newest
            && runs.TryGet(newest.BuildRun, out var run))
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
    /// Runs (not rollback runs) healthy in the cut's stage of <paramref name="stage"/>, newest first: older than
    /// <paramref name="below"/>, or that build itself when <paramref name="orAt"/> (a deploy there did not finish).
    /// </summary>
    private IEnumerable<Run> Healthy(IReadOnlyList<Run> pipelineRuns, StageRef cut, PlanStage stage, int below, bool orAt, int? atMost) =>
        pipelineRuns
            .Where(r => r.Rollback is null && (r.Number < below || orAt && r.Number == below) && (atMost is not { } m || r.Number <= m))
            .OrderByDescending(r => r.Number)
            .Where(r => Healthy(r, cut, stage));

    /// <summary>
    /// A run is healthy in a stage when it took the stage, every step there succeeded (a step a handler skipped did not),
    /// and each deploy step there applied (a successful deployment record). Later stages of the run do not matter. The
    /// stage is found in the run's own plan by id, systemName or step names.
    /// </summary>
    public bool Healthy(Run run, StageRef cut, PlanStage stage)
    {
        if (plans.ForRun(run).TryPickProblems(out _, out var plan) || !StageScheduler.TryParseInput(run.Input, out var input))
            return false;
        var probe = cut with { StageId = stage.Stage.Id, SystemName = stage.Stage.SystemName, Steps = [.. stage.Steps.Select(s => s.Name)] };
        var index = RollbackCut.IndexIn(plan, probe);
        if (index < 0)
            return false;
        var own = plan.Stages[index];
        if (own.EvaluateWhen(input) is not null || own.Units.Count == 0)
            return false;
        foreach (var unit in own.Units)
        {
            var latest = attempts.ListForStep(run.Id, unit.Name).LastOrDefault();
            if (latest?.Status is not AttemptStatus.Succeeded)
                return false;
            if (unit.Step.Env is not null && !(deploymentStore.TryGet(Deployment.IdOf(latest.Id), out var applied) && applied.Succeeded))
                return false;
        }
        return true;
    }

    /// <summary>The newest successful deployment build <paramref name="build"/>'s own run made of <paramref name="step"/>.</summary>
    private Deployment? TargetDeployment(Id<Pipeline> pipelineId, string step, int build) =>
        deploymentStore.List()
            .Where(d => d.PipelineId == pipelineId && d.StepName == step && !d.IsRollback && d.RunNumber == build && d.Succeeded)
            .MaxBy(d => d.DeployedAt);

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

    private IReadOnlyList<RollbackCandidate> CandidatesFor(
        IReadOnlyList<Run> pipelineRuns, StageRef cut, RunPlan refPlan, PlanStage cutStage, IReadOnlyList<EnvironmentView> environments)
    {
        foreach (var stage in refPlan.Stages.Where(s => s.Index >= cutStage.Index))
        {
            var ran = stage.Units.Select(u => LastRan(u, environments, pipelineRuns)).OfType<Ran>().ToList();
            if (ran.Count == 0)
                continue;
            var now = ran.Max(r => r.Newest);
            var version = ran.Select(r => r.VersionId).FirstOrDefault(v => v is not null);
            var deploy = stage.Units.FirstOrDefault(u => u.Step.Env is not null);
            return Healthy(pipelineRuns, cut, stage, below: now, orAt: ran.Any(r => r.Attempted is not null), atMost: null)
                .Where(r => version is null || r.VersionId == version)
                .Select(r =>
                {
                    var d = deploy is null ? null : TargetDeployment(r.PipelineId, deploy.Name, r.Number);
                    return new RollbackCandidate(r.Number, r.VersionStamp, d?.Commit, d?.DeployedAt ?? r.CreatedAt);
                })
                .Take(20)
                .ToList();
        }
        return [];
    }
}
