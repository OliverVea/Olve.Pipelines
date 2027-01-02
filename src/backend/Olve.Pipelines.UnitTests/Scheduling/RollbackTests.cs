using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Rollbacks;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.UnitTests.Manifests;

namespace Olve.Pipelines.UnitTests.Scheduling;

/// <summary>
/// Rollback until a stage to a build (<c>pl rollback --until-stage</c>) on the self-deploy fixture: checkout, build + test,
/// deploy-beta (stage <c>beta</c>), deploy-prod (stage <c>prod</c>, when deployTo is prod), publish-cli (when publishCli),
/// summary.
/// </summary>
public class RollbackTests
{
    internal static string Manifest(Action<JsonObject>? more = null) => SchedulerScenario.Mutated(r =>
    {
        r["stages"]![2]!["systemName"] = "beta";
        r["stages"]![3]!["stages"]![0]!["systemName"] = "prod";
        more?.Invoke(r);
    });

    internal static SchedulerScenario Scenario(Action<JsonObject>? more = null) => new(Manifest(more));

    private static SchedulerScenario WithRollbackActions(params string[] steps) =>
        Scenario(r => { foreach (var step in steps) ManifestFixture.Step(r, step)["rollback"] = true; });

    /// <summary>A finished run through deploy-beta, and through deploy-prod when it goes to prod.</summary>
    internal static Run Deployed(SchedulerScenario s, string deployTo = "prod")
    {
        var run = s.Start(SchedulerScenario.Input(deployTo, publishCli: false));
        s.SucceedThroughDeployBeta(run);
        if (deployTo == "prod")
            s.Succeed(run, "deploy-prod");
        s.Succeed(run, "summary");
        return s.Get(run);
    }

    /// <summary>A run through build and test, with deploy-beta scheduled.</summary>
    internal static Run Built(SchedulerScenario s)
    {
        var run = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.Succeed(run, "checkout");
        s.Succeed(run, "build");
        s.Succeed(run, "test");
        return s.Get(run);
    }

    internal static Result<Run> TryRollBack(SchedulerScenario s, Run build, string stage = "beta") =>
        s.D.Rollbacks.Execute(s.Pipeline.Id, stage, build.Number, "tester");

    internal static Run RollBack(SchedulerScenario s, Run build, string stage = "beta") => TestRunDomain.Pick(TryRollBack(s, build, stage));

    private static RollbackPlan Preview(SchedulerScenario s, Run build, string stage = "beta") =>
        TestRunDomain.Pick(s.D.Rollbacks.Preview(s.Pipeline.Id, stage, build.Number));

    private static (string, RollbackStepAction)[] Actions(RollbackPlan plan) => [.. plan.Steps.Select(p => (p.Unit, p.Action))];

    private static void Do(Result result)
    {
        if (result.TryPickProblems(out var problems))
            throw new InvalidOperationException(string.Join("; ", problems.Select(p => p.FormattedMessage)));
    }

    private static IReadOnlyList<string> Blocked(SchedulerScenario s) => s.D.GateService.ListBlocked(s.Pipeline.Id);

    private static void SucceedRunning(SchedulerScenario s, Run run, string step)
    {
        var attempt = s.Latest(run, step)!;
        Do(s.D.AttemptService.MarkSucceeded(attempt.Id, SchedulerScenario.DefaultOutput(run.Number, step, attempt.Number)));
    }

    private static string BuildOf(SchedulerScenario s, Run run, string step) =>
        SchedulerScenario.Json(s.Latest(run, step)!.Input)!["artifact"]!["image"]!["run"]!.ToJsonString();

