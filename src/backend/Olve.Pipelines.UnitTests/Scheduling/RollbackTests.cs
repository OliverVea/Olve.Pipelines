using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Rollbacks;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Utilities.Ids;
using Olve.Utilities.Paginations;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.UnitTests.Scheduling;

/// <summary>
/// Manual rollback (<c>pl rollback --until-stage</c>) on the self-deploy fixture, with deploy-beta (stage <c>beta</c>)
/// and deploy-prod (stage <c>prod</c>) as helm deploys; <c>summary</c> (the last stage) is any other step, which a
/// rollback reruns too: nothing marks which steps deploy.
/// </summary>
public class RollbackTests
{
    internal static readonly IReadOnlySet<string> AllSecrets = new HashSet<string> { "SSH_PRIVATE_KEY", "GITHUB_TOKEN" };

    internal static string Manifest(Action<JsonObject>? more = null) => SchedulerScenario.Mutated(r =>
    {
        var beta = ManifestFixture.Step(r, "deploy-beta");
        beta["kind"] = "helmDeployInCluster";
        var prod = ManifestFixture.Step(r, "deploy-prod");
        prod["kind"] = "helmDeployInCluster";
        r["stages"]![2]!["systemName"] = "beta";
        r["stages"]![3]!["stages"]![0]!["systemName"] = "prod";
        more?.Invoke(r);
    });

    private static SchedulerScenario Scenario(Action<JsonObject>? more = null) => new(Manifest(more));

    /// <summary>A run through deploy-beta, and through deploy-prod and the rest when it goes to prod.</summary>
    internal static Run Deployed(SchedulerScenario s, string deployTo = "prod")
    {
        var run = s.Start(SchedulerScenario.Input(deployTo, publishCli: false));
        s.SucceedThroughDeployBeta(run);
        if (deployTo == "prod")
            s.Succeed(run, "deploy-prod");
        s.Succeed(run, "summary");
        return s.Get(run);
    }

    internal static RollbackPlan Plan(SchedulerScenario s, string stage = "beta", int? build = null, IReadOnlySet<string>? secrets = null) =>
        TestRunDomain.Pick(s.D.Rollbacks.Plan(s.Pipeline.Id, stage, build, secrets ?? AllSecrets));

    internal static RollbackPlan Plan(SchedulerScenario s, Run build, string stage = "beta") => Plan(s, stage, build.Number);

    internal static RollbackOutcome Execute(SchedulerScenario s, RollbackPlan plan, string stage = "beta") =>
        TestRunDomain.Pick(TryExecute(s, plan, stage));

    internal static Result<RollbackOutcome> TryExecute(SchedulerScenario s, RollbackPlan plan, string stage = "beta") =>
        s.D.Rollbacks.Execute(s.Pipeline.Id, stage, plan.Build ?? throw new InvalidOperationException("the plan has no build"),
            [.. plan.Steps.Select(p => new ExpectedStep(p.Step, p.Current, p.Target!.Value))], "tester", AllSecrets);

    /// <summary>Starts a rollback of <paramref name="stage"/> to <paramref name="build"/>.</summary>
    internal static Run RollBack(SchedulerScenario s, Run build, string stage = "beta") =>
        ((RollbackOutcome.Started)Execute(s, Plan(s, build, stage), stage)).Run;

    /// <summary>Succeeds the rollback run's steps as they are scheduled; returns them in the order they ran.</summary>
    private static List<string> Finish(SchedulerScenario s, Run rollback)
    {
        var ran = new List<string>();
        for (var i = 0; i < 20 && s.Get(rollback).Status is RunStatus.Running; i++)
            foreach (var step in s.Active(rollback))
            {
                ran.Add(step);
                s.Succeed(rollback, step);
            }
        return ran;
    }

    private static bool LostTo(Attempt? attempt, Run rollback) =>
        attempt?.Status is Cancelled { Reason: var reason } && reason == $"cancelled: rollback run #{rollback.Number}";

    private static (string Step, int Current, int? Target)[] Steps(RollbackPlan plan) =>
        [.. plan.Steps.Select(p => (p.Step, p.Current, p.Target))];

    private static IReadOnlyList<string> Blocked(SchedulerScenario s) => s.D.GateService.ListBlocked(s.Pipeline.Id);

    private static void Block(SchedulerScenario s, params string[] steps)
    {
        foreach (var step in steps)
            if (s.D.GateService.Block(s.Pipeline.Id, step).TryPickProblems(out var problems))
                throw new InvalidOperationException(string.Join("; ", problems.Select(p => p.FormattedMessage)));
    }

    private static void Unblock(SchedulerScenario s, params string[] steps)
    {
        foreach (var step in steps)
            if (s.D.GateService.Unblock(s.Pipeline.Id, step).TryPickProblems(out var problems))
                throw new InvalidOperationException(string.Join("; ", problems.Select(p => p.FormattedMessage)));
    }

