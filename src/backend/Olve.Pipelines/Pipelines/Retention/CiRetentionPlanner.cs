using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Runs;

namespace Olve.Pipelines.Pipelines.Retention;

/// <summary>The CI runs and builds a sweep removes.</summary>
public sealed record CiRetentionPlan(IReadOnlyList<CiRun> ExpiredRuns, IReadOnlyList<CiBuild> ExpiredBuilds);

/// <summary>
/// Which CI state is no longer needed. A CI run goes once it finished, is beyond its pipeline's latest
/// <see cref="KeepLatestRuns"/> CI runs, and every pull request it tested was closed more than <see cref="ClosedFor"/>
/// ago (one no longer tracked counts from the run's finish). A build of a pull request's own definition goes once no
/// running run, open pull request's latest run or live preview uses it. A run whose attempts a kept run reused
/// stays (the reused attempt's files and log are its), and so does a run a live preview refers to. Pure.
/// </summary>
public static class CiRetentionPlanner
{
    /// <summary>What the reliability report reads by default.</summary>
    public const int KeepLatestRuns = CiReliabilityService.DefaultRuns;

    public static readonly TimeSpan ClosedFor = TimeSpan.FromDays(30);

    public static CiRetentionPlan Plan(DateTimeOffset now, IReadOnlyList<CiRun> runs, IReadOnlyList<CiAttempt> attempts,
        IReadOnlyList<PullRequest> pulls, IReadOnlyList<CiBuild> builds, IReadOnlyList<Preview> previews)
    {
        var pullsByNumber = pulls.ToDictionary(p => (p.PipelineId, p.Number));
        var live = previews.Where(p => p.State is not PreviewState.Removed).ToList();
        var previewRuns = live.SelectMany(p => p.CloseRun is { } close ? [p.DeployedBy, close] : new[] { p.DeployedBy }).ToHashSet();

        var latest = runs.GroupBy(r => r.PipelineId)
            .SelectMany(g => g.OrderByDescending(r => r.Number).Take(KeepLatestRuns))
            .Select(r => r.Id)
            .ToHashSet();

        var expired = runs
            .Where(r => r.Status is not RunStatus.Running && !latest.Contains(r.Id) && !previewRuns.Contains(r.Id) && PullsClosed(r))
            .Select(r => r.Id)
            .ToHashSet();

        var runOfAttempt = attempts.ToDictionary(a => a.Id, a => a.RunId);
        foreach (var attempt in attempts.Where(a => a.ReusedFrom is not null && !expired.Contains(a.RunId)))
        {
            if (runOfAttempt.TryGetValue(attempt.ReusedFrom!.AttemptId, out var origin))
                expired.Remove(origin);
        }

        var inUse = runs.Where(r => r.OwnDefinition && (r.Status is RunStatus.Running || previewRuns.Contains(r.Id)))
            .Concat(runs.Where(r => r.Kind is CiRunKind.Pull)
                .GroupBy(r => (r.PipelineId, r.Pull))
                .Where(g => pullsByNumber.TryGetValue(g.Key, out var pull) && pull.State is PullRequestState.Open)
                .Select(g => g.MaxBy(r => r.Number)!)
                .Where(r => r.OwnDefinition))
            .Select(r => (r.PipelineId, r.TestedSha))
            .ToHashSet();

        return new CiRetentionPlan(
            [.. runs.Where(r => expired.Contains(r.Id)).OrderBy(r => r.PipelineId.Value.Value).ThenBy(r => r.Number)],
            [.. builds.Where(b => b.Status is not CiBuildStatus.Building && !inUse.Contains((b.PipelineId, b.CommitSha)))
                .OrderBy(b => b.PipelineId.Value.Value).ThenBy(b => b.CommitSha, StringComparer.Ordinal)]);

        bool PullsClosed(CiRun run)
        {
            var numbers = run.IsQueue ? (run.Batch ?? []).Select(b => b.Number) : [run.Pull];
            return numbers.All(number => pullsByNumber.TryGetValue((run.PipelineId, number), out var pull)
                ? pull.State is not PullRequestState.Open && now - pull.UpdatedAt > ClosedFor
                : now - (run.FinishedAt ?? run.CreatedAt) > ClosedFor);
        }
    }
}