    // 16 is deployed, 17 is deploying beta: rolling back until beta to 15 pauses 17 and blocks beta; 15 deploys over 16
    // through prod; unblocking and unpausing lets 17 go on over 15. 17's deploy-beta is running, or still queued (it
    // keeps its place: the rollback deploys after it).
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RollingBackTo15_Over16_PausesAndHolds17_ThenUnblockAndUnpauseLet17DeployOver15(bool running)
    {
        var s = Scenario();
        var b15 = Deployed(s);
        var b16 = Deployed(s);
        var b17 = Built(s);
        if (running)
            s.MarkInProgress(b17, "deploy-beta");

        var rollback = RollBack(s, b15);

        await Assert.That(rollback.Rollback!.TargetRunNumber).IsEqualTo(b15.Number);
        await Assert.That(rollback.Rollback.Paused!).IsEquivalentTo([b17.Number]);
        await Assert.That(s.Get(b17).Pause).IsNotNull();
        var summary = s.D.Views.Summarize(s.Get(b17));
        await Assert.That(summary.PausedByRollback).IsEqualTo(rollback.Number);
        await Assert.That(summary.PausedBy).IsNull();
        await Assert.That(Blocked(s)).IsEquivalentTo(["deploy-beta"]);
        // Steps before the cut are reused from 15: no attempts, and deploy-beta gets 15's build.
        await Assert.That(s.D.AttemptService.ListByRun(rollback.Id).Select(a => a.StepName)).IsEquivalentTo(["deploy-beta"]);
        await Assert.That(s.Latest(rollback, "deploy-beta")!.Input).IsEqualTo(s.Latest(b15, "deploy-beta")!.Input);
        await Assert.That(s.Latest(b17, "deploy-beta")!.Status.Discriminator()).IsEqualTo(running ? "in-progress" : "scheduled");

        if (running)
            SucceedRunning(s, b17, "deploy-beta");
        else
            s.Succeed(b17, "deploy-beta");
        await Assert.That(s.Latest(b17, "deploy-prod")).IsNull();

        s.Succeed(rollback, "deploy-beta");
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "summary");
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(s.Get(b16).Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(s.Latest(b17, "deploy-prod")).IsNull();
        await Assert.That(Blocked(s)).IsEquivalentTo(["deploy-beta"]);

        Do(s.D.GateService.Unblock(s.Pipeline.Id, "deploy-beta"));
        TestRunDomain.Pick(s.D.Pauses.Unpause(b17.Id));
        s.Succeed(b17, "deploy-prod");
        s.Succeed(b17, "summary");
        await Assert.That(s.Get(b17).Status).IsEqualTo(RunStatus.Succeeded);
    }

