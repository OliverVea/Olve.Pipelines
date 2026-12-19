using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Olve.Pipelines.Configuration;
using Olve.Pipelines.GitHub;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Sync;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.Shared;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Results;
using Olve.Utilities.Ids;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.UnitTests.Ci;

/// <summary>A clock tests move by hand: <see cref="GetUtcNow"/> and timers (<c>Task.Delay</c>) follow <see cref="Advance"/>.</summary>
internal sealed class CiClock : TimeProvider
{
    private TimeSpan _elapsed;

    public static readonly DateTimeOffset Start = DateTimeOffset.Parse("2026-11-15T10:00:00Z");

    public override DateTimeOffset GetUtcNow() => Start + _elapsed;

    public void Advance(TimeSpan by)
    {
        List<Action> due = [];
        lock (_timers)
        {
            _elapsed += by;
            foreach (var timer in _timers.Where(t => t.Due <= _elapsed).ToList())
            {
                _timers.Remove(timer);
                due.Add(timer.Fire);
            }
        }

        foreach (var fire in due) fire();
    }

    private readonly List<Timer> _timers = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new Timer(this, () => callback(state));
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class Timer(CiClock clock, Action fire) : ITimer
    {
        public TimeSpan Due { get; private set; }

        public void Fire() => fire();

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (clock._timers)
            {
                clock._timers.Remove(this);
                if (dueTime == Timeout.InfiniteTimeSpan) return true;
                Due = clock._elapsed + dueTime;
                clock._timers.Add(this);
            }

            return true;
        }

