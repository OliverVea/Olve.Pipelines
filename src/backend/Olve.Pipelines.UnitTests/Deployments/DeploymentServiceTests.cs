using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Deployments;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Stages;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Utilities.Ids;
using Olve.Utilities.Paginations;

namespace Olve.Pipelines.UnitTests.Deployments;

public class DeploymentServiceTests
{
    private const string Input = """{"source":{"repo":"o/r","sha":"0123abc","tree":{"run":1,"step":"checkout","attempt":1,"path":"tree/","sha256":"x"}},"image":{"repository":"r/app","tag":"t","digest":"sha256:42"}}""";

    private static (TestRunDomain D, Run Run) Setup(RunTrigger? trigger = null)
    {
        var d = new TestRunDomain().WireEvents();
        var manifest = ManifestFixture.Edit(r =>
        {
            ManifestFixture.Step(r, "deploy-beta")["env"] = "beta";
            r["stages"]![2]!["systemName"] = "beta";
            r["stages"]![2]!["displayName"] = "Beta";
        });
        var version = d.AddVersion(d.CreatePipeline("app").Id, manifest);
        return (d, d.CreateRun(version, trigger: trigger));
    }

    private static Attempt Succeed(TestRunDomain d, Run run, string step, string? input = Input)
    {
        var attempt = TestRunDomain.Pick(d.AttemptService.Schedule(run.Id, step, input: input));
        TestRunDomain.Pick(d.AttemptService.MarkInProgress(attempt.Id));
        _ = d.AttemptService.MarkSucceeded(attempt.Id, """{"release":"app","namespace":"apps-beta"}""");
        return d.Get(attempt.Id);
    }

    [Test]
    public async Task ASucceededDeployStep_RecordsWhatItDeployed()
    {
        var (d, run) = Setup();

        var attempt = Succeed(d, run, "deploy-beta");

        var deployment = d.Deployments.List().Single();
        await Assert.That(deployment.Env).IsEqualTo("beta");
        await Assert.That(deployment.StepName).IsEqualTo("deploy-beta");
        await Assert.That(deployment.RunNumber).IsEqualTo(run.Number);
        await Assert.That(deployment.AttemptId).IsEqualTo(attempt.Id);
        await Assert.That(deployment.VersionId).IsEqualTo(run.VersionId);
        await Assert.That(deployment.Commit).IsEqualTo("0123abc");
        await Assert.That(deployment.Input).IsEqualTo(Input);
        await Assert.That(deployment.Output).IsEqualTo("""{"release":"app","namespace":"apps-beta"}""");
        await Assert.That(deployment.DeployedAt).IsEqualTo(((AttemptStatus.Succeeded)attempt.Status).FinishedAt);
    }

    [Test]
    public async Task AStepWithoutEnv_RecordsNothing()
    {
        var (d, run) = Setup();

        Succeed(d, run, "build");

        await Assert.That(d.Deployments.List()).IsEmpty();
    }

    private static Attempt Start(TestRunDomain d, Run run, string step, string? input = Input)
    {
        var attempt = TestRunDomain.Pick(d.AttemptService.Schedule(run.Id, step, input: input));
        TestRunDomain.Pick(d.AttemptService.MarkInProgress(attempt.Id));
        return d.Get(attempt.Id);
    }

    private static EnvironmentView Beta(TestRunDomain d) => d.DeploymentService.Environments().Single(e => e.Newest.Env == "beta");

    [Test]
    public async Task ADeployThatStarts_IsRecordedInProgress_AndTheEnvIsDeploying()
    {
        var (d, run) = Setup();

        var attempt = Start(d, run, "deploy-beta");

        var record = d.Deployments.List().Single();
        await Assert.That(record.Outcome).IsEqualTo(DeploymentOutcome.InProgress);
        await Assert.That(record.AttemptId).IsEqualTo(attempt.Id);
        await Assert.That(record.Commit).IsEqualTo("0123abc");
        await Assert.That(record.Input).IsEqualTo(Input);
        await Assert.That(record.StartedAt).IsEqualTo(attempt.StartedAt());
        await Assert.That(record.StageName).IsEqualTo("beta");
        await Assert.That(Beta(d).State).IsEqualTo(EnvironmentState.Deploying);
        await Assert.That(d.DeploymentService.Current()).IsEmpty();
    }

