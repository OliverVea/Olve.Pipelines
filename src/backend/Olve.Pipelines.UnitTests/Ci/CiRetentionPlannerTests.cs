using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Retention;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Utilities.Ids;

namespace Olve.Pipelines.UnitTests.Ci;

public class CiRetentionPlannerTests
{
    private static readonly DateTimeOffset Now = new(2027, 6, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Id<Pipeline> P = Id.New<Pipeline>();
    private const int Subject = 7;

    public enum Case
    {
        ClosedLongAgo,
        ClosedRecently,
        Open,
        WithinTheLatest,
        Untracked,
        UntrackedRecent,
        Running,
        LivePreview,
        RemovedPreview,
        ReusedByAKeptRun,
        QueueRunWithAnOpenPull,
    }

    private static CiRun Run(int number, int pull, double ageDays, RunStatus status = RunStatus.Succeeded, string? tested = null,
        bool own = false, CiRunKind kind = CiRunKind.Pull, IReadOnlyList<CiBatchPull>? batch = null)
    {
        var at = Now - TimeSpan.FromDays(ageDays);
        var sha = tested ?? number.ToString("x40");
        return new CiRun(Id.New<CiRun>(), P, number, pull, "t", "b", false, sha, sha, "tree" + number, "main", Id.New<PipelineVersion>(), 1, "{}",
            status, at, status is RunStatus.Running ? null : at, OwnDefinition: own, Kind: kind, Batch: batch);
    }

    private static PullRequest Pull(int number, PullRequestState state, double updatedDaysAgo) =>
        new(Id.New<PullRequest>(), P, number, "t", "b", "head", false, state, null, Now - TimeSpan.FromDays(updatedDaysAgo), Now);

    private static CiAttempt Attempt(CiRun run, CiReuse? reusedFrom = null) =>
        new(Id.New<CiAttempt>(), P, run.Id, run.Number, "test", 1, new AttemptStatus.Succeeded(run.CreatedAt, run.CreatedAt), run.CreatedAt, ReusedFrom: reusedFrom);

    /// <summary>The pipeline's latest 200 CI runs, for pull request 1000 (open): the subject is older than all of them.</summary>
    private static List<CiRun> Newer() => [.. Enumerable.Range(1, CiRetentionPlanner.KeepLatestRuns).Select(n => Run(100 + n, 1000, 0))];

    // Each row is one rule; the subject is CI run #7 of pull request #5.
    [Test]
    [Arguments(Case.ClosedLongAgo, true)]
    [Arguments(Case.ClosedRecently, false)]
    [Arguments(Case.Open, false)]
    [Arguments(Case.WithinTheLatest, false)]
    [Arguments(Case.Untracked, true)]
    [Arguments(Case.UntrackedRecent, false)]
    [Arguments(Case.Running, false)]
    [Arguments(Case.LivePreview, false)]
    [Arguments(Case.RemovedPreview, true)]
    [Arguments(Case.ReusedByAKeptRun, false)]
    [Arguments(Case.QueueRunWithAnOpenPull, false)]
    public async Task A_CI_run_goes_only_when_finished_beyond_the_latest_and_its_pull_requests_closed_over_30_days_ago(Case c, bool expired)
    {
        var subject = c switch
        {
            Case.Running => Run(Subject, 5, 400, RunStatus.Running),
            Case.UntrackedRecent => Run(Subject, 5, 29),
            Case.QueueRunWithAnOpenPull => Run(Subject, 0, 400, kind: CiRunKind.Queue,
                batch: [new CiBatchPull(5, "t", "b", "h", "m", "tr"), new CiBatchPull(6, "t", "b", "h", "m", "tr")]),
            _ => Run(Subject, 5, 400),
        };
        var runs = c is Case.WithinTheLatest ? [subject] : Newer().Append(subject).ToList();
        var pulls = new List<PullRequest> { Pull(1000, PullRequestState.Open, 0) };
        pulls.AddRange(c switch
        {
            Case.Untracked or Case.UntrackedRecent => [],
            Case.ClosedRecently => [Pull(5, PullRequestState.Merged, 29)],
            Case.Open => [Pull(5, PullRequestState.Open, 400)],
            Case.QueueRunWithAnOpenPull => [Pull(5, PullRequestState.Merged, 400), Pull(6, PullRequestState.Open, 400)],
            _ => [Pull(5, PullRequestState.Closed, 31)],
        });
        var attempts = new List<CiAttempt> { Attempt(subject) };
        if (c is Case.ReusedByAKeptRun)
            attempts.Add(Attempt(runs[0], new CiReuse(attempts[0].Id, Subject, "test", 1)));
        var previews = c switch
        {
            Case.LivePreview => [new Preview(Id.New<Preview>(), P, 5, PreviewState.Live, subject.Id, Subject, Now)],
            Case.RemovedPreview => new List<Preview> { new(Id.New<Preview>(), P, 5, PreviewState.Removed, subject.Id, Subject, Now) },
            _ => [],
        };

        var plan = CiRetentionPlanner.Plan(Now, runs, attempts, pulls, [], previews);

        await Assert.That(plan.ExpiredRuns.Select(r => r.Number)).IsEquivalentTo(expired ? [Subject] : Array.Empty<int>());
    }

    public enum BuildCase
    {
        OpenPullsLatestRun,
        OpenPullsOlderRun,
        ClosedPull,
        RunningRun,
        LivePreview,
        StillBuilding,
        NoRun,
    }

    [Test]
    [Arguments(BuildCase.OpenPullsLatestRun, false)]
    [Arguments(BuildCase.OpenPullsOlderRun, true)]
    [Arguments(BuildCase.ClosedPull, true)]
    [Arguments(BuildCase.RunningRun, false)]
    [Arguments(BuildCase.LivePreview, false)]
    [Arguments(BuildCase.StillBuilding, false)]
    [Arguments(BuildCase.NoRun, true)]
    public async Task A_build_goes_once_no_running_run_open_pull_requests_latest_run_or_live_preview_uses_it(BuildCase c, bool expired)
    {
        var sha = new string('a', 40);
        var runs = new List<CiRun>();
        var pulls = new List<PullRequest> { Pull(5, c is BuildCase.ClosedPull ? PullRequestState.Closed : PullRequestState.Open, 0) };
        var previews = new List<Preview>();
        switch (c)
        {
            case BuildCase.OpenPullsLatestRun or BuildCase.ClosedPull or BuildCase.StillBuilding:
                runs.Add(Run(1, 5, 1, tested: sha, own: true));
                break;
            case BuildCase.OpenPullsOlderRun:
                runs.Add(Run(1, 5, 1, tested: sha, own: true));
                runs.Add(Run(2, 5, 0, own: true));
                break;
            case BuildCase.RunningRun:
                pulls = [Pull(5, PullRequestState.Closed, 0)];
                runs.Add(Run(1, 5, 1, RunStatus.Running, sha, own: true));
                break;
            case BuildCase.LivePreview:
                runs.Add(Run(1, 5, 1, tested: sha, own: true));
                runs.Add(Run(2, 5, 0, own: true));
                previews.Add(new Preview(Id.New<Preview>(), P, 5, PreviewState.Live, runs[0].Id, 1, Now));
                break;
        }

        var build = new CiBuild(Id.New<CiBuild>(), P, sha, c is BuildCase.StillBuilding ? CiBuildStatus.Building : CiBuildStatus.Succeeded, Now);

        var plan = CiRetentionPlanner.Plan(Now, runs, [], pulls, [build], previews);

        await Assert.That(plan.ExpiredBuilds.Count).IsEqualTo(expired ? 1 : 0);
    }
}
