using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Results.TUnit;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;
using static Olve.Pipelines.UnitTests.Scheduling.SchedulerScenario;

namespace Olve.Pipelines.UnitTests.Scheduling;

/// <summary>Restart resume, the startup sweep, the executor launch spec, and a run end to end through
/// the real <see cref="JobRunner"/> + <see cref="NoOpJobExecutor"/>.</summary>
public class SchedulerRuntimeTests
{
    /// <summary>A fresh domain holding a copy of <paramref name="source"/>'s state, loaded before any event
    /// wiring (as persistence does), so nothing reacts to the load itself.</summary>
    private static TestRunDomain Restore(TestRunDomain source, Action<TestRunDomain>? beforeWiring = null, bool keepPipelines = true)
    {
        var target = new TestRunDomain(source.Time);
        if (keepPipelines)
            foreach (var p in source.Pipelines.List()) target.Pipelines.Set(p);
        foreach (var v in source.Versions.List())
        {
            target.Manifests.Put(v.ManifestHash, TestRunDomain.Pick(source.Manifests.TextAsync(v.ManifestHash, default).GetAwaiter().GetResult()));
            target.Versions.Set(v);
        }
        foreach (var (id, a) in source.Activations.GetAll()) target.Activations.Set(id, a);
        foreach (var (id, seq) in source.Sequences.GetAll()) target.Sequences.Set(id, seq);
        foreach (var (id, g) in source.BlockedSteps.GetAll()) target.BlockedSteps.Set(id, g);
        foreach (var (id, p) in source.PendingStarts.GetAll()) target.PendingStarts.Set(id, p);
        foreach (var r in source.Runs.List()) target.Runs.Set(r);
        foreach (var a in source.Attempts.List()) target.Attempts.Set(a);
        beforeWiring?.Invoke(target);
        return target.WireEvents(scheduler: true);
    }

    private static RunSweep Sweep(TestRunDomain d) => new(d.Pipelines, d.Runs, d.Scheduler, d.Switches, d.SchedulingLock);

    private static void RunStartup(TestRunDomain d)
    {
        var startup = new RunSchedulingStartup(d.Pipelines, d.Runs, d.RunService, d.AttemptService, Sweep(d),
            d.SchedulingLock, NullLogger<RunSchedulingStartup>.Instance);
        if (startup.Run().TryPickProblems(out var problems))
            throw new InvalidOperationException(string.Join("; ", problems.Select(p => p.ToString())));
    }