        public void Dispose()
        {
            lock (clock._timers) clock._timers.Remove(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>Timers waiting.</summary>
    public int Pending
    {
        get
        {
            lock (_timers) return _timers.Count;
        }
    }
}

/// <summary>GitHub as CI reads it: each pull request's answers in order (the last repeats), commits and comparisons.</summary>
internal sealed class FakeGitHub : IPullRequestSource
{
    public Dictionary<int, Queue<GitHubPullRequest>> Pulls { get; } = [];
    public Dictionary<string, GitHubGitCommit> Commits { get; } = [];
    public Dictionary<string, IReadOnlyList<string>> ChangedFiles { get; } = [];

    public void Answer(params GitHubPullRequest[] answers) =>
        Pulls[answers[0].Number] = new Queue<GitHubPullRequest>(answers);

    public Task<Result<IReadOnlyList<GitHubPullRequest>>> ListOpenAsync(PipelineConfigBinding binding, CancellationToken ct = default) =>
        Task.FromResult(Result.Success<IReadOnlyList<GitHubPullRequest>>([.. Pulls.Values.Select(q => q.Peek()).Where(p => p.State == "open")]));

    public Task<Result<GitHubPullRequest?>> GetAsync(PipelineConfigBinding binding, int number, CancellationToken ct = default)
    {
        if (!Pulls.TryGetValue(number, out var answers))
            return Task.FromResult(Result.Success<GitHubPullRequest?>(null));
        return Task.FromResult(Result.Success<GitHubPullRequest?>(answers.Count > 1 ? answers.Dequeue() : answers.Peek()));
    }

    public Task<Result<GitHubGitCommit>> GetCommitAsync(PipelineConfigBinding binding, string sha, CancellationToken ct = default) =>
        Task.FromResult(Commits.TryGetValue(sha, out var commit)
            ? Result.Success(commit)
            : Result.Success(new GitHubGitCommit(sha, new GitHubShaRef("tree-" + sha), [new GitHubShaRef(CiScenario.MainSha)])));

    public Task<Result<IReadOnlyList<string>>> ChangedFilesAsync(PipelineConfigBinding binding, string @base, string head, CancellationToken ct = default) =>
        Task.FromResult(Result.Success(ChangedFiles.TryGetValue(head, out var files) ? files : (IReadOnlyList<string>)["src/app.cs"]));
}

/// <summary>
/// The merge queue's side of GitHub: branches as heads, commits made by merges with trees that compose (a tree after
/// merging head <c>a…</c> onto tree <c>t</c> is <c>t+a</c>, whether merged into the batch branch or landed by rebase), so
/// the queue's tree checks hold exactly when GitHub would land what was tested. Merging a pull request also answers
/// it as merged through <see cref="FakeGitHub"/>.
/// </summary>
internal sealed class FakeQueueGitHub(FakeGitHub github) : ICiQueueGitHub
{
    private readonly Lock _gate = new();
    private int _commits;

    public Dictionary<string, string> Heads { get; } = new() { ["main"] = CiScenario.MainSha };
    public HashSet<string> Conflicts { get; } = [];
    public List<string> Created { get; } = [];
    public List<string> Deleted { get; } = [];
    public List<int> Merged { get; } = [];

    /// <summary>Answers for <see cref="MergePullAsync"/> in order (the merge itself still happens for <see cref="GitHubWriteOutcome.Retry"/>
    /// when <c>Lost</c>); empty = merged.</summary>
    public Queue<(GitHubWriteOutcome Outcome, bool Lost)> MergeAnswers { get; } = new();

    /// <summary>Runs after a pull request is merged, before the queue checks the branch (e.g. a push outside the queue).</summary>
    public Action<int>? AfterMerge { get; set; }

    public string TreeOf(string sha) => github.Commits.TryGetValue(sha, out var commit) ? commit.Tree.Sha : "tree-" + sha;

    public Task<Result<string>> BranchHeadAsync(PipelineConfigBinding binding, string branch, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(Heads.TryGetValue(branch, out var head)
                ? Result.Success(head)
                : Result.Failure<string>(new ResultProblem("no branch '{0}'", branch)));
    }

    public Task<GitHubWrite> CreateBranchAsync(PipelineConfigBinding binding, string branch, string sha, CancellationToken ct)
    {
        lock (_gate)
        {
            if (Heads.ContainsKey(branch))
                return Task.FromResult(new GitHubWrite(GitHubWriteOutcome.Refused, 422, Message: "Reference already exists"));
            Heads[branch] = sha;
            Created.Add(branch);
            return Task.FromResult(new GitHubWrite(GitHubWriteOutcome.Done, 201));
        }
    }

    public Task<GitHubWrite> DeleteBranchAsync(PipelineConfigBinding binding, string branch, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!Heads.Remove(branch))
                return Task.FromResult(new GitHubWrite(GitHubWriteOutcome.Refused, 422, Message: "Reference does not exist"));
            Deleted.Add(branch);
            return Task.FromResult(new GitHubWrite(GitHubWriteOutcome.Done, 204));
        }
    }

    public Task<GitHubWrite> MergeIntoAsync(PipelineConfigBinding binding, string branch, string head, string message, CancellationToken ct)
    {
        lock (_gate)
        {
            if (Conflicts.Contains(head))
                return Task.FromResult(new GitHubWrite(GitHubWriteOutcome.Conflict, 409, Message: "Merge conflict"));
            var (sha, tree) = Commit(Heads[branch], head);
            Heads[branch] = sha;
            return Task.FromResult(new GitHubWrite(GitHubWriteOutcome.Done, 201, sha, tree));
        }
    }

    public Task<GitHubWrite> MergePullAsync(PipelineConfigBinding binding, int number, string headSha, CancellationToken ct)
    {
        (GitHubWriteOutcome Outcome, bool Lost) answer;
        lock (_gate)
        {
            answer = MergeAnswers.Count > 0 ? MergeAnswers.Dequeue() : (GitHubWriteOutcome.Done, false);
            if (answer.Outcome == GitHubWriteOutcome.Done || answer.Lost)
            {
                (Heads["main"], _) = Commit(Heads["main"], headSha);
                Merged.Add(number);
                var pull = github.Pulls[number].Peek();
                github.Answer(pull with { State = "closed", MergedAt = DateTimeOffset.Parse("2026-11-15T11:00:00Z") });
            }
        }

        if (answer.Outcome == GitHubWriteOutcome.Done || answer.Lost)
            AfterMerge?.Invoke(number);
        return Task.FromResult(new GitHubWrite(answer.Outcome, answer.Outcome switch
        {
            GitHubWriteOutcome.Done => 200,
            GitHubWriteOutcome.Refused => 405,
            GitHubWriteOutcome.Denied => 403,
            _ => 502,
        }, Message: answer.Outcome == GitHubWriteOutcome.Refused ? "Required status check \"olve/merge-queue\" is expected." : null));
    }

