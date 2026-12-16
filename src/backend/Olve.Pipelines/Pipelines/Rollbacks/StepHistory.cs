using System.Text.Json;
using Olve.Pipelines.Pipelines.Runs;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>
/// What a step last ran, read from run history alone (every step and stage alike): its newest successful attempt, and a
/// newer attempt that started its step Job and did not succeed. An attempt of a rollback run counts as the build that
/// rollback went back to. Rollback planning and retention both read it.
/// </summary>
public static class StepHistory
{
    /// <param name="Success">The newest succeeded attempt of the step, by finish time; null when it never succeeded.</param>
    /// <param name="SuccessBuild">The build it ran (for a rollback run's attempt, the target run).</param>
    /// <param name="Unsettled">A newer attempt that started running the step (past any preflight) and did not succeed:
    /// failed, lost, cancelled after it started, or still running. It may have applied part of its build.</param>
    /// <param name="UnsettledBuild">The build that attempt ran.</param>
    public sealed record Last(Attempt? Success, Run? SuccessBuild, Attempt? Unsettled, Run? UnsettledBuild);

    /// <summary>The attempt ran its step Job, past any preflight (a preflight only checks, so it never applies anything).</summary>
    public static bool Started(Attempt attempt) =>
        attempt.StartedAt() is not null && (attempt.Preflight is null || attempt.Preflight.PassedAt is not null);

    /// <summary>The attempt started and did not succeed, or is still running. A skip applied nothing.</summary>
    public static bool IsUnsettled(Attempt attempt) =>
        Started(attempt) && attempt.Status is AttemptStatus.Failed or AttemptStatus.Cancelled or AttemptStatus.InProgress;

    /// <summary>
    /// The step's history over <paramref name="attempts"/> (any runs' attempts of one step), with <paramref name="buildOf"/>
    /// naming the build an attempt ran (null: its run is gone, so it is left out).
    /// </summary>
    public static Last Of(IEnumerable<Attempt> attempts, Func<Attempt, Run?> buildOf)
    {
        Attempt? success = null;
        Run? successBuild = null;
        var started = new List<Attempt>();
        foreach (var attempt in attempts)
        {
            if (attempt.Status is AttemptStatus.Succeeded && attempt.FinishedAt() is { } at)
            {
                if (success is not null && at <= success.FinishedAt()!.Value || buildOf(attempt) is not { } build)
                    continue;
                success = attempt;
                successBuild = build;
            }
            else if (IsUnsettled(attempt))
                started.Add(attempt);
        }

        var since = success?.FinishedAt();
        foreach (var attempt in started.OrderByDescending(a => a.StartedAt()))
        {
            if (since is { } s && attempt.StartedAt() <= s)
                break;
            if (buildOf(attempt) is { } build)
                return new Last(success, successBuild, attempt, build);
        }
        return new Last(success, successBuild, null, null);
    }

    /// <summary>
    /// The build an attempt of <paramref name="run"/> ran: the run itself, or for a rollback run the build it took that
    /// step back to. Null when that run is gone.
    /// </summary>
    public static Run? BuildOf(Run run, string stepName, Func<Id<Run>, Run?> runOf) =>
        run.Rollback is not { } rollback ? run
        : rollback.TryGetStep(stepName, out var step) ? runOf(step.TargetRunId)
        : null;

    /// <summary>The commit a step input names: its <c>source.sha</c> (the library deploys' <c>Source</c>), else <paramref name="pushSha"/>.</summary>
    public static string? CommitOf(string? input, string? pushSha)
    {
        if (input is not null)
        {
            try
            {
                using var doc = JsonDocument.Parse(input);
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("source", out var source)
                    && source.ValueKind == JsonValueKind.Object
                    && source.TryGetProperty("sha", out var sha)
                    && sha.ValueKind == JsonValueKind.String
                    && sha.GetString() is { Length: > 0 } value)
                    return value;
            }
            catch (JsonException)
            {
            }
        }
        return pushSha;
    }

    /// <summary>
    /// The branch head the run's push trigger fired for. A rerun (<c>pl run rerun</c>) is a manual run, so it takes the
    /// pushed head of the run it re-runs, as long as its input is the same (a changed input may name another commit).
    /// </summary>
    public static string? PushShaOf(Run run, Func<Id<Run>, Run?> runOf)
    {
        var seen = new HashSet<Id<Run>>();
        while (run.Trigger.Origin?.PushSha is null && run.RerunOf is { } of && seen.Add(run.Id)
               && runOf(of) is { } original && original.Input == run.Input)
            run = original;
        return run.Trigger.Origin?.PushSha;
    }
}
