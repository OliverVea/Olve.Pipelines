using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Kubernetes;
using Olve.Pipelines.Kubernetes.Harness;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Sync;
using Olve.Pipelines.Pipelines.Triggers;
using Olve.Pipelines.Shared.Storage;
using Olve.Pipelines.UnitTests.Scheduling;
using Olve.Results;
using Olve.Results.TUnit;
using Olve.Utilities.Ids;

namespace Olve.Pipelines.UnitTests.Triggers;

/// <summary>Event → map-trigger Job → envelope → validated input → run start, over the K8s and storage fakes.</summary>
public class TriggerMappingServiceTests
{
    private sealed record Harness(TriggerMappingService Service, FakeKubernetes K8s, FakeStorage Storage, SchedulerScenario S);

    private static Harness Build(string envelope, TimeProvider? time = null)
    {
        var s = new SchedulerScenario();
        var k8s = new FakeKubernetes();
        k8s.Logs["step"] = $"mapping\n---OLVE-RESULT-BEGIN---\n{envelope}\n---OLVE-RESULT-END---\n";
        var storage = new FakeStorage();
        var presigner = new S3UrlPresigner(
            new PresignOptions(new Uri("http://garage.test:3900"), "bucket", "us-east-1", TimeSpan.FromHours(1)),
            new StubS3CredentialsProvider(), TimeProvider.System);
        var control = new HarnessJobControl(k8s, k8s, new KubernetesOptions("runners"), time ?? TimeProvider.System, new PodChangeSignals(time ?? TimeProvider.System), NullLogger<HarnessJobControl>.Instance);
        var inputs = new RunInputService(s.D.ActivationService, s.D.VersionService, s.D.Plans, s.D.Starts, s.D.Continuations);
        var service = new TriggerMappingService(inputs, s.D.Starts, s.D.AvailabilityService, new HarnessJobFactory(presigner, new HarnessOptions()), control, storage,
            new HarnessOptions(), TimeProvider.System, new IdProvider(), NullLogger<TriggerMappingService>.Instance)
        { PollInterval = TimeSpan.Zero };
        return new Harness(service, k8s, storage, s);
    }

    private static Task<Olve.Results.Result<RunStartOutcome?>> Map(Harness h, string trigger = "push") =>
        h.Service.MapAndStartAsync(h.S.Pipeline.Id, trigger, RunTriggerKind.Push,
            """{"ref":"refs/heads/main","after":"v1","repository":{"full_name":"o/r"}}""", CancellationToken.None);

    // Catches: a disabled pipeline replaying its skipped triggers on enable (the caller's cursor moves only on success),
    // or launching a map-trigger Job for every event while disabled.
    [Test]
    public async Task WhileDisabled_TheEventIsSkippedAndRecorded_WithoutAJob()
    {
        var h = Build($$"""{"status":"succeeded","output":{{SchedulerScenario.Input()}}}""");
        TestRunDomain.Pick(h.S.D.AvailabilityService.Disable(h.S.Pipeline.Id, "Parked", null, "oliver"));

        await Assert.That(TestRunDomain.Pick(await Map(h))).IsNull();

        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
        await Assert.That(h.S.D.RunService.ListByPipeline(h.S.Pipeline.Id)).IsEmpty();
        var skipped = h.S.D.AvailabilityService.Current(h.S.Pipeline.Id)!.Skipped.Single();
        await Assert.That((skipped.Kind, skipped.Trigger, skipped.Detail)).IsEqualTo((SkippedTriggerKinds.Push, "push", "v1"));
    }

    [Test]
    public async Task MappedInput_StartsAnAutomaticRun_AndCleansUp()
    {
        var h = Build($$"""{"status":"succeeded","output":{{SchedulerScenario.Input()}}}""");

        var outcome = TestRunDomain.Pick(await Map(h));

        var run = ((RunStartOutcome.Started)outcome!).Run;
        await Assert.That(run.Trigger.Kind).IsEqualTo(RunTriggerKind.Push);
        await Assert.That(run.Trigger.Name).IsEqualTo("push");
        await Assert.That(run.Trigger.Origin!.Event).IsEqualTo("""{"ref":"refs/heads/main","after":"v1","repository":{"full_name":"o/r"}}""");
        await Assert.That(h.K8s.LastJob!.Spec.Template.Spec.Containers.Single().Command!.TakeLast(2)).IsEquivalentTo(new[] { "map-trigger", "push" });
        await Assert.That(h.Storage.Objects.Keys.Where(k => k.StartsWith("triggers/"))).IsEmpty();
        await Assert.That(h.K8s.DeletedSecrets).Count().IsEqualTo(1);
    }

    // Catches: a mapper abandoned at its deadline, before the startup grace it was promised.
    [Test]
    public async Task AStuckMapper_IsWaitedForUntilItsDeadlinePlusTheGrace_ThenDeleted()
    {
        var time = new MonotonicTimeProvider();
        var h = Build("{}", time);
        var polls = 0;
        h.K8s.States.Add(HarnessPodStates.Running);
        h.K8s.OnPoll = () =>
        {
            polls++;
            time.Advance(TimeSpan.FromSeconds(100)); // the deadline is 300 s and the grace 120 s
        };

        var result = await Map(h);

        await Assert.That(polls).IsEqualTo(5);
        await Assert.That(h.K8s.DeletedJobs).Count().IsEqualTo(1);
        await result.Problems.IsSingle<ResultProblem>($"The map-trigger Job '{h.K8s.DeletedJobs[0]}' for trigger 'push' did not finish (TimedOut).");
    }

    [Test]
    public async Task SkippedMapper_IgnoresTheEvent()
    {
        var h = Build("""{"status":"skipped","reason":"not a release"}""");

        await Assert.That(await Map(h)).SucceededAndValue(v => v.IsNull());
        await Assert.That(h.S.D.Runs.List()).IsEmpty();
    }

    [Test]
    public async Task InvalidMappedInput_IsRejected_AndNothingStarts()
    {
        var h = Build("""{"status":"succeeded","output":{"sha":42}}""");

        var result = await Map(h);

        await result.Problems.AreExactly("Trigger 'push' produced invalid input.", "input.sha: expected string, got number");
        await Assert.That(h.S.D.Runs.List()).IsEmpty();
    }

    [Test]
    public async Task FailedMapper_ReportsItsMessage()
    {
        var h = Build("""{"status":"failed","error":{"kind":"handler","message":"boom"}}""");
        h.K8s.States.Add(new HarnessPodState(null, null, HarnessPodStates.InitOk, new HarnessContainerState("step", 1, "Error", null)));

        var result = await Map(h);

        await result.Problems.IsSingle<ResultProblem>("Trigger 'push' mapping failed: boom");
    }

    [Test]
    public async Task UnknownTrigger_RunsNoJob()
    {
        var h = Build("""{"status":"skipped","reason":"x"}""");

        await (await Map(h, trigger: "nope")).Problems.IsSingle<ResultProblem>($"Version 1 of pipeline '{h.S.Pipeline.Id}' declares no trigger 'nope'.");
        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
    }
}