    private (string Sha, string Tree) Commit(string onto, string head)
    {
        var sha = $"c{++_commits:D39}";
        var tree = $"{TreeOf(onto)}+{head[..1]}";
        github.Commits[sha] = new GitHubGitCommit(sha, new GitHubShaRef(tree), [new GitHubShaRef(onto), new GitHubShaRef(head)]);
        return (sha, tree);
    }
}

/// <summary>GitHub's statuses endpoint: records each post; answers from <see cref="Outcomes"/> in order, then Posted.</summary>
internal sealed class FakeCommitStatuses : ICommitStatusClient
{
    private readonly Lock _gate = new();

    public List<(string Sha, CiCommitStatus Status)> Posted { get; } = [];
    public Queue<(CommitStatusOutcome, int?)> Outcomes { get; } = new();

    /// <summary>Runs before each post answers (e.g. a newer state arriving while one is in flight).</summary>
    public Action? DuringPost { get; set; }

    public Task<(CommitStatusOutcome Outcome, int? Code)> PostAsync(PipelineConfigBinding binding, string sha, CiCommitStatus status, CancellationToken ct)
    {
        DuringPost?.Invoke();
        lock (_gate)
        {
            var answer = Outcomes.Count > 0 ? Outcomes.Dequeue() : (CommitStatusOutcome.Posted, 201);
            if (answer.Item1 == CommitStatusOutcome.Posted)
                Posted.Add((sha, status));
            return Task.FromResult(answer);
        }
    }
}

/// <summary>Builds of pull requests' own definitions, finished by the test: each commit's build waits for <see cref="Finish"/>.</summary>
internal sealed class FakeCiBuilder : ICiDefinitionBuilder
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TaskCompletionSource<Result<string>>> _builds = [];
    private readonly Dictionary<string, TaskCompletionSource> _started = [];

    public List<string> Started { get; } = [];
    public List<string> Deleted { get; } = [];
    public HashSet<string> Binaries { get; } = [];

    private TaskCompletionSource<Result<string>> For(string sha)
    {
        lock (_gate)
        {
            if (!_builds.TryGetValue(sha, out var tcs))
                _builds[sha] = tcs = new TaskCompletionSource<Result<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
            return tcs;
        }
    }

    /// <summary>Completes once the build of <paramref name="sha"/> has started.</summary>
    public Task WhenStarted(string sha) => StartedSignal(sha).Task;

    private TaskCompletionSource StartedSignal(string sha)
    {
        lock (_gate)
        {
            if (!_started.TryGetValue(sha, out var tcs))
                _started[sha] = tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return tcs;
        }
    }

    public void Finish(string sha, Result<string> result)
    {
        For(sha).SetResult(result);
        if (!result.TryPickProblems(out _))
            lock (_gate) Binaries.Add(sha);
    }

    public Task<Result<string>> BuildAsync(PipelineConfigBinding binding, string commitSha, CancellationToken ct)
    {
        lock (_gate) Started.Add(commitSha);
        StartedSignal(commitSha).TrySetResult();
        return For(commitSha).Task.WaitAsync(ct);
    }

    public Task DeleteAsync(Id<Pipeline> pipelineId, string commitSha)
    {
        lock (_gate) Deleted.Add(commitSha);
        return Task.CompletedTask;
    }

    public Task<bool> BinaryExistsAsync(Id<Pipeline> pipelineId, string commitSha, CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(Binaries.Contains(commitSha));
    }
}