    [Test]
    public async Task ASucceededDeploy_TurnsItsRecordSucceeded_AndTheEnvOk()
    {
        var (d, run) = Setup();

        var attempt = Succeed(d, run, "deploy-beta");

        var record = d.Deployments.List().Single();
        await Assert.That(record.Outcome).IsEqualTo(DeploymentOutcome.Succeeded);
        await Assert.That(record.StartedAt).IsEqualTo(attempt.StartedAt());
        await Assert.That(record.DeployedAt).IsEqualTo(attempt.FinishedAt());
        await Assert.That(Beta(d).State).IsEqualTo(EnvironmentState.Ok);
        await Assert.That(Beta(d).Attempted).IsNull();
    }

    [Test]
    [Arguments(AttemptFailureKind.Handler, DeploymentOutcome.Failed)]
    [Arguments(AttemptFailureKind.DeadlineExceeded, DeploymentOutcome.Failed)]
    [Arguments(AttemptFailureKind.JobLost, DeploymentOutcome.Lost)]
    [Arguments(AttemptFailureKind.Evicted, DeploymentOutcome.Lost)]
    public async Task ADeployThatFailsAfterItStarted_LeavesTheEnvUnknown_AndTheLastSuccessCurrent(AttemptFailureKind kind, DeploymentOutcome outcome)
    {
        var (d, first) = Setup();
        Succeed(d, first, "deploy-beta");
        var second = d.CreateRun(d.VersionService.ListByPipeline(first.PipelineId).Single());
        var attempt = Start(d, second, "deploy-beta");

        _ = d.AttemptService.MarkFailed(attempt.Id, "helm failed", kind);

        var env = Beta(d);
        await Assert.That(env.State).IsEqualTo(EnvironmentState.Unknown);
        await Assert.That(env.LastSucceeded!.RunNumber).IsEqualTo(first.Number);
        await Assert.That(env.Attempted!.RunNumber).IsEqualTo(second.Number);
        await Assert.That(env.Attempted.Outcome).IsEqualTo(outcome);
        await Assert.That(d.DeploymentService.Current().Single().RunNumber).IsEqualTo(first.Number);
        await Assert.That(d.DeploymentService.Attempted().Single().RunNumber).IsEqualTo(second.Number);
        await Assert.That(d.DeploymentService.History(first.PipelineId, "beta", new OffsetPagination(0, 20)).Items.Select(h => h.EffectiveOutcome))
            .IsEquivalentTo(new[] { outcome, DeploymentOutcome.Succeeded }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ADeployCancelledMidway_IsRecordedCancelled()
    {
        var (d, run) = Setup();
        var attempt = Start(d, run, "deploy-beta");

        _ = d.AttemptService.Cancel(attempt.Id);

        await Assert.That(d.Deployments.List().Single().Outcome).IsEqualTo(DeploymentOutcome.Cancelled);
        // Never deployed successfully: the row is the attempt.
        await Assert.That(Beta(d).State).IsEqualTo(EnvironmentState.Unknown);
        await Assert.That(Beta(d).LastSucceeded).IsNull();
        await Assert.That(Beta(d).Shown.Outcome).IsEqualTo(DeploymentOutcome.Cancelled);
    }

    [Test]
    public async Task OnlyALaterSuccess_ClearsUnknown()
    {
        var (d, first) = Setup();
        var version = d.VersionService.ListByPipeline(first.PipelineId).Single();
        Succeed(d, first, "deploy-beta");
        var failed = Start(d, d.CreateRun(version), "deploy-beta");
        _ = d.AttemptService.MarkFailed(failed.Id, "helm failed");
        // Another step succeeding changes nothing for beta.
        Succeed(d, first, "build");
        var unknown = Beta(d).State;

        var third = d.CreateRun(version);
        Succeed(d, third, "deploy-beta");

        await Assert.That(unknown).IsEqualTo(EnvironmentState.Unknown);
        await Assert.That(Beta(d).State).IsEqualTo(EnvironmentState.Ok);
        await Assert.That(Beta(d).LastSucceeded!.RunNumber).IsEqualTo(third.Number);
        await Assert.That(d.DeploymentService.Attempted()).IsEmpty();
    }

    [Test]
    public async Task AnAttemptThatEndsBeforeItDeploys_RecordsNothing()
    {
        var (d, run) = Setup();
        var cancelled = TestRunDomain.Pick(d.AttemptService.Schedule(run.Id, "deploy-beta", input: Input));
        _ = d.AttemptService.Cancel(cancelled.Id);
        var notRun = TestRunDomain.Pick(d.AttemptService.Schedule(run.Id, "deploy-beta", input: Input));
        _ = d.AttemptService.MarkFailed(notRun.Id, "K8s submission failed", AttemptFailureKind.LaunchFailed);

        await Assert.That(d.Deployments.List()).IsEmpty();
    }

    [Test]
    public async Task APreflight_IsNotADeploy()
    {
        var (d, run) = Setup();
        var attempt = TestRunDomain.Pick(d.AttemptService.Schedule(run.Id, "deploy-beta", input: Input, awaitsInput: true, preflight: true));
        TestRunDomain.Pick(d.AttemptService.MarkInProgress(attempt.Id));
        var during = d.Deployments.List().ToList();

        _ = d.AttemptService.MarkFailed(attempt.Id, "preflight failed");

        await Assert.That(during).IsEmpty();
        await Assert.That(d.Deployments.List()).IsEmpty();
    }

    [Test]
    public async Task AHandlerThatSkipsAfterItStarted_DeployedNothing()
    {
        var (d, run) = Setup();
        var attempt = Start(d, run, "deploy-beta");

        _ = d.AttemptService.MarkSkipped(attempt.Id, "nothing to deploy");

        await Assert.That(d.Deployments.List()).IsEmpty();
    }

    [Test]
    public async Task AFailedAttemptStartedBeforeRecordsWereKept_IsRecordedWhenItEnds()
    {
        var (d, run) = Setup();
        var attempt = Start(d, run, "deploy-beta");
        // As after an upgrade: the attempt was running before its start was recorded.
        _ = d.Deployments.Delete(Deployment.IdOf(attempt.Id));

        _ = d.AttemptService.MarkFailed(attempt.Id, "K8s Job 'x' no longer exists", AttemptFailureKind.JobLost);

        await Assert.That(d.Deployments.List().Single().Outcome).IsEqualTo(DeploymentOutcome.Lost);
    }

    [Test]
    public async Task TheApiRow_ShowsTheLastSuccess_TheStateAndTheNewerAttempt()
    {
        var (d, first) = Setup();
        Succeed(d, first, "deploy-beta");
        var second = d.CreateRun(d.VersionService.ListByPipeline(first.PipelineId).Single());
        var attempt = Start(d, second, "deploy-beta");
        _ = d.AttemptService.Cancel(attempt.Id);

        var row = DeploymentViews.ToApi(Beta(d), "app", d.DeploymentService);
        var history = d.DeploymentService.History(first.PipelineId, "beta", new OffsetPagination(0, 20)).Items.Select(h => DeploymentViews.ToApi(h, "app")).ToList();

        await Assert.That(row.RunNumber).IsEqualTo(first.Number);
        await Assert.That(row.Outcome).IsEqualTo(Olve.Pipelines.Api.DeploymentOutcome.Succeeded);
        await Assert.That(row.State).IsEqualTo(Olve.Pipelines.Api.EnvironmentState.Unknown);
        await Assert.That(row.Attempted!.RunNumber).IsEqualTo(second.Number);
        await Assert.That(row.Attempted.Outcome).IsEqualTo(Olve.Pipelines.Api.DeploymentOutcome.Cancelled);
        await Assert.That(row.Attempted.State).IsNull();
        await Assert.That(history.Select(h => h.Outcome)).IsEquivalentTo(
            new Olve.Pipelines.Api.DeploymentOutcome?[] { Olve.Pipelines.Api.DeploymentOutcome.Cancelled, Olve.Pipelines.Api.DeploymentOutcome.Succeeded },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // History rows carry no state.
        await Assert.That(history[0].State).IsNull();
    }

    [Test]
    public async Task ALegacyRecordWithoutAnOutcome_IsASuccess()
    {
        var (d, run) = Setup();
        Succeed(d, run, "deploy-beta");
        d.Deployments.Set(d.Deployments.List().Single() with { Outcome = null, StartedAt = null });

        await Assert.That(Beta(d).State).IsEqualTo(EnvironmentState.Ok);
        await Assert.That(DeploymentViews.ToApi(Beta(d), "app", d.DeploymentService).Outcome).IsEqualTo(Olve.Pipelines.Api.DeploymentOutcome.Succeeded);
    }

    [Test]
    public async Task WithoutASourceInput_TheCommitIsThePushedHead()
    {
        var (d, run) = Setup(new RunTrigger(RunTriggerKind.Push, Origin: new RunOrigin(DateTimeOffset.UnixEpoch, "webhook", PushSha: "feedbee")));

        Succeed(d, run, "deploy-beta", """{"image":{"digest":"sha256:42"}}""");

        await Assert.That(d.Deployments.List().Single().Commit).IsEqualTo("feedbee");
    }

    [Test]
    public async Task ARerunOfAPushRun_KeepsThePushedHead_WhileItsInputIsTheSame()
    {
        var (d, pushed) = Setup(new RunTrigger(RunTriggerKind.Push, Origin: new RunOrigin(DateTimeOffset.UnixEpoch, "webhook", PushSha: "feedbee")));
        var version = d.VersionService.ListByPipeline(pushed.PipelineId).Single();
        var rerun = d.CreateRun(version, pushed.Input, rerunOf: pushed.Id);
        var rerunOfRerun = d.CreateRun(version, pushed.Input, rerunOf: rerun.Id);
        var changed = d.CreateRun(version, """{"sha":"other"}""", rerunOf: pushed.Id);

        Succeed(d, rerun, "deploy-beta", """{"image":{"digest":"sha256:42"}}""");
        Succeed(d, rerunOfRerun, "deploy-beta", """{"image":{"digest":"sha256:42"}}""");
        Succeed(d, changed, "deploy-beta", """{"image":{"digest":"sha256:42"}}""");

        var commits = d.Deployments.List().ToDictionary(x => x.RunId, x => x.Commit);
        await Assert.That(commits[rerun.Id]).IsEqualTo("feedbee");
        await Assert.That(commits[rerunOfRerun.Id]).IsEqualTo("feedbee");
        // A rerun with a changed input may deploy another commit: no push SHA to go by.
        await Assert.That(commits[changed.Id]).IsNull();
    }

    [Test]
    public async Task ADeletedRun_TakesItsDeploymentsWithIt()
    {
        var (d, run) = Setup();
        Succeed(d, run, "deploy-beta");

        _ = d.RunService.Delete(run.Id);

        await Assert.That(d.Deployments.List()).IsEmpty();
    }

    [Test]
    public async Task History_IsNewestFirst_AndCurrentIsTheNewestByTime()
    {
        var (d, first) = Setup();
        Succeed(d, first, "deploy-beta");
        var second = d.CreateRun(d.VersionService.ListByPipeline(first.PipelineId).Single());
        Succeed(d, second, "deploy-beta");
        // A rerun of the older run's deploy is what beta runs now.
        Succeed(d, first, "deploy-beta");

        var history = d.DeploymentService.History(first.PipelineId, "beta", new OffsetPagination(0, 20)).Items;
        var current = d.DeploymentService.Current();

        await Assert.That(history.Select(h => (h.RunNumber, h.AttemptNumber))).IsEquivalentTo(new[] { (first.Number, 2), (second.Number, 1), (first.Number, 1) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(current.Single().AttemptNumber).IsEqualTo(2);
        await Assert.That(current.Single().RunNumber).IsEqualTo(first.Number);
    }

    [Test]
    public async Task ARecord_StoresItsStage()
    {
        var (d, run) = Setup();

        Succeed(d, run, "deploy-beta");

        var deployment = d.Deployments.List().Single();
        await Assert.That(deployment.StageId).IsEqualTo(Stage.IdOf(run.VersionId, "stages[2]"));
        await Assert.That(deployment.StageName).IsEqualTo("beta");
        await Assert.That(deployment.StageDisplayName).IsEqualTo("Beta");
    }

    [Test]
    public async Task TheApiView_NamesTheStage_AndTheRunViewNamesItsStages()
    {
        var (d, run) = Setup();
        Succeed(d, run, "deploy-beta");

        var view = DeploymentViews.ToApi(d.Deployments.List().Single(), "app", d.DeploymentService.StageOf(d.Deployments.List().Single()));
        var stages = TestRunDomain.Pick(d.Views.Get(run.PipelineId, run.Number)).Stages;

        await Assert.That(view.StageId).IsEqualTo(Stage.IdOf(run.VersionId, "stages[2]").Value.Value);
        await Assert.That(view.StageName).IsEqualTo("beta");
        await Assert.That(view.StageDisplayName).IsEqualTo("Beta");
        await Assert.That(stages[2].SystemName).IsEqualTo("beta");
        await Assert.That(stages[2].DisplayName).IsEqualTo("Beta");
        await Assert.That(stages[0].SystemName).IsNull();
    }

    [Test]
    public async Task AnOlderRecordWithoutAStage_GetsItFromItsRunsPlan()
    {
        var (d, run) = Setup();
        Succeed(d, run, "deploy-beta");
        var old = d.Deployments.List().Single() with { StageId = null, StageName = null, StageDisplayName = null };

        var stage = d.DeploymentService.StageOf(old);

        await Assert.That(stage!.Id).IsEqualTo(Stage.IdOf(run.VersionId, "stages[2]"));
        await Assert.That(stage.SystemName).IsEqualTo("beta");
        await Assert.That(stage.Label).IsEqualTo("Beta");
    }

    [Test]
    public async Task ARenamedStep_IsNoLongerCurrent()
    {
        var (d, run) = Setup();
        Succeed(d, run, "deploy-beta");
        var renamed = d.AddVersion(run.PipelineId, ManifestFixture.Edit(r =>
        {
            ManifestFixture.Step(r, "deploy-beta")["name"] = "deploy-staging";
        }));

        TestRunDomain.Pick(d.ActivationService.BeginSwitch(run.PipelineId, run.VersionId));
        var before = d.DeploymentService.Current();
        TestRunDomain.Pick(d.ActivationService.BeginSwitch(run.PipelineId, renamed.Id));
        _ = d.ActivationService.CompleteSwitch(run.PipelineId);
        var after = d.DeploymentService.Current();

        await Assert.That(before.Single().StepName).IsEqualTo("deploy-beta");
        await Assert.That(after).IsEmpty();
    }

    [Test]
    [Arguments("staging")]
    [Arguments(null)]
    public async Task AStepThatNoLongerDeploysToItsEnv_IsNoLongerCurrentThere(string? env)
    {
        var (d, run) = Setup();
        Succeed(d, run, "deploy-beta");
        var moved = d.AddVersion(run.PipelineId, ManifestFixture.Edit(r =>
        {
            var step = ManifestFixture.Step(r, "deploy-beta");
            if (env is null) step.Remove("env");
            else step["env"] = env;
        }));

        TestRunDomain.Pick(d.ActivationService.BeginSwitch(run.PipelineId, moved.Id));
        _ = d.ActivationService.CompleteSwitch(run.PipelineId);

        await Assert.That(d.DeploymentService.Current()).IsEmpty();
        await Assert.That(d.DeploymentService.History(run.PipelineId, "beta", new OffsetPagination(0, 20)).Items).Count().IsEqualTo(1);
    }

    [Test]
    public async Task StageIds_AreFixedPerVersionAndPlace()
    {
        var (d, run) = Setup();
        var other = d.AddVersion(run.PipelineId, ManifestFixture.Text);

        await Assert.That(Stage.IdOf(run.VersionId, "stages[2]")).IsEqualTo(Stage.IdOf(run.VersionId, "stages[2]"));
        await Assert.That(Stage.IdOf(run.VersionId, "stages[2]")).IsNotEqualTo(Stage.IdOf(run.VersionId, "stages[1]"));
        await Assert.That(Stage.IdOf(run.VersionId, "stages[2]")).IsNotEqualTo(Stage.IdOf(other.Id, "stages[2]"));
        var plan = TestRunDomain.Pick(d.Plans.Get(run.VersionId));
        await Assert.That(plan.Stages[2].Stage.Id).IsEqualTo(Stage.IdOf(run.VersionId, "stages[2]"));
        await Assert.That(plan.Stages[3].Stage.Path).IsEqualTo("stages[3].stages[0]");
    }
}
