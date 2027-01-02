using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Results.TUnit;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;
using static Olve.Pipelines.UnitTests.Scheduling.SchedulerScenario;

namespace Olve.Pipelines.UnitTests.Scheduling;

/// <summary>Pausing a run: its current stage finishes, later stages wait until it is unpaused.</summary>
public class PauseTests
{
    [Test]
    public async Task PausedRun_FinishesItsStage_DoesNotPromote_UntilUnpaused()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input(deployTo: "beta"));
        s.Succeed(run, "checkout");

        await Assert.That(s.D.Pauses.Pause(run.Id, "oliver")).Succeeded();
        await Assert.That(s.Active(run)).IsEquivalentTo(["build", "test"]);
        s.Succeed(run, "build");
        s.Succeed(run, "test");

        var paused = s.Get(run);
        await Assert.That(paused.Status).IsEqualTo(RunStatus.Running);
        await Assert.That(paused.Pause).IsNotNull();
        await Assert.That(paused.Pause!.By).IsEqualTo("oliver");
        await Assert.That(s.Latest(run, "deploy-beta")).IsNull();
        var summary = s.D.Views.Summarize(paused);
        await Assert.That(summary.PausedAt).IsEqualTo(paused.Pause.At);
        await Assert.That(summary.PausedBy).IsEqualTo("oliver");
        await Assert.That(summary.PausedStage).IsEqualTo(1);
        await Assert.That(summary.PausedByRollback).IsNull();
        await Assert.That(s.D.Health.Get(paused.PipelineId).PausedRuns!.Select(r => r.Number)).IsEquivalentTo([paused.Number]);

        s.D.Scheduler.Advance(run.Id);
        await Assert.That(s.Latest(run, "deploy-beta")).IsNull();

        await Assert.That(s.D.Pauses.Unpause(run.Id)).Succeeded();
        await Assert.That(s.Get(run).Pause).IsNull();
        await Assert.That(s.D.Health.Get(paused.PipelineId).PausedRuns).IsEmpty();
        await Assert.That(s.Active(run)).IsEquivalentTo(["deploy-beta"]);
        s.Succeed(run, "deploy-beta");
        s.Succeed(run, "summary");
        await Assert.That(s.Get(run).Status).IsEqualTo(RunStatus.Succeeded);
    }

    [Test]
    public async Task PausedRun_InItsLastStage_Succeeds()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input(deployTo: "beta"));
        s.SucceedThroughDeployBeta(run);
        await Assert.That(s.Active(run)).IsEquivalentTo(["summary"]);

        await Assert.That(s.D.Pauses.Pause(run.Id)).Succeeded();
        s.Succeed(run, "summary");

        var done = s.Get(run);
        await Assert.That(done.Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(s.D.Views.Summarize(done).PausedAt).IsEqualTo(done.Pause!.At);
    }

    [Test]
    public async Task PausedRun_StillRetriesAndFailsInItsStage_AndStaysPausedWhenItsStepIsRerun()
    {
        var s = new SchedulerScenario(Mutated(root => ManifestFixture.Step(root, "build")["retries"] = 1));
        var run = s.Start(Input());
        s.Succeed(run, "checkout");
        await Assert.That(s.D.Pauses.Pause(run.Id)).Succeeded();

        s.Fail(run, "build");
        await Assert.That(s.All(run, "build").Count).IsEqualTo(2);
        s.Succeed(run, "test");
        s.Fail(run, "build");

        var failed = s.Get(run);
        await Assert.That(failed.Status).IsEqualTo(RunStatus.Failed);
        await Assert.That(failed.Pause).IsNotNull();
        await Assert.That(s.D.Views.Summarize(failed).PausedAt).IsEqualTo(failed.Pause!.At);

        await Assert.That(s.D.Continuations.RerunStep(run.Id, "build", continueAfter: true)).Succeeded();
        s.Succeed(run, "build");

        var held = s.Get(run);
        await Assert.That(held.Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.D.Views.Summarize(held).PausedAt).IsEqualTo(failed.Pause!.At);
        await Assert.That(s.Latest(run, "deploy-beta")).IsNull();

        await Assert.That(s.D.Pauses.Unpause(run.Id)).Succeeded();
        await Assert.That(s.Active(run)).IsEquivalentTo(["deploy-beta"]);
    }

    [Test]
    public async Task ResumedPausedRun_IsSupersededByANewerRunThatStartedItsNextStageBeforeTheResume()
    {
        var s = new SchedulerScenario();
        var older = s.Start(Input());
        s.Succeed(older, "checkout");
        await Assert.That(s.D.Pauses.Pause(older.Id)).Succeeded();
        s.Succeed(older, "test");
        s.Fail(older, "build");
        await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Failed);

        var newer = s.Start(Input(sha: OtherSha));
        s.Succeed(newer, "checkout");
        s.Succeed(newer, "build");
        s.Succeed(newer, "test");
        await Assert.That(s.Active(newer)).IsEquivalentTo(["deploy-beta"]);

        await Assert.That(s.D.Continuations.RerunStep(older.Id, "build", continueAfter: true)).Succeeded();
        s.Succeed(older, "build");

        var superseded = s.Get(older);
        await Assert.That(superseded.Status).IsEqualTo(RunStatus.Superseded);
        await Assert.That(superseded.Pause).IsNull();
        await Assert.That(s.Latest(older, "deploy-beta")).IsNull();
    }

    [Test]
    public async Task Unpause_ClearsThePauseAFailedRunKept()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());
        s.Succeed(run, "checkout");
        await Assert.That(s.D.Pauses.Pause(run.Id)).Succeeded();
        s.Succeed(run, "test");
        s.Fail(run, "build");

        await Assert.That(s.D.Pauses.Unpause(run.Id)).Succeeded();
        await Assert.That(s.D.Views.Summarize(s.Get(run)).PausedAt).IsNull();
        await Assert.That(s.D.Continuations.RerunStep(run.Id, "build", continueAfter: true)).Succeeded();
        s.Succeed(run, "build");
        await Assert.That(s.Active(run)).IsEquivalentTo(["deploy-beta"]);
    }

    [Test]
    public async Task PausedRun_HeldAtTheBarrier_IsSupersededOnceANewerRunStartsItsNextStage()
    {
        var s = new SchedulerScenario();
        var older = s.Start(Input());
        s.Succeed(older, "checkout");
        await Assert.That(s.D.Pauses.Pause(older.Id)).Succeeded();
        s.Succeed(older, "build");
        s.Succeed(older, "test");

        var newer = s.Start(Input(sha: OtherSha));
        s.Succeed(newer, "checkout");
        s.Succeed(newer, "build");
        await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Running);
        s.Succeed(newer, "test");

        var superseded = s.Get(older);
        await Assert.That(superseded.Status).IsEqualTo(RunStatus.Superseded);
        await Assert.That(superseded.SupersededBy).IsEqualTo(newer.Id);
        await Assert.That(superseded.Pause).IsNull();
        await Assert.That(s.Latest(older, "deploy-beta")).IsNull();
        await Assert.That(s.Active(newer)).IsEquivalentTo(["deploy-beta"]);
    }

    [Test]
    public async Task PausedRun_WhoseScheduledStepLosesLatestWins_IsSuperseded()
    {
        var s = new SchedulerScenario();
        var older = s.Start(Input());
        s.Succeed(older, "checkout");
        s.MarkInProgress(older, "test");
        await Assert.That(s.D.Pauses.Pause(older.Id)).Succeeded();

        var newer = s.Start(Input(sha: OtherSha));
        s.Succeed(newer, "checkout");
        await Assert.That(s.Latest(older, "build")!.Status).IsTypeOf<Obsolete>();

        s.Succeed(older, "test");
        var superseded = s.Get(older);
        await Assert.That(superseded.Status).IsEqualTo(RunStatus.Superseded);
        await Assert.That(superseded.SupersededBy).IsEqualTo(newer.Id);
        await Assert.That(superseded.Pause).IsNull();
    }

    [Test]
    public async Task PauseAndUnpause_AreIdempotent_AndAPauseSurvivesAPersistenceRoundTrip()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());
        var first = TestRunDomain.Pick(s.D.Pauses.Pause(run.Id));
        s.Clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.That(TestRunDomain.Pick(s.D.Pauses.Pause(run.Id)).Pause).IsEqualTo(first.Pause);

        var json = System.Text.Json.JsonSerializer.Serialize(new Olve.Pipelines.Shared.Persistence.RunDocument(s.Get(run), []),
            Olve.Pipelines.Shared.Persistence.RunPersistenceJsonContext.Default.RunDocument);
        var loaded = System.Text.Json.JsonSerializer.Deserialize(json, Olve.Pipelines.Shared.Persistence.RunPersistenceJsonContext.Default.RunDocument)!;
        await Assert.That(loaded.Run.Pause).IsEqualTo(first.Pause);

        await Assert.That(s.D.Pauses.Unpause(run.Id)).Succeeded();
        await Assert.That(TestRunDomain.Pick(s.D.Pauses.Unpause(run.Id)).Pause).IsNull();
    }
}