    // B superseded A at beta and is broken: A only has to have been built, so it can be the target; it deploys beta
    // and prod for the first time.
    [Test]
    public async Task RollingBackB_KeepsA_ABuildSupersededBeforeBeta()
    {
        var s = Scenario();
        var a = Built(s);
        var b = Built(s);
        await Assert.That(s.Get(a).Status).IsEqualTo(RunStatus.Superseded);
        s.Succeed(b, "deploy-beta");
        s.Succeed(b, "deploy-prod");
        s.Succeed(b, "summary");

        await Assert.That(Actions(Preview(s, a))).IsEquivalentTo(new[]
        {
            ("checkout", RollbackStepAction.Reuse), ("build", RollbackStepAction.Reuse), ("test", RollbackStepAction.Reuse),
            ("deploy-beta", RollbackStepAction.FirstRun), ("deploy-prod", RollbackStepAction.FirstRun),
            ("publish-cli", RollbackStepAction.Excluded), ("summary", RollbackStepAction.FirstRun),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var rollback = RollBack(s, a);
        var view = TestRunDomain.Pick(s.D.Views.Get(s.Pipeline.Id, rollback.Number)).Stages.SelectMany(st => st.Steps).ToDictionary(v => v.Name);
        await Assert.That(view["build"].Status).IsEqualTo(Olve.Pipelines.Api.RunStepStatus.Reused);
        await Assert.That(view["build"].Reason).IsEqualTo($"reused from #{a.Number}");
        await Assert.That(view["publish-cli"].Status).IsEqualTo(Olve.Pipelines.Api.RunStepStatus.Excluded);
        await Assert.That(BuildOf(s, rollback, "deploy-beta")).IsEqualTo(a.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
        s.Succeed(rollback, "deploy-beta");
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "summary");
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
    }

    // A build held at someone's block past the cut is paused too; that block holds the rollback run as well, while the
    // blocks rollbacks set (its own cut stage's, an earlier rollback's) do not.
    [Test]
    public async Task AnOperatorsBlockHoldsTheRollback_ARollbacksBlockDoesNot()
    {
        var s = Scenario();
        var b1 = Deployed(s);
        var b2 = Deployed(s);
        var first = RollBack(s, b2, "prod");
        s.Succeed(first, "deploy-prod");
        s.Succeed(first, "summary");
        Do(s.D.GateService.Block(s.Pipeline.Id, "summary"));
        var held = Built(s);
        s.Succeed(held, "deploy-beta");
        await Assert.That(s.Get(held).HeldAt).IsEqualTo("deploy-prod");

        var rollback = RollBack(s, b1);

        await Assert.That(s.Get(held).Pause).IsNotNull();
        s.Succeed(rollback, "deploy-beta");
        s.Succeed(rollback, "deploy-prod");
        await Assert.That(s.Get(rollback).HeldAt).IsEqualTo("summary");
        Do(s.D.GateService.Unblock(s.Pipeline.Id, "summary"));
        s.Succeed(rollback, "summary");
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);

        Do(s.D.GateService.Unblock(s.Pipeline.Id, "deploy-prod"));
        await Assert.That(s.Latest(held, "deploy-prod")).IsNull();
        await Assert.That(Blocked(s)).IsEquivalentTo(["deploy-beta"]);
    }

    // A step the target ran uses its rollback action, with both builds' outputs; one the target never ran runs normally.
    [Test]
    public async Task AStepTheTargetRan_UsesItsRollbackAction_OneItNeverRan_RunsNormally()
    {
        var s = WithRollbackActions("deploy-prod", "summary");
        var a = Deployed(s);
        var b = Deployed(s);
        var c = Built(s);
        s.Succeed(c, "deploy-beta");
        s.Fail(c, "deploy-prod");

        await Assert.That(Actions(Preview(s, a)).Where(x => x.Item2 is not RollbackStepAction.Reuse)).IsEquivalentTo(new[]
        {
            ("deploy-beta", RollbackStepAction.Rerun), ("deploy-prod", RollbackStepAction.RollbackAction),
            ("publish-cli", RollbackStepAction.Excluded), ("summary", RollbackStepAction.RollbackAction),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var firstRun = Preview(s, c, "prod").Steps.Single(x => x.Unit == "deploy-prod");
        await Assert.That(firstRun.Action).IsEqualTo(RollbackStepAction.FirstRun);
        await Assert.That(firstRun.Publishes).IsTrue();
        await Assert.That(Preview(s, a).Steps.Any(x => x.Publishes)).IsFalse();

        var rollback = RollBack(s, a);
        s.Succeed(rollback, "deploy-beta");
        var prod = TestRunDomain.Pick(s.D.Launches.Get(s.Latest(rollback, "deploy-prod")!.Id));
        await Assert.That(prod.RollbackAction).IsTrue();
        var context = JsonNode.Parse(prod.InputJson)![AttemptLaunchService.RollbackKey]!;
        await Assert.That(context["target"]!["run"]!.GetValue<int>()).IsEqualTo(a.Number);
        await Assert.That(context["target"]!["version"]!.GetValue<string>()).IsEqualTo(a.VersionStamp);
        await Assert.That(JsonNode.DeepEquals(context["target"]!["output"], JsonNode.Parse(s.Latest(a, "deploy-prod")!.Output!.Json))).IsTrue();
        await Assert.That(context["current"]!["run"]!.GetValue<int>()).IsEqualTo(b.Number);
        await Assert.That(s.Latest(rollback, "deploy-prod")!.Input!).DoesNotContain(AttemptLaunchService.RollbackKey);
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "summary");
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);

        var again = RollBack(s, c, "prod");
        var first = TestRunDomain.Pick(s.D.Launches.Get(s.Latest(again, "deploy-prod")!.Id));
        await Assert.That(first.RollbackAction).IsFalse();
    }

    [Test]
    public async Task AFailedStep_StopsTheRollback_AndTheBlockStays()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        var rollback = RollBack(s, a);

        s.Fail(rollback, "deploy-beta");

        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Failed);
        await Assert.That(s.Latest(rollback, "deploy-prod")).IsNull();
        await Assert.That(Blocked(s)).IsEquivalentTo(["deploy-beta"]);
        await s.D.Continuations.RerunStep(rollback.Id, "deploy-beta", true).Problems.IsSingle<ConflictProblem>(
            $"Run #{rollback.Number} is a rollback run; roll back again with `pl rollback <pipeline> --until-stage <stage> --build <build>`.");
    }

    // The picker's list: finished builds of the active version that finished every stage before the cut and include it.
    [Test]
    public async Task TheBuildsToPick_AreEveryEligibleBuild_NewestFirst()
    {
        var s = Scenario();
        var prod = Deployed(s);
        var betaOnly = Deployed(s, deployTo: "beta");
        var failed = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.Succeed(failed, "checkout");
        s.Fail(failed, "build");
        var superseded = Built(s);
        var rollback = RollBack(s, prod, "prod");
        Built(s);

        int[] Candidates(string stage) => [.. TestRunDomain.Pick(s.D.Rollbacks.Candidates(s.Pipeline.Id, stage)).Select(r => r.Number)];

        await Assert.That(s.Get(superseded).Status).IsEqualTo(RunStatus.Superseded);
        await Assert.That(Candidates("beta")).IsEquivalentTo([superseded.Number, betaOnly.Number, prod.Number], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Candidates("prod")).IsEquivalentTo([prod.Number], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(rollback.Status).IsEqualTo(RunStatus.Running);
    }

    // 17 is deploying prod: it is paused there, its deploy finishes (running or queued) and the rollback deploys prod
    // after it; unpausing lets 17 finish.
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ABuildDeployingALaterStage_IsPaused_AndTheRollbackDeploysAfterIt(bool running)
    {
        var s = Scenario();
        var b15 = Deployed(s);
        Deployed(s);
        var b17 = Built(s);
        s.Succeed(b17, "deploy-beta");
        if (running)
            s.MarkInProgress(b17, "deploy-prod");

        var rollback = RollBack(s, b15);
        s.Succeed(rollback, "deploy-beta");

        await Assert.That(s.Latest(rollback, "deploy-prod")!.Status.IsActive()).IsTrue();
        await Assert.That(s.Latest(b17, "deploy-prod")!.Status.IsActive()).IsTrue();
        if (running)
            SucceedRunning(s, b17, "deploy-prod");
        else
            s.Succeed(b17, "deploy-prod");
        await Assert.That(s.Latest(b17, "summary")).IsNull();
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "summary");
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);

        TestRunDomain.Pick(s.D.Pauses.Unpause(b17.Id));
        s.Succeed(b17, "summary");
        await Assert.That(s.Get(b17).Status).IsEqualTo(RunStatus.Succeeded);
    }

    // Catches: a paused build's automatic retry deploying it over the rollback after the rollback took the step.
    [Test]
    public async Task APausedBuild_DoesNotRetryAStepTheRollbackTook()
    {
        var s = Scenario(r => ManifestFixture.Step(r, "deploy-prod")["retries"] = 1);
        var b15 = Deployed(s);
        var b16 = Built(s);
        s.Succeed(b16, "deploy-beta");
        s.MarkInProgress(b16, "deploy-prod");
        var rollback = RollBack(s, b15);
        s.Succeed(rollback, "deploy-beta");

        Do(s.D.AttemptService.MarkFailed(s.Latest(b16, "deploy-prod")!.Id, "boom"));

        await Assert.That(s.All(b16, "deploy-prod").Count).IsEqualTo(1);
        await Assert.That(s.Get(b16).Status).IsEqualTo(RunStatus.Failed);
        await Assert.That(s.Get(b16).Pause).IsNotNull();
    }

    // When the block lifts, the newest held build deploys and older held ones are superseded without an attempt.
    [Test]
    public async Task Unblocking_LetsTheNewestHeldBuildDeploy()
    {
        var s = Scenario();
        var b1 = Deployed(s);
        Deployed(s);
        var rollback = RollBack(s, b1);
        s.Succeed(rollback, "deploy-beta");
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "summary");
        var older = Built(s);
        var newer = Built(s);
        await Assert.That(s.Get(older).HeldAt).IsEqualTo("deploy-beta");
        await Assert.That(s.Get(newer).HeldAt).IsEqualTo("deploy-beta");

        Do(s.D.GateService.Unblock(s.Pipeline.Id, "deploy-beta"));

        await Assert.That(s.Latest(newer, "deploy-beta")!.Status.IsActive()).IsTrue();
        await Assert.That(s.Latest(older, "deploy-beta")).IsNull();
        await Assert.That(s.Get(older).Status).IsEqualTo(RunStatus.Superseded);
    }

    // Every cell of a matrix step before the cut is reused; a build with a failed cell there can't be the target.
    [Test]
    public async Task AMatrixStepBeforeTheCut_IsReusedCellByCell()
    {
        var s = Scenario(r => ManifestFixture.MatrixBuild(r));
        Run Build(bool failOne)
        {
            var run = s.Start(SchedulerScenario.Input("prod", publishCli: false));
            s.Succeed(run, "checkout");
            var cells = s.Active(run).Where(n => n.StartsWith("build[", StringComparison.Ordinal)).ToList();
            foreach (var cell in cells)
                if (failOne && cell == cells[0]) s.Fail(run, cell); else s.Succeed(run, cell);
            if (!failOne)
                s.Succeed(run, "test");
            return s.Get(run);
        }
        var good = Build(failOne: false);
        s.Succeed(good, "deploy-beta");
        s.Succeed(good, "deploy-prod");
        s.Succeed(good, "summary");
        var bad = Build(failOne: true);
        if (s.Latest(bad, "test")?.Status.IsActive() == true)
            s.Succeed(bad, "test");
        var failedCell = s.D.AttemptService.ListByRun(bad.Id).First(a => a.Status is AttemptStatus.Failed).StepName;

        await TryRollBack(s, bad).Problems.IsSingle<ConflictProblem>(
            $"Build #{bad.Number} didn't finish step '{failedCell}' before stage 'beta': it is failed.");
        var reused = Preview(s, good).Steps.Where(p => p.Unit.StartsWith("build[", StringComparison.Ordinal)).ToList();
        await Assert.That(reused.Count).IsEqualTo(4);
        await Assert.That(reused.All(p => p.Action is RollbackStepAction.Reuse)).IsTrue();
        var rollback = RollBack(s, good);
        await Assert.That(s.Latest(rollback, "deploy-beta")!.Input).IsEqualTo(s.Latest(good, "deploy-beta")!.Input);
    }

    // Catches: the preview setting the block or pausing anything.
    [Test]
    public async Task ThePreview_ChangesNothing()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        var inFlight = Built(s);
        s.MarkInProgress(inFlight, "deploy-beta");

        var plan = Preview(s, a);

        await Assert.That(plan.Pauses.Select(p => p.Run.Number)).IsEquivalentTo([inFlight.Number]);
        await Assert.That(Blocked(s)).IsEmpty();
        await Assert.That(s.Get(inFlight).Pause).IsNull();
        await Assert.That(TestRunDomain.Pick(s.D.Rollbacks.State(s.Pipeline.Id)).Latest).IsNull();
    }
}