/// <summary>
/// The production wiring (<see cref="ServiceConfiguration.AddPipelineServices"/>) with a bound pipeline whose active
/// version declares CI (the fixture's checkout, then build and test), GitHub faked and time moved by hand.
/// </summary>
internal sealed class CiScenario : IAsyncDisposable
{
    public const string MainSha = "1111111111111111111111111111111111111111";
    public const string BuiltSha = "2222222222222222222222222222222222222222";

    /// <param name="manifestStorage">Where manifests are read from once not in memory; none keeps them all in memory.</param>
    public CiScenario(Action<JsonObject>? manifest = null, Olve.Pipelines.Shared.Persistence.ISnapshotStore? manifestStorage = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create<string, string?>("Ci:Authors:0", PullRequestFixtures.Author)]).Build());
        services.AddSingleton<IPullRequestSource>(GitHub);
        services.AddSingleton<ICiDefinitionBuilder>(Builder);
        services.AddSingleton<ICommitStatusClient>(Statuses);
        QueueGitHub = new FakeQueueGitHub(GitHub);
        services.AddSingleton<ICiQueueGitHub>(QueueGitHub);
        services.AddSingleton(new StorageOptions("bucket", Mode: StorageMode.Ephemeral));
        services.AddPipelineServices();
        if (manifestStorage is not null)
            services.AddSingleton(manifestStorage);
        Provider = services.BuildServiceProvider();
        foreach (var startup in Provider.GetServices<IRunOnStartup>().Where(s => s is PipelineEventRegistration or PipelineVersionEventRegistration
                     or RunEventRegistration or PullRequestEventRegistration or CiEventRegistration))
            Ok(startup.Run());

        Pipeline = TestRunDomain.Pick(Get<PipelineService>().Create("widgets"));
        Binding = TestRunDomain.Pick(Get<PipelineConfigBindingService>().Create(Pipeline.Id, PullRequestFixtures.Repo, "main", ".pipelines", null));
        Version = TestRunDomain.Pick(Get<PipelineVersionService>().Add(Pipeline.Id, ManifestFixture.Edit(node =>
        {
            ManifestFixture.WithCi(node);
            manifest?.Invoke(node);
        }), "sha256:" + Guid.NewGuid().ToString("N"), BuiltSha, new Dictionary<string, int>(), new Dictionary<string, int>()));
        TestRunDomain.Pick(Get<SwitchService>().Switch(Pipeline.Id, Version.Id));
    }

    public CiClock Clock { get; } = new();
    public FakeGitHub GitHub { get; } = new();
    public FakeCiBuilder Builder { get; } = new();
    public FakeCommitStatuses Statuses { get; } = new();
    public FakeQueueGitHub QueueGitHub { get; }
    public ServiceProvider Provider { get; }
    public Pipeline Pipeline { get; }
    public PipelineConfigBinding Binding { get; }
    public PipelineVersion Version { get; }

    public T Get<T>() where T : notnull => Provider.GetRequiredService<T>();

    public CiRunService Runs => Get<CiRunService>();
    public CiAttemptService Attempts => Get<CiAttemptService>();
    public CiTriggerService Trigger => Get<CiTriggerService>();

    /// <summary>A push to pull request <paramref name="number"/>, as the webhook reports it; GitHub then answers with it decided.</summary>
    public void Push(int number, string head, bool? mergeable = true, bool draft = false, bool autoMerge = false, bool queueLabel = false)
    {
        var pull = PullRequestFixtures.Pull(number, headSha: head, draft: draft, mergeable: mergeable, mergeCommitSha: Merge(head),
            updatedAt: Clock.GetUtcNow(), autoMerge: autoMerge, labels: queueLabel ? [PullRequest.QueueLabelName] : []);
        GitHub.Answer(pull);
        Get<PullRequestService>().Observe(Pipeline.Id, "main", pull with { Mergeable = null, MergeCommitSha = null }, Clock.GetUtcNow());
    }

    public void Close(int number, string head, bool merged)
    {
        Clock.Advance(TimeSpan.FromSeconds(1));
        Get<PullRequestService>().Observe(Pipeline.Id, "main",
            PullRequestFixtures.Pull(number, headSha: head, state: "closed", merged: merged, updatedAt: Clock.GetUtcNow()), Clock.GetUtcNow());
    }

    public static string Merge(string head) => "m" + head[1..];

    /// <summary>
    /// A restart as the trigger sees it: its pending starts (in memory) are gone, then the startup hooks run on the
    /// persisted state.
    /// </summary>
    public void Restart()
    {
        Clock.Advance(CiTriggerService.Debounce);
        Trigger.TakeDue();
        if (Provider.GetServices<IRunOnStartup>().OfType<CiStartup>().Single().Run().TryPickProblems(out var problems))
            throw new InvalidOperationException(string.Join("; ", problems.Select(p => p.ToDisplayString())));
    }

    /// <summary>Waits until the builds of own definitions in flight have settled their runs.</summary>
    public Task BuildsSettledAsync() => Get<CiDefinitionService>().InFlight();

    /// <summary>Lets the debounce pass and starts what is due.</summary>
    public async Task SettleAsync()
    {
        Clock.Advance(CiTriggerService.Debounce);
        await Trigger.StartDueAsync(CancellationToken.None);
    }

    public CiRun Run(int number) => Runs.ListByPull(Pipeline.Id, number).Last();

    public CiQueueService Queue => Get<CiQueueService>();
    public CiQueueActions QueueActions => Get<CiQueueActions>();

    /// <summary>One pass of the merge queue.</summary>
    public async Task ProcessQueueAsync()
    {
        // Statuses go out as the hosted delivery would send them, so a merge's own status never waits on an undelivered one.
        await Get<CiStatusDelivery>().DrainAsync();
        await Get<CiQueueProcessor>().ProcessAsync(Pipeline.Id);
        await Get<CiStatusDelivery>().DrainAsync();
    }

    /// <summary>The latest queue run.</summary>
    public CiRun QueueRun() => Runs.ListByPipeline(Pipeline.Id).Where(r => r.IsQueue).MaxBy(r => r.Number)
                               ?? throw new InvalidOperationException("no queue run");

    /// <summary>Every step of the run succeeds (checkout, then build and test).</summary>
    public void SucceedAll(CiRun run)
    {
        Succeed(run, "checkout");
        Succeed(run, "build");
        Succeed(run, "test");
    }

    public CiQueueEntry Entry(int pull) => Queue.Latest(Pipeline.Id, pull) ?? throw new InvalidOperationException($"#{pull} was never queued");

    public CiRun Get(CiRun run) => Runs.TryGet(run.Id, out var current) ? current : throw new InvalidOperationException("run is gone");

    public CiAttempt? Latest(CiRun run, string step) => Attempts.ListForStep(run.Id, step).LastOrDefault();

    public IReadOnlyList<string> Active(CiRun run) =>
        [.. Attempts.ListByRun(run.Id).Where(a => a.Status.IsActive()).Select(a => a.StepName).Order(StringComparer.Ordinal)];

    public void Succeed(CiRun run, string step, string? output = "{}")
    {
        var attempt = Latest(run, step) ?? throw new InvalidOperationException($"no attempt of '{step}'");
        Ok(Attempts.MarkInProgress(attempt.Id));
        Ok(Attempts.MarkSucceeded(attempt.Id, "key", output));
    }

    public void Fail(CiRun run, string step, string reason = "boom")
    {
        var attempt = Latest(run, step) ?? throw new InvalidOperationException($"no attempt of '{step}'");
        Ok(Attempts.MarkInProgress(attempt.Id));
        Ok(Attempts.MarkFailed(attempt.Id, reason, AttemptFailureKind.Handler));
    }

    public void Skip(CiRun run, string step, string reason)
    {
        var attempt = Latest(run, step) ?? throw new InvalidOperationException($"no attempt of '{step}'");
        Ok(Attempts.MarkSkipped(attempt.Id, reason));
    }

    public static void Ok(Result result)
    {
        if (result.TryPickProblems(out var problems))
            throw new InvalidOperationException(string.Join("; ", problems.Select(p => p.FormattedMessage)));
    }

    public ValueTask DisposeAsync() => Provider.DisposeAsync();
}
