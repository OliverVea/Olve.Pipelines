using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Shared;
using Olve.Results.TUnit;
using Olve.Utilities.Ids;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.UnitTests;

public class JobRunnerTests
{
    private sealed class NullApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    private sealed record TestHarness(
        JobRunner Runner,
        TestRunDomain Domain,
        NoOpJobExecutorPendingStore PendingStore,
        JobWatcherRegistry Registry)
    {
        public EntityStore<Attempt> Store => Domain.Attempts;
    }

    private static TestHarness CreateRunner(int maxConcurrentJobs = 4)
    {
        var domain = new TestRunDomain(TimeProvider.System);
        var pendingStore = new NoOpJobExecutorPendingStore();
        var registry = new JobWatcherRegistry(NullLogger<JobWatcherRegistry>.Instance);
        var lifetime = new NullApplicationLifetime();

        var services = new ServiceCollection();
        services.AddSingleton(domain.Attempts);
        services.AddSingleton(domain.AttemptService);
        services.AddSingleton(pendingStore);
        services.AddSingleton(registry);
        services.AddSingleton<IHostApplicationLifetime>(lifetime);
        services.AddTransient<JobQueueService>(_ => new JobQueueService(domain.Attempts));
        services.AddTransient<IJobExecutor>(sp => new NoOpJobExecutor(
            sp.GetRequiredService<IServiceScopeFactory>(),
            registry,
            lifetime,
            pendingStore,
            domain.AttemptService,
            NullLogger<NoOpJobExecutor>.Instance));
        var sp = services.BuildServiceProvider();

        var runner = new JobRunner(sp, registry, new JobDispatchSignal(), NullLogger<JobRunner>.Instance)
        {
            MaxConcurrentJobs = maxConcurrentJobs,
        };

        return new TestHarness(runner, domain, pendingStore, registry);
    }

    // Each call schedules in a fresh pipeline, so attempts never share a (pipeline, step) key.
    private static Id<Attempt> CreateJob(TestHarness h, string stepName = "build") => h.Domain.Schedule(stepName).Id;

    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromSeconds(5);

    private static Task WaitForPendingAsync(NoOpJobExecutorPendingStore pendingStore, Id<Attempt> jobId)
        => pendingStore.WhenPending(jobId).WaitAsync(SafetyTimeout);

    // A watcher records the result before it stops.
    private static Task WaitForFinishedAsync(TestHarness h, params Id<Attempt>[] jobIds)
        => Task.WhenAll(jobIds.Select(h.Registry.WhenStopped)).WaitAsync(SafetyTimeout);

    [Test]
    [Arguments("build")]
    [Arguments("deploy")]
    public async Task Job_FinishSuccess_TransitionsToSucceeded(string stepName)
    {
        var h = CreateRunner();
        var jobId = CreateJob(h, stepName);

        using var cts = new CancellationTokenSource();
        _ = h.Runner.StartAsync(cts.Token);

        await WaitForPendingAsync(h.PendingStore, jobId);
        h.PendingStore.Finish(jobId, new NoOpJobResult.Success());

        await WaitForFinishedAsync(h, jobId);
        cts.Cancel();

        h.Store.TryGet(jobId, out var job);
        await Assert.That(job!.Status).IsTypeOf<Succeeded>();
    }

    [Test]
    public async Task Job_FinishFailure_TransitionsToFailed()
    {
        var h = CreateRunner();
        var jobId = CreateJob(h);

        using var cts = new CancellationTokenSource();
        _ = h.Runner.StartAsync(cts.Token);

        await WaitForPendingAsync(h.PendingStore, jobId);
        h.PendingStore.Finish(jobId, new NoOpJobResult.Failure("script exited with code 1"));

        await WaitForFinishedAsync(h, jobId);
        cts.Cancel();

        h.Store.TryGet(jobId, out var job);
        await Assert.That(job!.Status).IsTypeOf<Failed>();
        var failed = (Failed)job.Status;
        await Assert.That(failed.Reason).IsEqualTo("script exited with code 1");
    }

    [Test]
    public async Task Job_BeforeFinish_IsInProgress()
    {
        var h = CreateRunner();
        var jobId = CreateJob(h);

        using var cts = new CancellationTokenSource();
        _ = h.Runner.StartAsync(cts.Token);

        await WaitForPendingAsync(h.PendingStore, jobId);

        h.Store.TryGet(jobId, out var job);
        await Assert.That(job!.Status).IsTypeOf<InProgress>();

        h.PendingStore.Finish(jobId, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, jobId);
        cts.Cancel();
    }