    [Test]
    public async Task Restart_ResumesRunWhoseStageFinishedWhileDown_Idempotently()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());
        var checkout = s.MarkInProgress(run, "checkout");

        // The attempt finished while the service was down: the restored state has it Succeeded, but no
        // event ever advanced the run.
        var restored = Restore(s.D, d =>
        {
            if (d.AttemptService.MarkSucceeded(checkout.Id, DefaultOutput(run.Number, "checkout", 1)).TryPickProblems(out _))
                throw new InvalidOperationException("could not finish checkout");
        });

        RunStartup(restored);
        RunStartup(restored);

        var steps = restored.AttemptService.ListByRun(run.Id).GroupBy(a => a.StepName).ToDictionary(g => g.Key, g => g.Count());
        await Assert.That(steps).IsEquivalentTo(new Dictionary<string, int> { ["checkout"] = 1, ["build"] = 1, ["test"] = 1 });
        await Assert.That(restored.AttemptService.ListForStep(run.Id, "build")[0].Status).IsTypeOf<Scheduled>();
    }

    [Test]
    public async Task Sweep_AdvancesARunWhoseAdvanceWasMissed()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());
        var checkout = s.MarkInProgress(run, "checkout");

        // As if the completion's event handler threw: checkout is Succeeded but nothing advanced the run.
        var missed = Restore(s.D, d =>
        {
            if (d.AttemptService.MarkSucceeded(checkout.Id, DefaultOutput(run.Number, "checkout", 1)).TryPickProblems(out _))
                throw new InvalidOperationException("could not finish checkout");
        });
        await Assert.That(missed.AttemptService.ListForStep(run.Id, "build")).IsEmpty();

        Sweep(missed).Sweep();

        await Assert.That(missed.AttemptService.ListForStep(run.Id, "build")[0].Status).IsTypeOf<Scheduled>();
    }

    // Catches #29: a handler that throws ahead of the scheduler's (on the store event or on the domain hub)
    // skipping it, or failing the write, so the next stage is never scheduled.
    [Test]
    public async Task ThrowingEventHandlers_AheadOfTheScheduler_DoNotStopTheNextStage()
    {
        var storeThrows = 0;
        var hubThrows = 0;
        var s = new SchedulerScenario(beforeWiring: d =>
        {
            d.Attempts.OnUpdated.Subscribe(_ =>
            {
                storeThrows++;
                throw new InvalidOperationException("store subscriber failed");
            });
            d.AttemptEvents.OnUpdated.Subscribe(_ =>
            {
                hubThrows++;
                throw new InvalidOperationException("hub subscriber failed");
            });
        });
        var run = s.Start(Input());

        var checkout = s.Succeed(run, "checkout");

        await Assert.That(checkout.Status).IsTypeOf<Succeeded>();
        await Assert.That(storeThrows).IsGreaterThan(0);
        await Assert.That(hubThrows).IsGreaterThan(0);
        // No sweep: the live cascade scheduled the next stage on its own.
        await Assert.That(s.Latest(run, "build")!.Status).IsTypeOf<Scheduled>();
        await Assert.That(s.Latest(run, "test")!.Status).IsTypeOf<Scheduled>();
    }

    [Test]
    public async Task Restart_LeavesInFlightAttemptsAlone()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());
        s.MarkInProgress(run, "checkout");

        var restored = Restore(s.D);
        RunStartup(restored);

        var attempts = restored.AttemptService.ListByRun(run.Id);
        await Assert.That(attempts).Count().IsEqualTo(1);
        await Assert.That(attempts[0].Status).IsTypeOf<InProgress>();
    }

    [Test]
    public async Task Startup_DropsRunsOfDeletedPipelines()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());

        var restored = Restore(s.D, keepPipelines: false);
        RunStartup(restored);

        await Assert.That(restored.Runs.Contains(run.Id)).IsFalse();
        await Assert.That(restored.Attempts.List()).IsEmpty();
    }

    // Catches: a request queued on an Active pipeline stranded, or started again on every sweep.
    [Test]
    public async Task Sweep_StartsAQueuedRunLeftOnAnActivePipeline_Once()
    {
        var s = new SchedulerScenario();
        s.D.PendingStarts.Set(s.Pipeline.Id, new PendingRunStart(Input(), new RunTrigger(RunTriggerKind.Manual), DateTimeOffset.UnixEpoch));
        var sweep = Sweep(s.D);

        sweep.Sweep();
        sweep.Sweep();

        await Assert.That(s.D.RunService.ListByPipeline(s.Pipeline.Id)).Count().IsEqualTo(1);
        await Assert.That(s.D.PendingStarts.TryGet(s.Pipeline.Id, out _)).IsFalse();
    }

    [Test]
    public async Task Startup_CompletesALeftoverDrain_AndStartsQueuedRun()
    {
        var s = new SchedulerScenario();
        var old = s.Start(Input());
        var checkout = s.MarkInProgress(old, "checkout");
        var v2 = s.AddVersion();
        // A drain persisted by an earlier release (switches complete at once now), with a queued request.
        TestRunDomain.Pick(s.D.ActivationService.BeginSwitch(s.Pipeline.Id, v2.Id));
        await Assert.That(s.StartOutcome(Input(sha: OtherSha))).IsTypeOf<RunStartOutcome.Queued>();

        var restored = Restore(s.D, d =>
        {
            if (d.AttemptService.MarkFailed(checkout.Id, "pod lost").TryPickProblems(out _))
                throw new InvalidOperationException();
        });
        RunStartup(restored);

        await Assert.That(restored.ActivationService.TryGet(s.Pipeline.Id, out var activation)).IsTrue();
        await Assert.That(activation).IsTypeOf<PipelineActivation.Active>();
        var newest = restored.RunService.ListByPipeline(s.Pipeline.Id)[0];
        await Assert.That(newest.VersionId).IsEqualTo(v2.Id);
        await Assert.That(restored.AttemptService.ListForStep(newest.Id, "checkout")).Count().IsEqualTo(1);
        restored.Runs.TryGet(old.Id, out var oldAfter);
        await Assert.That(oldAfter!.Status).IsEqualTo(RunStatus.Failed);
    }

    [Test]
    public async Task LaunchSpec_CarriesInputFileRefsAndEnvironment()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());
        s.Succeed(run, "checkout");
        s.Succeed(run, "build");
        s.Succeed(run, "test");
        var deploy = s.Latest(run, "deploy-beta")!;

        var spec = TestRunDomain.Pick(s.D.Launches.Get(deploy.Id));

        await Assert.That(spec.InputJson).IsEqualTo(deploy.Input!);
        await Assert.That(spec.InputHash).IsEqualTo(deploy.InputHash);
        await Assert.That(spec.Step.Name).IsEqualTo("deploy-beta");
        await Assert.That(spec.Step.Image).IsEqualTo("alpine:3.24.4@sha256:f59abe656b692d901e184be3445e084786602108599d2a51d229c0f5a48c71bf");
        await Assert.That(spec.BinaryKey).IsEqualTo(s.Version.BinaryKey);
        await Assert.That(spec.FileRefs.Select(f => f.FileKey).ToList())
            .IsEquivalentTo([$"{run.Number}/build/1/chart/", $"{run.Number}/build/1/image.tar"]);
        var chart = spec.FileRefs.Single(f => f.Path == "chart/");
        await Assert.That(chart.ObjectPath).IsEqualTo("chart.tar");
        await Assert.That(chart.JsonPath).IsEqualTo("$.artifact.chart");
        await Assert.That(chart.StorageKey(s.Pipeline.Id))
            .IsEqualTo($"runs/{s.Pipeline.Id.Value.Value:N}/{run.Number}/build/1/files/chart.tar");
        await Assert.That(spec.Environment["OLVE_RUN"]).IsEqualTo(run.Number.ToString());
        await Assert.That(spec.Environment["OLVE_ATTEMPT"]).IsEqualTo("1");
        await Assert.That(spec.Environment["OLVE_VERSION_STAMP"]).IsEqualTo(run.VersionStamp);
        await Assert.That(spec.Environment["OLVE_RUN_ID"]).IsEqualTo(run.Id.Value.Value.ToString());
        await Assert.That(spec.Environment["OLVE_PIPELINE"]).IsEqualTo(s.Pipeline.Id.Value.Value.ToString());

        // A scheduler-skipped attempt has nothing to launch.
        var skipped = TestRunDomain.Pick(s.D.AttemptService.RecordSkipped(run.Id, "summary", "input 'beta' needs deploy-beta (skipped: test)"));
        await s.D.Launches.Get(skipped.Id).Problems.IsSingle<ResultProblem>("Attempt 1 of step 'summary' in run #1 has no input (it was not scheduled to run).");
    }

    private sealed class NullApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => CancellationToken.None;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }

    [Test]
    public async Task EndToEnd_ThroughJobRunnerAndNoOpExecutor()
    {
        var s = new SchedulerScenario();
        var d = s.D;
        var pending = new NoOpJobExecutorPendingStore();
        var registry = new JobWatcherRegistry(NullLogger<JobWatcherRegistry>.Instance);
        var lifetime = new NullApplicationLifetime();
        var services = new ServiceCollection();
        services.AddSingleton(d.Attempts);
        services.AddSingleton(d.AttemptService);
        services.AddTransient(_ => new JobQueueService(d.Attempts));
        services.AddTransient<IJobExecutor>(sp => new NoOpJobExecutor(
            sp.GetRequiredService<IServiceScopeFactory>(), registry, lifetime, pending, d.AttemptService,
            NullLogger<NoOpJobExecutor>.Instance));
        await using var sp = services.BuildServiceProvider();
        var runner = new JobRunner(sp, registry, d.Services.GetRequiredService<JobDispatchSignal>(), NullLogger<JobRunner>.Instance);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        _ = runner.StartAsync(cts.Token);

        var run = s.Start(Input(deployTo: "beta"));
        foreach (var stage in new[] { new[] { "checkout" }, ["build", "test"], ["deploy-beta"], ["summary"] })
        {
            foreach (var step in stage)
            {
                var attempt = s.Latest(run, step)!;
                await pending.WhenPending(attempt.Id).WaitAsync(SafetyTimeout);
                pending.Finish(attempt.Id, new NoOpJobResult.Success(DefaultOutput(run.Number, step, attempt.Number)));
                await registry.WhenStopped(attempt.Id).WaitAsync(SafetyTimeout);
            }
        }

        await Assert.That(s.Get(run).Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(s.Latest(run, "deploy-prod")).IsNull();
        await cts.CancelAsync();
        await runner.StopAsync(CancellationToken.None);
    }

    private static readonly TimeSpan SafetyTimeout = TimeSpan.FromSeconds(10);
}
