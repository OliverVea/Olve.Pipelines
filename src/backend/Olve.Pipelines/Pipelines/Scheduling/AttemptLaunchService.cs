using System.Globalization;
using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Rollbacks;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines.Scheduling;

/// <summary>
/// Everything the harness executor needs to launch one attempt as a K8s Job, derived from the
/// attempt, its run and the run's pinned version — so the executor re-derives nothing.
/// </summary>
/// <param name="Step">The step as declared in the pinned manifest: image, kind, declared secrets
/// (inject each as a same-named env var via <c>secretKeyRef</c>), timeout, config.</param>
/// <param name="InputJson">The <c>input.json</c> to upload (compact JSON; the step's input keys, plus <c>$config</c>
/// from the run's pinned config when the step declares config).</param>
/// <param name="FileRefs">File refs in the input: one presigned GET per ref in <c>OLVE_FILE_URLS</c>
/// (key <see cref="AttemptFileRef.FileKey"/>, object <see cref="AttemptFileRef.StorageKey"/>).</param>
/// <param name="Environment">The service-provided harness variables (src/sdk/README.md "Environment").
/// The executor adds <c>OLVE_RESULT_URL</c>, <c>OLVE_FILE_URLS</c>, <c>OLVE_DIR</c>, <c>TMPDIR</c> and secrets.</param>
/// <param name="BinaryKey">Garage key of the version's compiled harness (<c>step.tar.gz</c>).</param>
/// <param name="AttemptPrefix">Garage prefix for this attempt's <c>output.json</c>, <c>files/</c> and <c>log</c>.</param>
public sealed record AttemptLaunchSpec(
    Attempt Attempt,
    Run Run,
    PipelineVersion Version,
    StepDescriptor Step,
    string InputJson,
    string? InputHash,
    IReadOnlyList<AttemptFileRef> FileRefs,
    IReadOnlyDictionary<string, string> Environment,
    string BinaryKey,
    string AttemptPrefix)
{
    /// <summary>The select cases the step sits in, from the run's effective plan (<c>OLVE_CASES</c>).</summary>
    public IReadOnlyList<string> Cases { get; init; } = [];

    /// <summary>The run's effective plan (callback URLs cover its steps).</summary>
    public RunPlan? Plan { get; init; }

    /// <summary>The cell the attempt runs, for a matrix step (<c>OLVE_CELL</c>); <see cref="Step"/> is then the matrix step.</summary>
    public MatrixCell? Cell { get; init; }

    /// <summary>The attempt runs the step's own rollback action (harness <c>rollback &lt;step&gt;</c>), not the step.</summary>
    public bool RollbackAction { get; init; }
}

/// <summary>Builds <see cref="AttemptLaunchSpec"/>s. Stateless query (transient).</summary>
public class AttemptLaunchService(RunService runs, AttemptService attempts, PipelineVersionService versions, RunPlanCache plans)
{
    public Result<AttemptLaunchSpec> Get(Id<Attempt> attemptId)
    {
        if (!attempts.TryGet(attemptId, out var attempt))
            return new NotFoundProblem("Attempt '{0}' not found.", attemptId);
        if (!runs.TryGet(attempt.RunId, out var run))
            return new NotFoundProblem("Run '{0}' of attempt '{1}' not found.", attempt.RunId, attemptId);
        if (!versions.TryGet(run.VersionId, out var version))
            return new NotFoundProblem("Version {0} of run #{1} not found.", run.VersionNumber, run.Number);
        if (plans.ForRun(run).TryPickProblems(out var problems, out var plan))
            return problems;
        if (!plan.TryGetUnit(attempt.StepName, out var stage, out var unit))
            return new ResultProblem("Version {0} has no step '{1}'.", run.VersionNumber, attempt.StepName);
        var step = unit.Step;
        if (attempt.Input is not { } input)
            return new ResultProblem("Attempt {0} of step '{1}' in run #{2} has no input (it was not scheduled to run).",
                attempt.Number, attempt.StepName, run.Number);

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["OLVE_PIPELINE"] = run.PipelineId.Value.Value.ToString("D", CultureInfo.InvariantCulture),
            ["OLVE_RUN_ID"] = run.Id.Value.Value.ToString("D", CultureInfo.InvariantCulture),
            ["OLVE_RUN"] = run.Number.ToString(CultureInfo.InvariantCulture),
            ["OLVE_ATTEMPT"] = attempt.Number.ToString(CultureInfo.InvariantCulture),
            ["OLVE_VERSION_STAMP"] = run.VersionStamp,
        };

        var delivered = ConfigDelivery.WithConfig(input, step, run.Config);
        var action = run.Rollback is { } rollback && rollback.UsesAction(attempt.StepName);
        if (action)
        {
            if (RollbackContext(run, run.Rollback!, attempt.StepName).TryPickProblems(out var contextProblems, out var context))
                return contextProblems;
            delivered = WithRollbackContext(delivered, context);
        }
        return new AttemptLaunchSpec(
            attempt, run, version, step, delivered, attempt.InputHash,
            AttemptFileRefs.Extract(delivered), environment, version.BinaryKey, StorageLayout.AttemptPrefix(attempt))
        { Cases = stage.Cases, Plan = plan, Cell = unit.Cell, RollbackAction = action };
    }

    /// <summary>The key of a rollback action's context in its <c>input.json</c>, beside <c>$config</c>.</summary>
    public const string RollbackKey = "$rollback";

    /// <summary>
    /// A rollback action's <c>input.json</c>: the input plus <c>$rollback</c> (the target and current builds with their
    /// recorded outputs). The attempt's own input stays without it.
    /// </summary>
    private static string WithRollbackContext(string inputJson, JsonObject context)
    {
        var node = JsonNode.Parse(inputJson) as JsonObject ?? new JsonObject();
        node[RollbackKey] = context;
        return node.ToJsonString();
    }

    /// <summary>
    /// <c>{target: {run, version, output}, current: {run, version, output} | null}</c>: the target build's output of the
    /// unit, and the newest other success of it (a rollback run's counts as its target build); current is null when
    /// there is none.
    /// </summary>
    private Result<JsonObject> RollbackContext(Run run, RollbackInfo rollback, string unit)
    {
        if (!runs.TryGet(rollback.TargetRunId, out var target))
            return new NotFoundProblem("Run #{0}, which rollback run #{1} deploys, is gone.", rollback.TargetRunNumber, run.Number);
        attempts.TryGetLatestSucceeded(target.Id, unit, out var targetAttempt);

        var current = runs.ListByPipeline(run.PipelineId)
            .Where(r => r.Id != run.Id)
            .SelectMany(r => attempts.ListForStep(r.Id, unit))
            .Where(a => a.Status is AttemptStatus.Succeeded && a.FinishedAt() is not null)
            .MaxBy(a => a.FinishedAt());
        Run? currentBuild = null;
        if (current is not null && runs.TryGet(current.RunId, out var currentRun))
            currentBuild = currentRun.Rollback is { } r && runs.TryGet(r.TargetRunId, out var back) ? back : currentRun;

        return new JsonObject
        {
            ["target"] = Build(target, targetAttempt),
            ["current"] = currentBuild is null ? null : Build(currentBuild, current),
        };
    }

    private static JsonObject Build(Run build, Attempt? attempt) => new()
    {
        ["run"] = build.Number,
        ["version"] = build.VersionStamp,
        ["output"] = attempt?.Output?.Json is { Length: > 0 } json ? JsonNode.Parse(json) : null,
    };
}