    [Test]
    public async Task MaxConcurrentJobs_LimitsConcurrency()
    {
        var h = CreateRunner(maxConcurrentJobs: 2);

        var job1 = CreateJob(h);
        var job2 = CreateJob(h);
        var job3 = CreateJob(h);

        h.Runner.DispatchTick();
        await WaitForPendingAsync(h.PendingStore, job1);
        await WaitForPendingAsync(h.PendingStore, job2);

        // Third job should still be scheduled because max is 2
        h.Runner.DispatchTick();
        await Assert.That(h.Registry.ActiveCount).IsEqualTo(2);
        h.Store.TryGet(job3, out var job3Entity);
        await Assert.That(job3Entity!.Status).IsTypeOf<Scheduled>();

        // Finish one job to free a slot
        h.PendingStore.Finish(job1, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, job1);

        // Now job3 should get picked up
        h.Runner.DispatchTick();
        await WaitForPendingAsync(h.PendingStore, job3);

        h.PendingStore.Finish(job2, new NoOpJobResult.Success());
        h.PendingStore.Finish(job3, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, job2, job3);
    }

    // Catches: a gated step's Job launched before anyone answers, past the busy-key gate, which checks Scheduled only.
    [Test]
    public async Task AWaitingAttempt_GetsNoJob_AndHoldsNothingBack()
    {
        var h = CreateRunner();
        var waiting = CreateJob(h);
        await Assert.That(h.Domain.AttemptService.Update(waiting, a => a with { Status = new Waiting(DateTimeOffset.UnixEpoch) })).Succeeded();
        var scheduled = CreateJob(h);

        h.Runner.DispatchTick();

        await WaitForPendingAsync(h.PendingStore, scheduled);
        await Assert.That(h.Registry.IsRunning(waiting)).IsFalse();
        await Assert.That(h.Domain.Get(waiting).Status).IsTypeOf<Waiting>();
    }

    [Test]
    public async Task MultipleJobs_AllComplete()
    {
        var h = CreateRunner();

        var job1 = CreateJob(h);
        var job2 = CreateJob(h, "deploy");

        using var cts = new CancellationTokenSource();
        _ = h.Runner.StartAsync(cts.Token);

        await WaitForPendingAsync(h.PendingStore, job1);
        await WaitForPendingAsync(h.PendingStore, job2);

        h.PendingStore.Finish(job1, new NoOpJobResult.Success());
        h.PendingStore.Finish(job2, new NoOpJobResult.Success());

        await WaitForFinishedAsync(h, job1, job2);
        cts.Cancel();

        h.Store.TryGet(job1, out var j1);
        h.Store.TryGet(job2, out var j2);
        await Assert.That(j1!.Status).IsTypeOf<Succeeded>();
        await Assert.That(j2!.Status).IsTypeOf<Succeeded>();
    }

    // Regression: after a restart the watcher registry is empty, so an InProgress job has no live
    // watcher. It still owns its (pipeline, step) key, so the busy-key gate must not block it — the
    // dispatcher must reattach it. Before the fix it blocked itself forever and the pipeline wedged.
    [Test]
    public async Task InProgressJob_WithNoLiveWatcher_IsReattached()
    {
        var h = CreateRunner();
        var jobId = CreateJob(h);

        // Simulate the post-restart state: the job was persisted InProgress, but no watcher is running.
        await Assert.That(h.Domain.AttemptService.MarkInProgress(jobId)).Succeeded();

        using var cts = new CancellationTokenSource();
        _ = h.Runner.StartAsync(cts.Token);

        // Reattaches (becomes pending) rather than blocking itself behind its own key.
        await WaitForPendingAsync(h.PendingStore, jobId);

        h.PendingStore.Finish(jobId, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, jobId);
        cts.Cancel();

        h.Store.TryGet(jobId, out var job);
        await Assert.That(job!.Status).IsTypeOf<Succeeded>();
    }

