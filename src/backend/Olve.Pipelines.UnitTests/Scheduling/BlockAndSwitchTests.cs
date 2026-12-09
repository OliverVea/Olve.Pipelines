using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Results.TUnit;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;
using static Olve.Pipelines.UnitTests.Scheduling.SchedulerScenario;

namespace Olve.Pipelines.UnitTests.Scheduling;

/// <summary>Blocked steps (hold/resume) and version switches (draining queue, completion, cancel).</summary>
public class BlockAndSwitchTests
{
    [Test]
    public async Task BlockedStep_HoldsRunAtItsStage_UnblockResumes()
    {
        var s = new SchedulerScenario();
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "deploy-prod")).Succeeded();
        var run = s.Start(Input(deployTo: "prod"));

        s.SucceedThroughDeployBeta(run);

        var held = s.Get(run);
        await Assert.That(held.Status).IsEqualTo(RunStatus.Running);
        await Assert.That(held.HeldAt).IsEqualTo("deploy-prod");
        await Assert.That(s.Latest(run, "deploy-prod")).IsNull();

        await Assert.That(s.D.GateService.Unblock(s.Pipeline.Id, "deploy-prod")).Succeeded();

        await Assert.That(s.Get(run).HeldAt).IsNull();
        await Assert.That(s.Active(run)).IsEquivalentTo(["deploy-prod"]);
        s.Succeed(run, "deploy-prod");
        s.Succeed(run, "publish-cli");
        s.Succeed(run, "summary");
        await Assert.That(s.Get(run).Status).IsEqualTo(RunStatus.Succeeded);
    }

    [Test]
    public async Task BlockedStep_WhoseWhenFails_IsExcludedNotHeld()
    {
        var s = new SchedulerScenario();
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "deploy-prod")).Succeeded();
        var run = s.Start(Input(deployTo: "beta"));

        s.SucceedThroughDeployBeta(run);

        await Assert.That(s.Get(run).HeldAt).IsNull();
        await Assert.That(s.Latest(run, "deploy-prod")).IsNull();
    }

    [Test]
    public async Task BlockingAfterAttemptExists_DoesNotStopIt_AndRerunOfBlockedStepIsRejected()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input(deployTo: "beta"));
        s.Succeed(run, "checkout");
        s.Succeed(run, "build");
        s.Succeed(run, "test");
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "deploy-beta")).Succeeded();

        await Assert.That(s.Latest(run, "deploy-beta")!.Status).IsTypeOf<Scheduled>();
        s.Fail(run, "deploy-beta");
        await s.D.Continuations.RerunStep(run.Id, "deploy-beta", continueAfter: true).Problems.IsSingle<ConflictProblem>("Step 'deploy-beta' is blocked; unblock it first.");
        await Assert.That(s.D.GateService.ListBlocked(s.Pipeline.Id)).IsEquivalentTo(["deploy-beta"]);
    }

    public enum NewerAttempt { Scheduled, CancelledWhileRunning, SkippedByHandler, CancelledBeforeStart, SkippedByScheduler, FailedWithoutRunning }

    [Test]
    [Arguments(NewerAttempt.Scheduled, true)]
    [Arguments(NewerAttempt.CancelledWhileRunning, true)]
    [Arguments(NewerAttempt.SkippedByHandler, true)]
    [Arguments(NewerAttempt.CancelledBeforeStart, false)]
    [Arguments(NewerAttempt.SkippedByScheduler, false)]
    [Arguments(NewerAttempt.FailedWithoutRunning, false)]
    public async Task OlderRun_NeverStartsAStepANewerRunAlreadyStarted(NewerAttempt newerAttempt, bool superseded)
    {
        var s = new SchedulerScenario();
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "deploy-prod")).Succeeded();
        var older = s.Start(Input(deployTo: "prod"), RunTriggerKind.Push);
        s.SucceedThroughDeployBeta(older);
        var newer = s.Start(Input(deployTo: "prod", sha: OtherSha), RunTriggerKind.Push);
        var attempts = s.D.AttemptService;
        switch (newerAttempt)
        {
            case NewerAttempt.SkippedByScheduler:
                TestRunDomain.Pick(attempts.RecordSkipped(newer.Id, "deploy-prod", "input 'artifact' needs build (skipped)"));
                break;
            case NewerAttempt.FailedWithoutRunning:
                TestRunDomain.Pick(attempts.RecordFailed(newer.Id, "deploy-prod", "input.json exceeds the cap"));
                break;
            default:
                var id = TestRunDomain.Pick(attempts.Schedule(newer.Id, "deploy-prod", input: "{}")).Id;
                if (newerAttempt is NewerAttempt.CancelledWhileRunning or NewerAttempt.SkippedByHandler)
                    TestRunDomain.Pick(attempts.MarkInProgress(id));
                if (newerAttempt is NewerAttempt.CancelledWhileRunning or NewerAttempt.CancelledBeforeStart)
                    await Assert.That(attempts.Cancel(id)).Succeeded();
                if (newerAttempt is NewerAttempt.SkippedByHandler)
                    await Assert.That(attempts.MarkSkipped(id, "already deployed")).Succeeded();
                break;
        }

        await Assert.That(s.D.GateService.Unblock(s.Pipeline.Id, "deploy-prod")).Succeeded();

        if (superseded)
        {
            await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Superseded);
            await Assert.That(s.Get(older).SupersededBy).IsEqualTo(newer.Id);
            await Assert.That(s.Latest(older, "deploy-prod")).IsNull();
        }
        else
        {
            await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Running);
            await Assert.That(s.Latest(older, "deploy-prod")!.Status).IsTypeOf<Scheduled>();
        }
    }

    public enum SiblingState { Scheduled, Waiting, InProgress }

    private static string WaitingBuild() => Mutated(root =>
    {
        root["models"]!["Approval"] = new JsonObject
        {
            ["output"] = new JsonObject { ["type"] = "object", ["additionalProperties"] = false },
        };
        ManifestFixture.Step(root, "build")["externalInputs"] = new JsonObject
        {
            ["decision"] = new JsonObject
            {
                ["model"] = "Approval",
                ["title"] = "Build?",
                ["from"] = new JsonArray(new JsonObject { ["kind"] = "person" }),
            },
        };
    });

    // The same stage holds the sibling and the step the newer run took: superseding reaches the sibling mid-stage.
    [Test]
    [Arguments(SiblingState.Scheduled, typeof(Cancelled))]
    [Arguments(SiblingState.Waiting, typeof(Cancelled))]
    [Arguments(SiblingState.InProgress, typeof(InProgress))]
    public async Task Superseding_CancelsWorkThatHasNotStarted_AndLeavesRunningWorkAlone(SiblingState sibling, Type expected)
    {
        var s = new SchedulerScenario(sibling is SiblingState.Waiting ? WaitingBuild() : null);
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "test")).Succeeded();
        var older = s.Start(Input(sha: Sha), RunTriggerKind.Push);
        s.Succeed(older, "checkout");
        if (sibling is SiblingState.InProgress)
            s.MarkInProgress(older, "build");
        var newer = s.Start(Input(sha: OtherSha), RunTriggerKind.Push);
        TestRunDomain.Pick(s.D.AttemptService.Schedule(newer.Id, "test"));

        await Assert.That(s.D.GateService.Unblock(s.Pipeline.Id, "test")).Succeeded();

        await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Superseded);
        await Assert.That(s.Get(older).SupersededBy).IsEqualTo(newer.Id);
        await Assert.That(s.Latest(older, "build")!.Status.GetType()).IsEqualTo(expected);
    }

    [Test]
    public async Task ContinuingAnOlderRun_StillRunsAStepANewerRunStartedBefore()
    {
        var s = new SchedulerScenario();
        var older = s.Start(Input(deployTo: "beta"));
        s.SucceedThroughDeployBeta(older);
        s.Succeed(older, "summary");
        await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Succeeded);
        var newer = s.Start(Input(deployTo: "prod", sha: OtherSha), RunTriggerKind.Push);
        TestRunDomain.Pick(s.D.AttemptService.Schedule(newer.Id, "deploy-prod"));
        s.Succeed(newer, "deploy-prod"); // the newer run already deployed prod

        await Assert.That(s.D.Continuations.ContinueRun(older.Id, Input(deployTo: "prod"))).Succeeded();

        await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Latest(older, "deploy-prod")).IsNotNull();
    }

    [Test]
    public async Task Switch_CancelRunning_CancelsInFlightWorkAndCompletes()
    {
        var s = new SchedulerScenario();
        var old = s.Start(Input());
        s.MarkInProgress(old, "checkout");
        var v2 = s.AddVersion();

        var result = TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, v2.Id, cancelRunning: true));

        await Assert.That(result).IsTypeOf<PipelineActivation.Active>();
        await Assert.That(s.Latest(old, "checkout")!.Status).IsTypeOf<Cancelled>();
        await Assert.That(s.Get(old).Status).IsEqualTo(RunStatus.Cancelled);
    }

    // Catches: a held old run carrying on after the switch, or a run on the target version cancelled with the others.
    // With nothing in flight off the target the held run is the only one the switch has to find.
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Switch_CancelRunning_CancelsIdleRunsOffTheTarget_AndLeavesRunsOnIt(bool anotherInFlight)
    {
        var s = new SchedulerScenario();
        var onTarget = s.Start(Input());
        s.MarkInProgress(onTarget, "checkout");
        var v2 = s.AddVersion();
        TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, v2.Id));
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "deploy-prod")).Succeeded();
        var held = s.Start(Input(deployTo: "prod", sha: OtherSha));
        s.SucceedThroughDeployBeta(held);
        var inFlight = anotherInFlight ? s.Start(Input(sha: new string('c', 40))) : null;
        if (inFlight is not null) s.MarkInProgress(inFlight, "checkout");

        TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, s.Version.Id, cancelRunning: true));

        await Assert.That(s.Get(held).Status).IsEqualTo(RunStatus.Cancelled);
        if (inFlight is not null)
        {
            await Assert.That(s.Get(inFlight).Status).IsEqualTo(RunStatus.Cancelled);
            await Assert.That(s.Latest(inFlight, "checkout")!.Status).IsTypeOf<Cancelled>();
        }
        await Assert.That(s.Get(onTarget).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Latest(onTarget, "checkout")!.Status).IsTypeOf<InProgress>();
    }

    [Test]
    public async Task Draining_StopsTheSchedulerStartingWork()
    {
        var s = new SchedulerScenario();
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "build")).Succeeded();
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "test")).Succeeded();
        var run = s.Start(Input());
        s.Succeed(run, "checkout");
        var v2 = s.AddVersion();
        TestRunDomain.Pick(s.D.ActivationService.BeginSwitch(s.Pipeline.Id, v2.Id, cancelRunning: true));

        await Assert.That(s.D.GateService.Unblock(s.Pipeline.Id, "build")).Succeeded();
        await Assert.That(s.D.GateService.Unblock(s.Pipeline.Id, "test")).Succeeded();

        await Assert.That(s.All(run, "build")).IsEmpty();
        await Assert.That(s.All(run, "test")).IsEmpty();
        await Assert.That(s.Get(run).Status).IsEqualTo(RunStatus.Running);
    }

    [Test]
    public async Task Switch_CompletesAtOnce_OldRunCarriesOnItsVersion_NewRunsStartOnTheNewOne()
    {
        var s = new SchedulerScenario();
        var old = s.Start(Input(sha: Sha), RunTriggerKind.Push);
        s.MarkInProgress(old, "checkout");
        var v2 = s.AddVersion();

        await Assert.That(TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, v2.Id))).IsTypeOf<PipelineActivation.Active>();

        s.Succeed(old, "checkout");
        await Assert.That(s.Active(old)).IsEquivalentTo(["build", "test"]);
        await Assert.That(s.Get(old).VersionId).IsEqualTo(s.Version.Id);
        var next = ((RunStartOutcome.Started)s.StartOutcome(Input(sha: OtherSha), RunTriggerKind.Push)).Run;
        await Assert.That(next.VersionId).IsEqualTo(v2.Id);
    }

    [Test]
    public async Task Switch_SamePushAgain_StartsOnTheNewVersion_ThenDeduplicatesThere()
    {
        var s = new SchedulerScenario();
        var old = s.Start(Input(sha: Sha), RunTriggerKind.Push);
        s.MarkInProgress(old, "checkout");
        var v2 = s.AddVersion();
        TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, v2.Id));

        // De-dup only looks at the version a new run would pin: the same push runs again on v2.
        var again = ((RunStartOutcome.Started)s.StartOutcome(Input(sha: Sha), RunTriggerKind.Push)).Run;
        await Assert.That(again.VersionId).IsEqualTo(v2.Id);
        await Assert.That(s.StartOutcome(Input(sha: Sha), RunTriggerKind.Poll)).IsTypeOf<RunStartOutcome.Deduplicated>();
    }

    [Test]
    public async Task Switch_HeldRunStaysHeldOnItsVersion_AndResumesOnUnblock()
    {
        var s = new SchedulerScenario();
        await Assert.That(s.D.GateService.Block(s.Pipeline.Id, "deploy-prod")).Succeeded();
        var held = s.Start(Input(deployTo: "prod"));
        s.SucceedThroughDeployBeta(held);
        TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, s.AddVersion().Id));

        await Assert.That(s.Get(held).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Get(held).HeldAt).IsEqualTo("deploy-prod");
        await Assert.That(s.D.GateService.Unblock(s.Pipeline.Id, "deploy-prod")).Succeeded();
        await Assert.That(s.Active(held)).IsEquivalentTo(["deploy-prod"]);
    }

    [Test]
    public async Task Rollback_SwitchesBackAtOnce_AndNewRunsStartOnTheOldVersion()
    {
        var s = new SchedulerScenario();
        var v2 = s.AddVersion();
        TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, v2.Id));

        await Assert.That(TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, s.Version.Id))).IsTypeOf<PipelineActivation.Active>();

        await Assert.That(s.Start(Input()).VersionId).IsEqualTo(s.Version.Id);
    }
}
