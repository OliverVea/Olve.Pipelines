using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Runs;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.Jobs;

public class JobRunner(
    IServiceProvider sp,
    JobWatcherRegistry registry,
    JobDispatchSignal signal,
    ILogger<JobRunner> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    public const int DefaultMaxConcurrentJobs = 24;

    /// <summary>
    /// The ceiling on step Jobs running at once, across all pipelines (<c>Jobs:MaxConcurrent</c>); what fits on the
    /// cluster decides below it.
    /// </summary>
    public int MaxConcurrentJobs { get; init; } = DefaultMaxConcurrentJobs;

    public const int DefaultMaxConcurrentCiJobs = 12;

    /// <summary>The ceiling on CI step Jobs running at once, within <see cref="MaxConcurrentJobs"/> (<c>Jobs:MaxConcurrentCi</c>).</summary>
    public int MaxConcurrentCiJobs { get; init; } = DefaultMaxConcurrentCiJobs;

    /// <summary>The counts dispatch uses while the cluster's capacity can't be read.</summary>
    public const int FallbackMaxConcurrentJobs = 8, FallbackMaxConcurrentCiJobs = 3;

    /// <summary>What a step pod requests (<c>Harness:StepCpuRequest</c>, <c>Harness:StepMemoryRequest</c>).</summary>
    public ResourceAmount StepRequest { get; init; } = ResourceAmount.Zero;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        logger.LogInformation("Job runner started: step Jobs start when they fit, at most {MaxConcurrentJobs} at once, {MaxConcurrentCiJobs} of them CI's",
            MaxConcurrentJobs, MaxConcurrentCiJobs);
        var capacity = sp.GetService<ClusterCapacityTracker>();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (capacity is not null) await capacity.RefreshAsync(ct);
                DispatchTick();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Unhandled exception in JobRunner dispatch tick");
            }

            await signal.WaitAsync(PollInterval, ct);
        }
    }

    internal void DispatchTick()
    {
        var tracker = sp.GetService<ClusterCapacityTracker>();
        var plan = tracker?.Plan();
        var unreadable = tracker is not null && plan is null;
        var max = unreadable ? Math.Min(MaxConcurrentJobs, FallbackMaxConcurrentJobs) : MaxConcurrentJobs;
        var maxCi = unreadable ? Math.Min(MaxConcurrentCiJobs, FallbackMaxConcurrentCiJobs) : MaxConcurrentCiJobs;
        JobDispatch.Run([.. CdCandidates(), .. CiCandidates(maxCi)], () => registry.ActiveCount < max, plan);
    }

    /// <summary>A Scheduled attempt creates a pod; an InProgress one reattaches to the pod it has.</summary>
    private ResourceAmount? RequestOf(AttemptStatus status) => status is Scheduled ? StepRequest : null;

    /// <summary>
    /// CI's attempts that want a watcher (Scheduled, or InProgress after a restart). None of CD's per-step rules
    /// apply; a queue run's attempts go first, a draft pull request's after a ready one's.
    /// </summary>
    private List<JobCandidate> CiCandidates(int maxCi)
    {
        using var scope = sp.CreateScope();
        if (scope.ServiceProvider.GetService<CiAttemptService>() is not { } attempts)
            return [];
        var runs = scope.ServiceProvider.GetRequiredService<CiRunService>();
        var pulls = scope.ServiceProvider.GetRequiredService<PullRequestService>();
        return attempts.List()
            .Where(a => a.Status is Scheduled or InProgress && !registry.IsRunning(JobWatchKey.Of(a.Id)))
            .Select(a => new JobCandidate(PriorityOf(a, runs, pulls), a.CreatedAt, () =>
            {
                using var start = sp.CreateScope();
                start.ServiceProvider.GetRequiredService<IJobExecutor>().EnsureRunning(a.Id);
                return true;
            }, () => registry.CiActiveCount < maxCi, RequestOf(a.Status), Ci: true))
            .ToList();
    }

    internal static JobPriority PriorityOf(CiAttempt attempt, CiRunService runs, PullRequestService pulls) =>
        !runs.TryGet(attempt.RunId, out var run) ? JobPriority.ReadyPull
        : run.IsQueue ? JobPriority.MergeQueue
        : run.IsClose ? JobPriority.ReadyPull
        : (pulls.TryGet(run.PipelineId, run.Pull, out var pull) ? pull.Draft : run.Draft) ? JobPriority.DraftPull
        : JobPriority.ReadyPull;

    /// <summary>
    /// CD's attempts that want a watcher: Scheduled ones, and InProgress ones whose watcher is gone (after a restart
    /// they reattach to their Job). A Scheduled attempt waits while another attempt of its (pipeline, step) is in
    /// flight, and a matrix cell while its step has <c>maxParallel</c> cells in flight.
    /// </summary>
    private List<JobCandidate> CdCandidates()
    {
        var attempts = GetActiveAttempts();
        var busyKeys = CollectInProgressKeys(attempts);
        // A cancelled attempt's watcher stays until its pod has stopped (KubernetesJobExecutor): its step is busy until then.
        busyKeys.UnionWith(StoppingKeys(attempts));
        var cellsInFlight = attempts
            .Where(a => a.Status is InProgress || registry.IsRunning(a.Id))
            .GroupBy(MatrixParallelism.GroupOf)
            .ToDictionary(g => g.Key, g => g.Count());

        return attempts
            .Where(a => a.Status is not Waiting && !registry.IsRunning(a.Id))
            .Select(a => new JobCandidate(JobPriority.Deploy, a.CreatedAt, () => TryStart(a, busyKeys, cellsInFlight), Request: RequestOf(a.Status)))
            .ToList();
    }

    private bool TryStart(Attempt attempt, HashSet<StepKey> busyKeys, Dictionary<(Id<Run> Run, string Step), int> cellsInFlight)
    {
        // The busy-key gate holds a Scheduled attempt behind an in-flight attempt for the same
        // (pipeline, step). It must NOT apply to an InProgress attempt: after a restart its watcher is
        // gone but it still owns its key (CollectInProgressKeys added it), so gating it here would
        // make it block itself forever and never reattach to its K8s Job — wedging the pipeline.
        if (attempt.Status is Scheduled && IsBusy(attempt, busyKeys))
        {
            logger.LogDebug(
                "Holding Scheduled attempt '{AttemptId}' of step '{StepName}' — another attempt is already InProgress for the same (pipeline, step) key",
                attempt.Id, attempt.StepName);
            return false;
        }

        using var scope = sp.CreateScope();
        if (attempt.Status is Scheduled && MatrixCells.TryParseName(attempt.StepName, out _)
            && scope.ServiceProvider.GetRequiredService<MatrixParallelism>().LimitOf(attempt) is { } limit)
        {
            var group = MatrixParallelism.GroupOf(attempt);
            var running = cellsInFlight.GetValueOrDefault(group);
            if (running >= limit)
            {
                logger.LogDebug("Holding Scheduled attempt '{AttemptId}' of cell '{StepName}': {Running} of its step's cells are in progress (maxParallel {MaxParallel})",
                    attempt.Id, attempt.StepName, running, limit);
                return false;
            }
            cellsInFlight[group] = running + 1;
        }

        ReserveKey(attempt, busyKeys);

        var executor = scope.ServiceProvider.GetRequiredService<IJobExecutor>();
        executor.EnsureRunning(attempt.Id);
        return true;
    }

    private List<Attempt> GetActiveAttempts()
    {
        using var scope = sp.CreateScope();
        var queue = scope.ServiceProvider.GetRequiredService<JobQueueService>();
        return queue.GetActiveAttempts().ToList();
    }

    private IEnumerable<StepKey> StoppingKeys(IReadOnlyList<Attempt> active)
    {
        var activeIds = active.Select(a => a.Id).ToHashSet();
        var store = sp.GetRequiredService<AttemptService>();
        foreach (var key in registry.Keys)
            if (key.AttemptId is { } id && !activeIds.Contains(id) && store.TryGet(id, out var attempt))
                yield return attempt.Key;
    }

    private static HashSet<StepKey> CollectInProgressKeys(IEnumerable<Attempt> attempts)
        => attempts.Where(j => j.Status is InProgress).Select(j => j.Key).ToHashSet();

    private static bool IsBusy(Attempt attempt, HashSet<StepKey> busyKeys) => busyKeys.Contains(attempt.Key);

    private static void ReserveKey(Attempt attempt, HashSet<StepKey> busyKeys) => busyKeys.Add(attempt.Key);
}