    [Test]
    public async Task ScheduledJob_WaitsWhileSameKeyIsInProgress_RunsAfterCompletion()
    {
        var h = CreateRunner();
        // Two runs of one pipeline: same (pipeline, step) key. No obsoletion is wired here, so both
        // stay Scheduled and the busy-key gate alone must serialise them.
        var version = h.Domain.AddVersion(h.Domain.CreatePipeline().Id);
        var firstId = h.Domain.Schedule("build", h.Domain.CreateRun(version)).Id;
        var secondId = h.Domain.Schedule("build", h.Domain.CreateRun(version)).Id;

        h.Runner.DispatchTick();
        await WaitForPendingAsync(h.PendingStore, firstId);

        // Second should be held — same (pipeline, step) key, first is InProgress.
        h.Runner.DispatchTick();
        await Assert.That(h.Registry.IsRunning(secondId)).IsFalse();
        h.Store.TryGet(secondId, out var secondEntity);
        await Assert.That(secondEntity!.Status).IsTypeOf<Scheduled>();

        // Finish the first; second should now be dispatched.
        h.PendingStore.Finish(firstId, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, firstId);
        h.Runner.DispatchTick();
        await WaitForPendingAsync(h.PendingStore, secondId);

        h.PendingStore.Finish(secondId, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, secondId);

        h.Store.TryGet(firstId, out var j1);
        h.Store.TryGet(secondId, out var j2);
        await Assert.That(j1!.Status).IsTypeOf<Succeeded>();
        await Assert.That(j2!.Status).IsTypeOf<Succeeded>();
    }

    // Case 10 (rollback): a cancelled attempt's watcher stays until its pod has stopped; until then its key is busy, so
    // the next attempt of the step (a rollback's redeploy) never runs beside a pod still shutting down.
    [Test]
    public async Task ScheduledJob_WaitsWhileACancelledAttemptOfItsKeyIsStillStopping()
    {
        var h = CreateRunner();
        var version = h.Domain.AddVersion(h.Domain.CreatePipeline().Id);
        var firstId = h.Domain.Schedule("build", h.Domain.CreateRun(version)).Id;
        h.Runner.DispatchTick();
        await WaitForPendingAsync(h.PendingStore, firstId);
        await Assert.That(h.Domain.AttemptService.Cancel(firstId, "cancelled")).Succeeded();
        var secondId = h.Domain.Schedule("build", h.Domain.CreateRun(version)).Id;

        h.Runner.DispatchTick();

        await Assert.That(h.Registry.IsRunning(firstId)).IsTrue();
        await Assert.That(h.Registry.IsRunning(secondId)).IsFalse();
        h.Store.TryGet(secondId, out var held);
        await Assert.That(held!.Status).IsTypeOf<Scheduled>();

        // The pod is gone: the watcher stops, and the next attempt runs.
        h.PendingStore.Finish(firstId, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, firstId);
        h.Runner.DispatchTick();
        await WaitForPendingAsync(h.PendingStore, secondId);
        h.PendingStore.Finish(secondId, new NoOpJobResult.Success());
        await WaitForFinishedAsync(h, secondId);
        await Assert.That(h.Domain.Get(firstId).Status).IsTypeOf<Cancelled>();
        await Assert.That(h.Domain.Get(secondId).Status).IsTypeOf<Succeeded>();
    }

    [Test]
    public async Task Job_FinishWithOutput_RecordsOutputUnderAttemptKey()
    {
        var h = CreateRunner();
        var jobId = CreateJob(h);

        using var cts = new CancellationTokenSource();
        _ = h.Runner.StartAsync(cts.Token);

        await WaitForPendingAsync(h.PendingStore, jobId);
        h.PendingStore.Finish(jobId, new NoOpJobResult.Success("""{"image":"registry/app:1"}"""));

        await WaitForFinishedAsync(h, jobId);
        cts.Cancel();

        var attempt = h.Domain.Get(jobId);
        await Assert.That(attempt.Status).IsTypeOf<Succeeded>();
        await Assert.That(attempt.Output!.Json).IsEqualTo("""{"image":"registry/app:1"}""");
        await Assert.That(attempt.Output.Key).IsEqualTo(StorageLayout.AttemptOutputKey(attempt));
    }

    [Test]
    public async Task Job_FinishSkipped_TransitionsToSkippedWithReason()
    {
        var h = CreateRunner();
        var jobId = CreateJob(h);

        using var cts = new CancellationTokenSource();
        _ = h.Runner.StartAsync(cts.Token);

        await WaitForPendingAsync(h.PendingStore, jobId);
        h.PendingStore.Finish(jobId, new NoOpJobResult.Skip("nothing changed"));

        await WaitForFinishedAsync(h, jobId);
        cts.Cancel();

        var status = h.Domain.Get(jobId).Status;
        await Assert.That(status).IsTypeOf<Skipped>();
        await Assert.That(((Skipped)status).Reason).IsEqualTo("nothing changed");
        await Assert.That(((Skipped)status).StartedAt).IsNotNull();
    }
}