    [Test]
    public async Task ACutAtBeta_RevertsProdFirst_ThenBeta()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);

        var plan = Plan(s, a);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Cut.SystemName).IsEqualTo("beta");
        await Assert.That(plan.Build).IsEqualTo(a.Number);
        await Assert.That(Steps(plan)).IsEquivalentTo(new (string, int, int?)[] { ("summary", b.Number, a.Number), ("deploy-prod", b.Number, a.Number), ("deploy-beta", b.Number, a.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(plan.Reverts).IsEquivalentTo(new[] { b.Number });
    }

    // Owner decided 2027-01-02: without --build nothing is planned; the plan lists every build in the window on the
    // same version, one per commit, whatever its health.
    [Test]
    public async Task WithoutABuild_NothingIsPlanned_AndEveryBuildIsACandidate()
    {
        var s = Scenario();
        var a = Deployed(s);
        var failed = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.Succeed(failed, "checkout");
        s.Fail(failed, "build");

        var plan = Plan(s);

        await Assert.That(plan.Build).IsNull();
        await Assert.That(plan.Steps).IsEmpty();
        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Candidates.Select(c => c.Run)).IsEquivalentTo(new[] { failed.Number, a.Number }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // The skip rule: a step goes back only when the target is older than the newest build that started deploying there.
    [Test]
    public async Task AStepOnTheTargetOrOlder_StaysAsItIs()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        var c = Deployed(s, deployTo: "beta");

        var toB = Plan(s, b);
        var toA = Plan(s, a);

        await Assert.That(toB.Refusals).IsEmpty();
        await Assert.That(Steps(toB)).IsEquivalentTo(new (string, int, int?)[] { ("summary", c.Number, b.Number), ("deploy-beta", c.Number, b.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var prod = toB.Stages.Single(st => st.Stage.SystemName == "prod");
        await Assert.That(prod.Target).IsNull();
        await Assert.That(prod.Reason).IsEqualTo($"already on #{a.Number}, older than #{b.Number}");
        await Assert.That(toA.Stages.Single(st => st.Stage.SystemName == "prod").Reason).IsEqualTo($"already on #{a.Number}");
        await Assert.That(Steps(toA).Select(x => x.Step)).IsEquivalentTo(new[] { "summary", "deploy-beta" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task TheNewestBuild_PlansNothing_AndOnlyBlocks()
    {
        var s = Scenario();
        var a = Deployed(s);

        var plan = Plan(s, a);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Steps).IsEmpty();
        await Assert.That(plan.Stages.All(st => st.Target is null && st.Reason == (st.Current is null ? "nothing ran here yet" : $"already on #{a.Number}"))).IsTrue();
        await Assert.That(Execute(s, plan)).IsTypeOf<RollbackOutcome.NothingToDo>();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
    }

    // Owner decided 2027-01-02: a step that needs the target but never ran it is refused by name; no input is made up.
    [Test]
    public async Task AStepTheTargetNeverRan_IsRefused_ByName()
    {
        var s = Scenario();
        Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        Deployed(s);

        var plan = Plan(s, b);

        await Assert.That(plan.Refusals).IsEquivalentTo(new[] { $"'deploy-prod' can't go back to #{b.Number}: build #{b.Number} never ran it successfully" });
    }

    [Test]
    public async Task AnotherPipelineVersion_IsRefused()
    {
        var s = Scenario();
        var a = Deployed(s);
        var newer = s.AddVersion(Manifest(r => ManifestFixture.Step(r, "summary")["description"] = "changed"));
        TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, newer.Id));
        Deployed(s);

        var plan = Plan(s, a);

        await Assert.That(plan.Refusals.Any(r => r.Contains("a rollback only goes back within one pipeline version"))).IsTrue();
        await Assert.That(plan.Candidates.Select(c => c.Run)).DoesNotContain(a.Number);
    }

    // A declared secret is optional (unset = its variable is unset) and nothing records whether it was set when the
    // target ran, so an unset one is a warning naming the secret and its steps, not a refusal.
    [Test]
    public async Task AnUnsetSecret_IsAWarning_NotARefusal()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);

        var plan = Plan(s, "beta", a.Number, new HashSet<string> { "GITHUB_TOKEN" });

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Warnings).IsEquivalentTo(new[] { "secret SSH_PRIVATE_KEY is not set: 'deploy-beta', 'deploy-prod' roll back without it, as runs do while it is unset" });
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-beta").UnsetSecrets).IsEquivalentTo(new[] { "SSH_PRIVATE_KEY" });
        await Assert.That(plan.Steps.Single(p => p.Step == "summary").UnsetSecrets).IsNull();
    }

    [Test]
    public async Task AStepOfAnyKind_RerunsWithTheInputItsTargetRanItWith()
    {
        var s = Scenario(r => ManifestFixture.Step(r, "deploy-prod")["kind"] = "custom");
        var a = Deployed(s);
        Deployed(s);

        var plan = Plan(s, a);

        await Assert.That(plan.Refusals).IsEmpty();
        var summary = plan.Steps.Single(p => p.Step == "summary");
        await Assert.That(summary.Input).IsEqualTo(s.Latest(a, "summary")!.Input);
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-prod").Input).IsEqualTo(s.Latest(a, "deploy-prod")!.Input);
    }

    // Catches: a target whose run failed a later step used there anyway (no input to rerun it with).
    [Test]
    public async Task ATargetThatFailedAStep_IsRefusedForThatStep()
    {
        var s = Scenario();
        Deployed(s);
        var b = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(b);
        s.Succeed(b, "deploy-prod");
        s.Fail(b, "summary");
        Deployed(s);

        var plan = Plan(s, b);

        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-beta").Target).IsEqualTo(b.Number);
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-prod").Target).IsEqualTo(b.Number);
        await Assert.That(plan.Refusals).IsEquivalentTo(new[] { $"'summary' can't go back to #{b.Number}: build #{b.Number} never ran it successfully" });
    }

    [Test]
    public async Task ADeployThatDidNotApply_CantBeTheTarget()
    {
        var s = Scenario();
        Deployed(s);
        var b = s.Start(SchedulerScenario.Input("beta", publishCli: false));
        s.Succeed(b, "checkout");
        s.Succeed(b, "build");
        s.Succeed(b, "test");
        // The handler skipped after it started: nothing was deployed.
        var skipped = s.MarkInProgress(b, "deploy-beta");
        await Assert.That(s.D.AttemptService.MarkSkipped(skipped.Id, "nothing to deploy").Succeeded).IsTrue();
        Deployed(s);

        var plan = Plan(s, b);

        await Assert.That(plan.Refusals).Contains($"'deploy-beta' can't go back to #{b.Number}: build #{b.Number} never ran it successfully");
    }

    [Test]
    public async Task ADeployThatDidNotFinish_IsRedeployed_EvenOnItsTarget()
    {
        var s = Scenario();
        Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        var c = s.Start(SchedulerScenario.Input("beta", publishCli: false));
        s.Succeed(c, "checkout");
        s.Succeed(c, "build");
        s.Succeed(c, "test");
        s.Fail(c, "deploy-beta");

        var plan = Plan(s, b);

        // Beta may run part of #c: it goes back to #b, its last good build.
        var beta = plan.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((beta.Current, beta.Attempted, beta.Target)).IsEqualTo((b.Number, (int?)c.Number, (int?)b.Number));
        await Assert.That(plan.Reverts).IsEquivalentTo(new[] { c.Number });
        await Assert.That(plan.Stages.Single(st => st.Stage.SystemName == "prod").Target).IsNull();
        await Assert.That(plan.Refusals).IsEmpty();
    }

    // Case 9: a deploy killed halfway (a timeout, or `pl step cancel`) counts as what the step runs: it is redeployed.
    [Test]
    public async Task ADeployKilledHalfway_IsRedeployed()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        var c = s.Start(SchedulerScenario.Input("beta", publishCli: false));
        s.Succeed(c, "checkout");
        s.Succeed(c, "build");
        s.Succeed(c, "test");
        s.MarkInProgress(c, "deploy-beta");
        TestRunDomain.Pick(s.D.Cancellations.CancelStep(c.Id, "deploy-beta"));

        var plan = Plan(s, a);

        var beta = plan.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((beta.Current, beta.Attempted, beta.Target)).IsEqualTo((b.Number, (int?)c.Number, (int?)a.Number));
        var rollback = ((RollbackOutcome.Started)Execute(s, plan)).Run;
        await Assert.That(Finish(s, rollback)).IsEquivalentTo(new[] { "summary", "deploy-prod", "deploy-beta" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
    }

    // Prod was rolled back from #b to #a; a newer deploy then didn't finish there: going back to #a redeploys it.
    [Test]
    public async Task ADeployThatDidNotFinish_AfterARollback_IsRedeployed()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        var first = RollBack(s, a, "prod");
        Finish(s, first);
        Unblock(s, "deploy-prod");
        var c = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.SucceedThroughDeployBeta(c);
        s.Fail(c, "deploy-prod");

        var plan = Plan(s, a, "prod");

        var prod = plan.Steps.Single(p => p.Step == "deploy-prod");
        await Assert.That((prod.Current, prod.Attempted, prod.Target)).IsEqualTo((a.Number, (int?)c.Number, (int?)a.Number));
        await Assert.That(plan.Refusals).IsEmpty();
        // A newer build may be named too.
        var toB = Plan(s, b, "prod");
        await Assert.That(toB.Refusals).IsEmpty();
        await Assert.That(toB.Steps.Single(p => p.Step == "deploy-prod").Target).IsEqualTo(b.Number);
    }

    // Each step of a stage is judged on its own: a deploy that failed in #c goes back, and so does the step that succeeded there.
    [Test]
    public async Task AHalfDeployedStage_GoesBack_StepByStep()
    {
        var s = Scenario(r =>
        {
            var smoke = ManifestFixture.Step(r, "test").DeepClone().AsObject();
            smoke["name"] = "smoke-beta";
            r["stages"]![2]!["steps"]!.AsArray().Add(smoke);
        });
        Run Beta(bool deployFails)
        {
            var run = s.Start(SchedulerScenario.Input("beta", publishCli: false, sha: SchedulerScenario.OtherSha));
            s.Succeed(run, "checkout");
            s.Succeed(run, "build");
            s.Succeed(run, "test");
            s.Succeed(run, "smoke-beta");
            if (deployFails)
                s.Fail(run, "deploy-beta");
            else
            {
                s.Succeed(run, "deploy-beta");
                s.Succeed(run, "summary");
            }
            return s.Get(run);
        }
        Beta(false);
        var b = Beta(false);
        var c = Beta(true);

        var plan = Plan(s, b);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Stages.Single(st => st.Stage.SystemName == "beta").Target).IsEqualTo(b.Number);
        var deploy = plan.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((deploy.Current, deploy.Attempted, deploy.Target)).IsEqualTo((b.Number, (int?)c.Number, (int?)b.Number));
        await Assert.That(plan.Steps.Single(p => p.Step == "smoke-beta").Target).IsEqualTo(b.Number);
    }

    // Every stage is treated alike: a step of any kind whose newest attempt started and failed may have changed something.
    [Test]
    public async Task AnyStepThatDidNotFinish_IsRedeployed_LikeADeploy()
    {
        var s = Scenario();
        Deployed(s);
        var b = Deployed(s);
        var c = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(c);
        s.Succeed(c, "deploy-prod");
        s.Fail(c, "summary");

        var plan = Plan(s, b, "prod");

        await Assert.That(plan.Refusals).IsEmpty();
        var summary = plan.Steps.Single(p => p.Step == "summary");
        await Assert.That((summary.Current, summary.Attempted, summary.Target)).IsEqualTo((b.Number, (int?)c.Number, (int?)b.Number));
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-prod").Target).IsEqualTo(b.Number);
    }

    // Catches: a rerun of one step in an older run not counting as what the step runs now (it ran last).
    [Test]
    public async Task ARerunOfOneStepInAnOlderRun_IsWhatTheStepRunsNow()
    {
        var s = Scenario();
        var a = Deployed(s, deployTo: "beta");
        var b = Deployed(s, deployTo: "beta");
        Deployed(s, deployTo: "beta");
        TestRunDomain.Pick(s.D.Continuations.RerunStep(b.Id, "deploy-beta", continueAfter: false));
        s.Succeed(b, "deploy-beta");

        var toA = Plan(s, a);

        await Assert.That(toA.Refusals).IsEmpty();
        var beta = toA.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((beta.Current, beta.Attempted, beta.Target)).IsEqualTo((b.Number, (int?)null, (int?)a.Number));
        await Assert.That(Plan(s, b).Steps.Select(p => p.Step)).DoesNotContain("deploy-beta");
    }

    // Catches: a rerun that never started (cancelled while scheduled, or made obsolete) counted as what the step runs,
    // although it changed nothing (found testing on beta).
    [Test]
    public async Task ARerunThatNeverStarted_ChangesNothing()
    {
        var s = Scenario();
        Deployed(s, deployTo: "beta");
        var b = Deployed(s, deployTo: "beta");
        var c = Deployed(s, deployTo: "beta");
        TestRunDomain.Pick(s.D.Continuations.RerunStep(b.Id, "deploy-beta", continueAfter: false));
        var rerun = s.Latest(b, "deploy-beta")!;
        await Assert.That(s.D.AttemptService.Cancel(rerun.Id, "never ran").Succeeded).IsTrue();

        var beta = Plan(s, b).Steps.Single(p => p.Step == "deploy-beta");

        await Assert.That((beta.Current, beta.Attempted, beta.Target)).IsEqualTo((c.Number, (int?)null, (int?)b.Number));
    }

    // Catches: the candidate list listing several builds of one commit (owner decided 2026-12-16: one per commit, the newest).
    [Test]
    public async Task Candidates_AreOnePerCommit_TheNewest()
    {
        var s = Scenario();
        Run Beta(string sha)
        {
            var run = s.Start(SchedulerScenario.Input("beta", publishCli: false, sha: sha));
            s.SucceedThroughDeployBeta(run);
            s.Succeed(run, "summary");
            // A library deploy's input carries the source tree it deployed, with its commit.
            var deploy = s.Latest(run, "deploy-beta")!;
            var input = JsonNode.Parse(deploy.Input!)!.AsObject();
            input["source"] = new JsonObject { ["sha"] = sha };
            s.D.Attempts.Set(deploy with { Input = input.ToJsonString() });
            return s.Get(run);
        }
        Beta(SchedulerScenario.Sha);
        var b = Beta(SchedulerScenario.Sha);
        var c = Beta(SchedulerScenario.OtherSha);
        var d = Beta(SchedulerScenario.OtherSha);

        var plan = Plan(s);

        await Assert.That(plan.Candidates.Select(x => x.Run)).IsEquivalentTo(new[] { d.Number, b.Number },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(plan.Candidates.Select(x => x.Commit ?? "")).IsEquivalentTo(new[] { SchedulerScenario.OtherSha, SchedulerScenario.Sha },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        _ = c;
    }

    // Catches: a rollback run taken as a build, refused with a false reason instead of named as a rollback run.
    [Test]
    public async Task ARollbackRun_IsNoBuild()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        var rollback = RollBack(s, a);

        var result = s.D.Rollbacks.Plan(s.Pipeline.Id, "beta", rollback.Number, AllSecrets);

        await Assert.That(result.Succeeded).IsFalse();
        await Assert.That(result.Problems!.First().Message).Contains("is a rollback run, not a build");
    }

    [Test]
    [Arguments(null, "its recorded input is missing")]
    [Arguments("{\"image\":{\"repository\":\"r\",\"tag\":\"t\",\"digest\":\"sha256:1\",\"tar\":{\"run\":1}}}", "its image 'image' is a built image tarball, not a registry digest")]
    [Arguments("{\"image\":{\"repository\":\"r\",\"tag\":\"t\"}}", "its image 'image' has no digest")]
    [Arguments("{\"image\":{\"repo", "its recorded input is truncated or not JSON")]
    [Arguments("{\"image\":{\"repository\":\"r\",\"tag\":\"t\",\"digest\":\"sha256:1\"}}", null)]
    public async Task Reproducible_JudgesTheRecordedInput(string? input, string? why) =>
        await Assert.That(RollbackPlanner.Reproducible(input)).IsEqualTo(why);

    [Test]
    public async Task AnUnknownStage_IsABadRequest()
    {
        var s = Scenario();
        Deployed(s);

        var result = s.D.Rollbacks.Plan(s.Pipeline.Id, "staging", null, AllSecrets);

        await Assert.That(result.TryPickProblems(out var problems)).IsTrue();
        await Assert.That(problems!.Single().FormattedMessage).Contains("has no stage 'staging'");
    }

    [Test]
    public async Task Executing_BlocksTheCutStagesSteps_AndRerunsTheTarget_LastStageFirst()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        var plan = Plan(s, a);

        var started = (RollbackOutcome.Started)Execute(s, plan);
        var rollback = started.Run;

        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });
        await Assert.That(s.Latest(rollback, "summary")!.Input).IsEqualTo(s.Latest(a, "summary")!.Input);
        s.Succeed(rollback, "summary");
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "deploy-prod" });
        var prodAttempt = s.Latest(rollback, "deploy-prod")!;
        var targetInput = s.D.AttemptService.ListForStep(a.Id, "deploy-prod").Single().Input;
        await Assert.That(prodAttempt.Input).IsEqualTo(targetInput);

        s.Succeed(rollback, "deploy-prod");
        // The rollback run reruns the step its own rollback blocked.
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "deploy-beta" });
        s.Succeed(rollback, "deploy-beta");

        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(s.Get(rollback).HeldAt).IsNull();
        // Run history now reads each step as running build a (the rollback run's attempts count as a's).
        var after = Plan(s, b);
        await Assert.That(after.Stages.SelectMany(st => st.Steps).Select(p => (p.Step, p.Current)))
            .IsEquivalentTo(new[] { ("deploy-beta", a.Number), ("deploy-prod", a.Number), ("summary", a.Number) });
        // The reverted build can be named again; the steps stay blocked until unblocked.
        await Assert.That(after.Steps).IsEmpty();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
    }

    // Catches: a rollback blocking more or less than its cut stage's steps, and its own run held by step blocks.
    [Test]
    public async Task Executing_BlocksExactlyTheCutStagesSteps_AndTheRollbackRunIgnoresStepBlocks()
    {
        var s = Scenario(r => r["stages"]![1]!["systemName"] = "ci");
        var a = Deployed(s);
        Deployed(s);
        Block(s, "summary");
        var plan = Plan(s, a, "ci");
        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Cut.Steps).IsEquivalentTo(new[] { "build", "test" });

        var rollback = ((RollbackOutcome.Started)Execute(s, plan, "ci")).Run;

        // The cut stage's steps, added to what was blocked; nothing before or after the cut stage.
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "build", "summary", "test" });
        var ran = Finish(s, rollback);

        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(ran).IsEquivalentTo(plan.Steps.Select(p => p.Step), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(ran).Contains("summary");
        await Assert.That(ran).Contains("build");
    }

    // Catches: a normal run deploying into the cut stage a rollback blocked.
    [Test]
    public async Task ANormalRun_IsHeldAtTheCutStage_UntilItsStepsAreUnblocked()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        Finish(s, RollBack(s, a));

        var run = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.Succeed(run, "checkout");
        s.Succeed(run, "build");
        s.Succeed(run, "test");

        await Assert.That(s.Get(run).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Get(run).HeldAt).IsEqualTo("deploy-beta");
        await Assert.That(s.Latest(run, "deploy-beta")).IsNull();

        Unblock(s, "deploy-beta");

        await Assert.That(s.Get(run).HeldAt).IsNull();
        await Assert.That(s.Active(run)).IsEquivalentTo(new[] { "deploy-beta" });
    }

    // Catches: `pl step rerun` deploying into the stage a rollback blocked; a later stage is not blocked.
    [Test]
    public async Task AStepRerun_IntoTheCutStage_IsRefused_ALaterStageIsAllowed()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        Finish(s, RollBack(s, a));

        var intoBeta = s.D.Continuations.RerunStep(b.Id, "deploy-beta", continueAfter: true);
        var intoProd = s.D.Continuations.RerunStep(b.Id, "deploy-prod", continueAfter: false);

        await Assert.That(intoBeta.Succeeded).IsFalse();
        await Assert.That(intoBeta.Problems!.First().FormattedMessage).Contains("Step 'deploy-beta' is blocked");
        await Assert.That(s.D.AttemptService.ListForStep(b.Id, "deploy-beta")).Count().IsEqualTo(1);
        await Assert.That(intoProd.Succeeded).IsTrue();
        await Assert.That(s.D.AttemptService.ListForStep(b.Id, "deploy-prod")).Count().IsEqualTo(2);

        s.Succeed(b, "deploy-prod");
        Unblock(s, "deploy-beta");
        await Assert.That(s.D.Continuations.RerunStep(b.Id, "deploy-beta", continueAfter: false).Succeeded).IsTrue();
    }

    // Catches: a rollback run continued or rerun like a normal run (a rollback run is never resumed).
    [Test]
    public async Task ARunContinuedPastTheCutStage_AfterTheRollback_GoesOn_AndARollbackRunIsNotContinued()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        var inFlight = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(inFlight);
        s.MarkInProgress(inFlight, "deploy-prod");
        var rollback = RollBack(s, a);
        s.Succeed(inFlight, "deploy-prod");
        Finish(s, rollback);
        await Assert.That(s.Get(inFlight).Status).IsEqualTo(RunStatus.Cancelled);

        var continued = s.D.Continuations.ContinueRun(inFlight.Id, s.Get(inFlight).Input);

        // Only the cut stage's steps are blocked: the run goes on after it once the rollback is done.
        await Assert.That(continued.Succeeded).IsTrue();
        await Assert.That(s.Get(inFlight).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Active(inFlight)).IsEquivalentTo(new[] { "summary" });
        await Assert.That(s.D.Continuations.ContinueRun(rollback.Id, s.Get(rollback).Input).Succeeded).IsFalse();
        await Assert.That(s.D.Continuations.RerunStep(rollback.Id, "deploy-beta", continueAfter: false).Succeeded).IsFalse();
    }

    // Case 1: a normal deploy running in a rolled-back stage when the rollback starts finishes; its run ends Cancelled
    // and starts nothing more; the rollback waits for it, then redeploys that step.
    [Test]
    public async Task Case1_ARunningDeploy_Finishes_ItsRunIsCancelled_AndTheRollbackWaits_ThenRedeploysIt()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        var inFlight = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(inFlight);
        s.MarkInProgress(inFlight, "deploy-prod");
        var plan = Plan(s, a);
        await Assert.That(Steps(plan)).IsEquivalentTo(new (string, int, int?)[] { ("summary", b.Number, a.Number), ("deploy-prod", b.Number, a.Number), ("deploy-beta", inFlight.Number, a.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);

        var rollback = ((RollbackOutcome.Started)Execute(s, plan)).Run;

        await Assert.That(s.Get(inFlight).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(s.Latest(inFlight, "deploy-prod")!.Status is InProgress).IsTrue();
        await Assert.That(s.Active(rollback)).IsEmpty();
        s.D.Scheduler.AdvanceRollback(s.Pipeline.Id);
        await Assert.That(s.Active(rollback)).IsEmpty();

        s.Succeed(inFlight, "deploy-prod");

        await Assert.That(s.Get(inFlight).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(s.Latest(inFlight, "summary")).IsNull();
        await Assert.That(Finish(s, rollback)).IsEquivalentTo(new[] { "summary", "deploy-prod", "deploy-beta" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(s.Latest(rollback, "deploy-prod")!.Input).IsEqualTo(s.Latest(a, "deploy-prod")!.Input);
    }

    // Case 12: a long step holds the rollback; when it ends (here it times out) the rollback goes ahead.
    [Test]
    public async Task Case12_ALongStep_HoldsTheRollback_UntilItEnds()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        var inFlight = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(inFlight);
        s.MarkInProgress(inFlight, "deploy-prod");
        var rollback = RollBack(s, a);
        await Assert.That(s.Active(rollback)).IsEmpty();

        s.Fail(inFlight, "deploy-prod", "timed out", AttemptFailureKind.DeadlineExceeded);

        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });
        await Assert.That(s.Get(inFlight).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(Finish(s, rollback)).IsEquivalentTo(new[] { "summary", "deploy-prod", "deploy-beta" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // Case 2: normal deploys waiting in a rolled-back stage when the rollback starts are cancelled at once.
    [Test]
    public async Task Case2_WaitingDeploys_AreCancelledAtOnce()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        var waiting = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(waiting);
        await Assert.That(s.Latest(waiting, "deploy-prod")!.Status is Scheduled).IsTrue();

        var rollback = RollBack(s, a);

        await Assert.That(LostTo(s.Latest(waiting, "deploy-prod"), rollback)).IsTrue();
        await Assert.That(s.Get(waiting).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });
    }

    // Case 3: a normal run reaching the blocked stage while the rollback runs stops at the block (it is not cancelled).
    // Case 4: the block is lifted during the rollback: the released run is cancelled at the cut.
    [Test]
    public async Task Case3And4_ARunReachingTheBlock_StopsThere_AndIsCancelledAtTheCutWhenReleased()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s);
        var rollback = RollBack(s, a);
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });

        var run = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.Succeed(run, "checkout");
        s.Succeed(run, "build");
        s.Succeed(run, "test");

        await Assert.That(s.Get(run).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Get(run).HeldAt).IsEqualTo("deploy-beta");
        await Assert.That(s.Latest(run, "deploy-beta")).IsNull();

        Unblock(s, "deploy-beta");

        await Assert.That(LostTo(s.Latest(run, "deploy-beta"), rollback)).IsTrue();
        await Assert.That(s.Get(run).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(Finish(s, rollback)).IsEquivalentTo(new[] { "summary", "deploy-prod", "deploy-beta" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // Case 5: a step rerun of a normal run that lands during the rollback loses and ends Cancelled (not Superseded,
    // so `pl wait` does not follow it to the rollback run).
    [Test]
    public async Task Case5_AStepRerunDuringTheRollback_Loses_AndItsRunIsCancelled()
    {
        var s = Scenario();
        Deployed(s);
        var b = Deployed(s);
        var failed = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(failed);
        s.Succeed(failed, "deploy-prod");
        s.Fail(failed, "summary");
        var rollback = RollBack(s, b, "prod");
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });

        TestRunDomain.Pick(s.D.Continuations.RerunStep(failed.Id, "summary", continueAfter: true));

        await Assert.That(LostTo(s.Latest(failed, "summary"), rollback)).IsTrue();
        await Assert.That(s.Get(failed).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(s.Get(failed).SupersededBy).IsNull();
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });
    }

    // Case 6: while a rollback runs, any other rollback request gets 409 and changes nothing (no joining, no takeover).
    [Test]
    public async Task Case6_ASecondRollback_WhileOneRuns_IsAConflict_AndChangesNothing()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        Deployed(s);
        var running = RollBack(s, a, "prod");
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-prod" });

        var message = $"Rollback run #{running.Number} is running; wait for it (`pl wait rollback`) and plan again.";
        foreach (var (stage, build) in new[] { ("prod", a), ("beta", a), ("beta", b) })
        {
            var again = s.D.Rollbacks.Execute(s.Pipeline.Id, stage, build.Number, [], "tester", AllSecrets);
            await Assert.That(again.TryPickProblems(out var problems)).IsTrue();
            await Assert.That(problems!.Single()).IsTypeOf<ConflictProblem>();
            await Assert.That(problems!.Single().FormattedMessage).IsEqualTo(message);
        }
        await Assert.That(s.Get(running).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-prod" });

        Finish(s, running);
        await Assert.That(Execute(s, Plan(s, a))).IsTypeOf<RollbackOutcome.Started>();
    }

    // Case 7: a deploy between plan and execute changes what the rollback would do: 409, nothing rerun or blocked.
    // (A new deploy of a step the plan already redeploys leaves the plan as it was: no 409, the rollback waits and
    // redeploys it, case 1. So this one lands on a step the plan left alone.)
    [Test]
    public async Task Case7_ADeployBetweenPlanAndExecute_IsAConflict_ThatBlocksNothing()
    {
        var s = Scenario();
        var a = Deployed(s);
        Deployed(s, deployTo: "beta");
        var plan = Plan(s, a);
        await Assert.That(plan.Steps.Select(p => p.Step)).DoesNotContain("deploy-prod");

        Deployed(s);
        var stale = TryExecute(s, plan);

        await Assert.That(stale.TryPickProblems(out var problems)).IsTrue();
        await Assert.That(problems!.Single()).IsTypeOf<ConflictProblem>();
        await Assert.That(problems!.Single().FormattedMessage).Contains("plan again");
        await Assert.That(Blocked(s)).IsEmpty();
    }

    [Test]
    public async Task ARefusal_RerunsNothing_AndBlocksTheCutStagesSteps()
    {
        var s = Scenario();
        Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        Deployed(s);
        var plan = Plan(s, b);

        var refused = Execute(s, plan);

        await Assert.That(refused).IsTypeOf<RollbackOutcome.Refused>();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
        await Assert.That(s.D.RunService.ListByPipeline(s.Pipeline.Id).Any(r => r.Rollback is not null)).IsFalse();
    }

    // Case 8: a rollback step fails; running the same rollback again finishes it.
    [Test]
    public async Task Case8_AFailedStep_StopsTheRollback_AndTheSameRollbackAgainFinishesIt()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        var rollback = RollBack(s, a);
        s.Succeed(rollback, "summary");
        s.Succeed(rollback, "deploy-prod");
        s.Fail(rollback, "deploy-beta");

        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Failed);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });

        // Prod and summary already run #a, so only deploy-beta goes back.
        var again = Plan(s, a);
        await Assert.That(Steps(again)).IsEquivalentTo(new (string, int, int?)[] { ("deploy-beta", b.Number, a.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var next = ((RollbackOutcome.Started)Execute(s, again)).Run;

        await Assert.That(Finish(s, next)).IsEquivalentTo(new[] { "deploy-beta" });
        await Assert.That(s.Get(next).Status).IsEqualTo(RunStatus.Succeeded);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
        await Assert.That(Plan(s, a).Steps).IsEmpty();
    }

    // Catches: a rollback with a later cut lifting the earlier one's blocks, which let held runs deploy the stages in between.
    [Test]
    public async Task ALaterCut_AddsItsStagesSteps_AndLiftsNone()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        Deployed(s);
        Finish(s, RollBack(s, b));

        var fromProd = Execute(s, Plan(s, a, "prod"), "prod");

        await Assert.That(fromProd).IsTypeOf<RollbackOutcome.Started>();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta", "deploy-prod" });
        var held = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.Succeed(held, "checkout");
        s.Succeed(held, "build");
        s.Succeed(held, "test");
        await Assert.That(s.Get(held).HeldAt).IsEqualTo("deploy-beta");
    }

    [Test]
    public async Task ARefusedLaterCut_BlocksItsStagesSteps_AndKeepsTheEarlierOnes()
    {
        var s = Scenario();
        var a = Deployed(s, deployTo: "beta");
        var b = Deployed(s);
        Deployed(s);
        Finish(s, RollBack(s, b));

        // #a never ran prod.
        var refused = Execute(s, Plan(s, a, "prod"), "prod");

        await Assert.That(refused).IsTypeOf<RollbackOutcome.Refused>();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta", "deploy-prod" });
    }

    // Catches: a run held at the cut ending Superseded by the rollback run (newer, and it ran the held step) on unblock.
    [Test]
    public async Task ARunHeldBeforeARollback_GoesOnAfterUnblock()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        Deployed(s);
        Finish(s, RollBack(s, b));
        var held = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.Succeed(held, "checkout");
        s.Succeed(held, "build");
        s.Succeed(held, "test");
        var second = RollBack(s, a);
        // Held before the cut, it is not past it: the rollback leaves it alone.
        await Assert.That(s.Get(held).Status).IsEqualTo(RunStatus.Running);
        Finish(s, second);
        await Assert.That(s.Get(held).HeldAt).IsEqualTo("deploy-beta");

        Unblock(s, "deploy-beta");

        await Assert.That(s.Get(held).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Active(held)).IsEquivalentTo(new[] { "deploy-beta" });
    }

    private static SchedulerScenario WithOverrides(params string[] steps) =>
        Scenario(r => { foreach (var step in steps) ManifestFixture.Step(r, step)["rollback"] = true; });

    [Test]
    public async Task ThePlan_SaysWhichStepsOverride_AndWhichRerun()
    {
        var s = WithOverrides("summary");
        var a = Deployed(s);
        Deployed(s);

        var plan = Plan(s, a);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Steps.Select(p => (p.Step, p.Action))).IsEquivalentTo(new[]
        {
            ("summary", RollbackActions.Override), ("deploy-prod", RollbackActions.Rerun), ("deploy-beta", RollbackActions.Rerun),
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(plan.Steps.Where(p => !p.Override).All(p => p.Context is null)).IsTrue();
    }

    // Catches: an override step in a stage that stays as it is shown as a rerun.
    [Test]
    public async Task AnOverride_IsShownAsOne_InAStageThatStaysAsItIs()
    {
        var s = WithOverrides("deploy-prod");
        var a = Deployed(s);
        Deployed(s, deployTo: "beta");

        var plan = Plan(s, a);

        var prod = plan.Stages.SelectMany(st => st.Steps).Single(p => p.Step == "deploy-prod");
        await Assert.That(prod.Target).IsNull();
        await Assert.That(prod.Action).IsEqualTo(RollbackActions.Override);
    }

    [Test]
    public async Task AnOverride_RunsTheRollbackMode_WithTheRecordedInputAndBothOutputs()
    {
        var s = WithOverrides("summary", "deploy-prod");
        var a = Deployed(s);
        var b = Deployed(s);
        var rollback = RollBack(s, a);

        var attempt = s.Latest(rollback, "summary")!;
        // The attempt keeps the recorded input; only what the Job gets carries $rollback.
        await Assert.That(attempt.Input).IsEqualTo(s.Latest(a, "summary")!.Input);
        var launch = TestRunDomain.Pick(s.D.Launches.Get(attempt.Id));
        await Assert.That(launch.RollbackAction).IsTrue();
        var delivered = JsonNode.Parse(launch.InputJson)!.AsObject();
        var context = delivered[AttemptLaunchService.RollbackKey]!;
        await Assert.That(context["target"]!["run"]!.GetValue<int>()).IsEqualTo(a.Number);
        await Assert.That(context["target"]!["version"]!.GetValue<string>()).IsEqualTo(a.VersionStamp);
        // summary has no output model: both outputs are null.
        await Assert.That(context["target"]!["output"]).IsNull();
        await Assert.That(context["current"]!["run"]!.GetValue<int>()).IsEqualTo(b.Number);
        delivered.Remove(AttemptLaunchService.RollbackKey);
        await Assert.That(JsonNode.DeepEquals(delivered, JsonNode.Parse(TestRunDomain.Pick(s.D.Launches.Get(s.Latest(a, "summary")!.Id)).InputJson))).IsTrue();

        s.Succeed(rollback, "summary");
        var prod = TestRunDomain.Pick(s.D.Launches.Get(s.Latest(rollback, "deploy-prod")!.Id));
        await Assert.That(prod.RollbackAction).IsTrue();
        // A deploy's outputs come from its deployment records: the target's and the environment's current one.
        var prodContext = JsonNode.Parse(prod.InputJson)![AttemptLaunchService.RollbackKey]!;
        await Assert.That(JsonNode.DeepEquals(prodContext["target"]!["output"], JsonNode.Parse(s.D.AttemptService.ListForStep(a.Id, "deploy-prod").Single().Output!.Json))).IsTrue();
        await Assert.That(JsonNode.DeepEquals(prodContext["current"]!["output"], JsonNode.Parse(s.D.AttemptService.ListForStep(b.Id, "deploy-prod").Single().Output!.Json))).IsTrue();
        await Assert.That(prodContext["current"]!["version"]!.GetValue<string>()).IsEqualTo(b.VersionStamp);
        s.Succeed(rollback, "deploy-prod");
        // deploy-beta has no override: a plain rerun.
        var beta = TestRunDomain.Pick(s.D.Launches.Get(s.Latest(rollback, "deploy-beta")!.Id));
        await Assert.That(beta.RollbackAction).IsFalse();
        await Assert.That(JsonNode.Parse(beta.InputJson)!.AsObject().ContainsKey(AttemptLaunchService.RollbackKey)).IsFalse();
        s.Succeed(rollback, "deploy-beta");

        // A step rolled back by its own action counts like a rerun: it now runs the target's build.
        await Assert.That(Plan(s, b).Stages.SelectMany(st => st.Steps).Single(p => p.Step == "deploy-prod").Current).IsEqualTo(a.Number);
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
    }

    [Test]
    public async Task AFailingOverride_StopsTheRollback_AndTheCutStaysBlocked()
    {
        var s = WithOverrides("summary");
        var a = Deployed(s);
        Deployed(s);
        var rollback = RollBack(s, a);

        s.Fail(rollback, "summary", "this release cannot be undone");

        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Failed);
        await Assert.That(s.Latest(rollback, "deploy-prod")).IsNull();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
    }

    [Test]
    public async Task AnOverride_MayTakeAnImageTarball_ARerunMayNot()
    {
        const string tarball = """{"image":{"repository":"r","tag":"t","digest":"sha256:x","tar":{"run":1,"step":"b","attempt":1,"path":"i.tar","sha256":"y"}}}""";
        await Assert.That(RollbackPlanner.Reproducible(tarball)).IsNotNull();
        await Assert.That(RollbackPlanner.Readable(tarball)).IsNull();
        await Assert.That(RollbackPlanner.Readable("{\"truncated")).IsNotNull();
    }

    [Test]
    public async Task ATargetThatCantBeRedeployed_IsRefused_ByStep()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        Deployed(s, deployTo: "beta");
        // b's beta deploy ran with a built image tarball: it can't be redeployed.
        const string tarball = """{"image":{"repository":"r","tag":"t","digest":"sha256:1","tar":{"run":1}}}""";
        var attempt = s.D.AttemptService.ListForStep(b.Id, "deploy-beta").Single();
        s.D.Attempts.Set(attempt with { Input = tarball });

        var plan = Plan(s, b);

        await Assert.That(plan.Refusals).IsEquivalentTo(new[] { $"'deploy-beta' can't go back to #{b.Number}: its image 'image' is a built image tarball, not a registry digest" });
        await Assert.That(Plan(s, a).Refusals).IsEmpty();
    }

    [Test]
    public async Task ACut_MayBeAtTheFirstStage_LikeAnyOther()
    {
        // Owner decided 2026-12-16: any stage can be the cut; whether it deploys doesn't matter.
        var s = Scenario(r => r["stages"]![0]!["systemName"] = "source");
        var a = Deployed(s);
        var b = Deployed(s);

        var plan = Plan(s, a, "source");

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Cut.SystemName).IsEqualTo("source");
        await Assert.That(plan.Steps.Select(p => p.Step)).Contains("checkout");
        await Assert.That(plan.Steps.Last().Step).IsEqualTo("checkout");
        await Assert.That(plan.Steps.All(p => p.Target == a.Number && p.Current == b.Number)).IsTrue();
    }
}
