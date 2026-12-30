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

    internal static RollbackOutcome Execute(SchedulerScenario s, RollbackPlan plan, string stage = "beta") =>
        TestRunDomain.Pick(s.D.Rollbacks.Execute(s.Pipeline.Id, stage, plan.Build,
            [.. plan.Steps.Select(p => new ExpectedStep(p.Step, p.Current, p.Target!.Value))], "tester", AllSecrets));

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

        var plan = Plan(s);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Cut.SystemName).IsEqualTo("beta");
        await Assert.That(Steps(plan)).IsEquivalentTo(new (string, int, int?)[] { ("summary", b.Number, a.Number), ("deploy-prod", b.Number, a.Number), ("deploy-beta", b.Number, a.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(plan.Reverts).IsEquivalentTo(new[] { b.Number });
        await Assert.That(plan.Candidates.Select(c => c.Run)).IsEquivalentTo(new[] { a.Number });
    }

    [Test]
    public async Task ASupersededBuild_IsATargetForTheStagesItReached()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        var c = Deployed(s);

        var plan = Plan(s);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(Steps(plan)).IsEquivalentTo(new (string, int, int?)[] { ("summary", c.Number, a.Number), ("deploy-prod", c.Number, a.Number), ("deploy-beta", c.Number, b.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task AStageAlreadyOnTheTarget_StaysAsItIs()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s, deployTo: "beta");

        var plan = Plan(s);

        await Assert.That(Steps(plan)).IsEquivalentTo(new (string, int, int?)[] { ("summary", b.Number, a.Number), ("deploy-beta", b.Number, a.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var prod = plan.Stages.Single(st => st.Stage.SystemName == "prod");
        await Assert.That(prod.Target).IsNull();
        await Assert.That(prod.Reason).IsEqualTo($"already on #{a.Number}");
    }

    [Test]
    public async Task ABuild_IsUsedForEveryStage_AndMustHaveReachedThem()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        var c = Deployed(s);

        var toA = Plan(s, build: a.Number);
        var toB = Plan(s, build: b.Number);

        await Assert.That(toA.Refusals).IsEmpty();
        await Assert.That(Steps(toA)).IsEquivalentTo(new (string, int, int?)[] { ("summary", c.Number, a.Number), ("deploy-prod", c.Number, a.Number), ("deploy-beta", c.Number, a.Number) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(toB.Refusals).Contains($"build #{b.Number} was never healthy in stage 'prod'");
    }

    [Test]
    public async Task NoOlderBuild_IsRefused()
    {
        var s = Scenario();
        var a = Deployed(s);

        var plan = Plan(s);

        await Assert.That(plan.Refusals).Contains($"stage 'beta' has no healthy build older than #{a.Number}");
    }

    [Test]
    public async Task AnotherPipelineVersion_IsRefused()
    {
        var s = Scenario();
        Deployed(s);
        var newer = s.AddVersion(Manifest(r => ManifestFixture.Step(r, "summary")["description"] = "changed"));
        TestRunDomain.Pick(s.D.Switches.Switch(s.Pipeline.Id, newer.Id));
        Deployed(s);

        var plan = Plan(s);

        await Assert.That(plan.Refusals.Any(r => r.Contains("a rollback only goes back within one pipeline version"))).IsTrue();
    }

    // A declared secret is optional (unset = its variable is unset) and nothing records whether it was set when the
    // target ran, so an unset one is a warning naming the secret and its steps, not a refusal.
    [Test]
    public async Task AnUnsetSecret_IsAWarning_NotARefusal()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);

        var plan = Plan(s, secrets: new HashSet<string> { "GITHUB_TOKEN" });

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

        var plan = Plan(s);

        await Assert.That(plan.Refusals).IsEmpty();
        var summary = plan.Steps.Single(p => p.Step == "summary");
        await Assert.That(summary.Input).IsEqualTo(s.Latest(a, "summary")!.Input);
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-prod").Input).IsEqualTo(s.Latest(a, "deploy-prod")!.Input);
    }

    [Test]
    public async Task ABuild_IsHealthyInAStage_WhateverHappenedLaterInItsRun()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(b);
        s.Succeed(b, "deploy-prod");
        s.Fail(b, "summary");
        Deployed(s);

        var plan = Plan(s);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-beta").Target).IsEqualTo(b.Number);
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-prod").Target).IsEqualTo(b.Number);
        // Its summary failed, so summary goes back further.
        await Assert.That(plan.Steps.Single(p => p.Step == "summary").Target).IsEqualTo(a.Number);
    }

    [Test]
    public async Task ADeployThatDidNotApply_IsNoTarget()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = s.Start(SchedulerScenario.Input("beta", publishCli: false));
        s.Succeed(b, "checkout");
        s.Succeed(b, "build");
        s.Succeed(b, "test");
        // The handler skipped after it started: nothing was deployed.
        var skipped = s.MarkInProgress(b, "deploy-beta");
        await Assert.That(s.D.AttemptService.MarkSkipped(skipped.Id, "nothing to deploy").Succeeded).IsTrue();
        Deployed(s);

        var plan = Plan(s);

        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-beta").Target).IsEqualTo(a.Number);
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

        var plan = Plan(s);

        // Beta may run part of #c: it goes back to its last good build, #b.
        var beta = plan.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((beta.Current, beta.Attempted, beta.Target)).IsEqualTo((b.Number, (int?)c.Number, (int?)b.Number));
        await Assert.That(plan.Reverts).IsEquivalentTo(new[] { c.Number });
        await Assert.That(plan.Stages.Single(st => st.Stage.SystemName == "prod").Target).IsNull();
        await Assert.That(plan.Refusals).IsEmpty();
    }

    // Catches: a rollback moving a stage forward. Prod was rolled back from #b to #a; a newer deploy then didn't finish;
    // the next rollback took #b (healthy, older than the attempt) instead of what prod last ran successfully, #a.
    [Test]
    public async Task ARollback_NeverMovesAStageForward_AfterADeployThatDidNotFinish()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        var first = ((RollbackOutcome.Started)Execute(s, Plan(s, "prod"), "prod")).Run;
        s.Succeed(first, "summary");
        s.Succeed(first, "deploy-prod");
        Unblock(s, "deploy-prod");
        var c = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.SucceedThroughDeployBeta(c);
        s.Fail(c, "deploy-prod");

        var plan = Plan(s, "prod");

        var prod = plan.Steps.Single(p => p.Step == "deploy-prod");
        await Assert.That((prod.Current, prod.Attempted, prod.Target)).IsEqualTo((a.Number, (int?)c.Number, (int?)a.Number));
        await Assert.That(plan.Steps.Any(p => p.Target == b.Number)).IsFalse();
        await Assert.That(plan.Refusals).IsEmpty();

        // --build may still pick a newer healthy build.
        var toB = Plan(s, "prod", build: b.Number);
        await Assert.That(toB.Refusals).IsEmpty();
        await Assert.That(toB.Steps.Single(p => p.Step == "deploy-prod").Target).IsEqualTo(b.Number);
    }

    // Catches: a stage whose deploy failed in #c while its other step succeeded there going "back" to #c, the build that
    // just failed (the newest last success of any of its steps), instead of the stage's last healthy build.
    [Test]
    public async Task AHalfDeployedStage_GoesBackToItsLastHealthyBuild_NotTheOneThatFailed()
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

        var plan = Plan(s);

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Stages.Single(st => st.Stage.SystemName == "beta").Target).IsEqualTo(b.Number);
        var deploy = plan.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((deploy.Current, deploy.Attempted, deploy.Target)).IsEqualTo((b.Number, (int?)c.Number, (int?)b.Number));
        await Assert.That(plan.Steps.Single(p => p.Step == "smoke-beta").Target).IsEqualTo(b.Number);
    }

    // Catches: only deploy steps counting as unsettled. Every stage is treated alike: a step of any kind whose newest
    // attempt started and failed may have changed something, so its stage reruns even when it shows the target.
    [Test]
    public async Task AnyStepThatDidNotFinish_IsUnsettled_LikeADeploy()
    {
        var s = Scenario();
        Deployed(s);
        var b = Deployed(s);
        var c = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(c);
        s.Succeed(c, "deploy-prod");
        s.Fail(c, "summary");

        var plan = Plan(s, "prod");

        await Assert.That(plan.Refusals).IsEmpty();
        var summary = plan.Steps.Single(p => p.Step == "summary");
        await Assert.That((summary.Current, summary.Attempted, summary.Target)).IsEqualTo((b.Number, (int?)c.Number, (int?)b.Number));
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-prod").Target).IsEqualTo(b.Number);
    }

    // Catches: a rerun of one step in an older run not counting as what the stage runs now (it ran last).
    [Test]
    public async Task ARerunOfOneStepInAnOlderRun_IsWhatTheStageRunsNow()
    {
        var s = Scenario();
        var a = Deployed(s, deployTo: "beta");
        var b = Deployed(s, deployTo: "beta");
        Deployed(s, deployTo: "beta");
        TestRunDomain.Pick(s.D.Continuations.RerunStep(b.Id, "deploy-beta", continueAfter: false));
        s.Succeed(b, "deploy-beta");

        var plan = Plan(s);

        await Assert.That(plan.Refusals).IsEmpty();
        var beta = plan.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((beta.Current, beta.Attempted, beta.Target)).IsEqualTo((b.Number, (int?)null, (int?)a.Number));
    }

    // Catches: a build whose latest rerun of a step failed still counted healthy there (owner decided 2026-12-16: it is
    // unhealthy until a rerun succeeds), and that failed rerun not making the stage unsettled.
    [Test]
    public async Task AFailedRerun_MakesItsBuildUnhealthyInThatStage()
    {
        var s = Scenario();
        Deployed(s, deployTo: "beta");
        var b = Deployed(s, deployTo: "beta");
        var c = Deployed(s, deployTo: "beta");
        TestRunDomain.Pick(s.D.Continuations.RerunStep(b.Id, "deploy-beta", continueAfter: false));
        s.Fail(b, "deploy-beta");

        var plan = Plan(s);
        var beta = plan.Steps.Single(p => p.Step == "deploy-beta");
        await Assert.That((beta.Current, beta.Attempted, beta.Target)).IsEqualTo((c.Number, (int?)b.Number, (int?)c.Number));
        await Assert.That(plan.Candidates.Select(x => x.Run)).DoesNotContain(b.Number);
        await Assert.That(Plan(s, build: b.Number).Refusals).Contains($"build #{b.Number} was never healthy in stage 'beta'");
    }

    // Catches: a rerun that never started (cancelled while scheduled, or made obsolete) taking its build off the targets,
    // although it changed nothing (found testing on beta).
    [Test]
    public async Task ARerunThatNeverStarted_LeavesItsBuildHealthy()
    {
        var s = Scenario();
        var a = Deployed(s, deployTo: "beta");
        var b = Deployed(s, deployTo: "beta");
        Deployed(s, deployTo: "beta");
        TestRunDomain.Pick(s.D.Continuations.RerunStep(b.Id, "deploy-beta", continueAfter: false));
        var rerun = s.Latest(b, "deploy-beta")!;
        await Assert.That(s.D.AttemptService.Cancel(rerun.Id, "never ran").Succeeded).IsTrue();

        var plan = Plan(s);

        await Assert.That(plan.Candidates.Select(x => x.Run)).IsEquivalentTo(new[] { b.Number, a.Number },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(plan.Steps.Single(p => p.Step == "deploy-beta").Target).IsEqualTo(b.Number);
    }

    // Catches: the picker listing several builds of one commit (owner decided 2026-12-16: one per commit, the newest).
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
        Beta(SchedulerScenario.OtherSha);

        var plan = Plan(s);

        await Assert.That(plan.Candidates.Select(x => x.Run)).IsEquivalentTo(new[] { c.Number, b.Number },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(plan.Candidates.Select(x => x.Commit ?? "")).IsEquivalentTo(new[] { SchedulerScenario.OtherSha, SchedulerScenario.Sha },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    // Catches: a rollback run taken as a build, refused with a false reason instead of named as a rollback run.
    [Test]
    public async Task ARollbackRun_IsNoBuild()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        var rollback = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;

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
    public async Task Executing_BlocksTheCutStagesSteps_AndRerunsTheTargets_LastStageFirst()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        var plan = Plan(s);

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
        var after = Plan(s);
        await Assert.That(after.Stages.SelectMany(st => st.Steps).Select(p => (p.Step, p.Current)))
            .IsEquivalentTo(new[] { ("deploy-beta", a.Number), ("deploy-prod", a.Number), ("summary", a.Number) });
        // The reverted build stays a valid target; the steps stay blocked until unblocked.
        await Assert.That(TestRunDomain.Pick(s.D.Rollbacks.Plan(s.Pipeline.Id, "beta", b.Number, AllSecrets)).Build).IsEqualTo(b.Number);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
    }

    // Catches: a rollback blocking more or less than its cut stage's steps, and its own run held by step blocks.
    [Test]
    public async Task Executing_BlocksExactlyTheCutStagesSteps_AndTheRollbackRunIgnoresStepBlocks()
    {
        var s = Scenario(r => r["stages"]![1]!["systemName"] = "ci");
        Deployed(s);
        Deployed(s);
        Block(s, "summary");
        var plan = Plan(s, "ci");
        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Cut.Steps).IsEquivalentTo(new[] { "build", "test" });

        var rollback = ((RollbackOutcome.Started)Execute(s, plan, "ci")).Run;

        // The cut stage's steps, added to what was blocked; nothing before or after the cut stage.
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "build", "summary", "test" });
        var ran = new List<string>();
        for (var i = 0; i < 20 && s.Get(rollback).Status is RunStatus.Running; i++)
            foreach (var step in s.Active(rollback))
            {
                ran.Add(step);
                s.Succeed(rollback, step);
            }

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
        Deployed(s);
        Deployed(s);
        var rollback = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(rollback, "summary");
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "deploy-beta");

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
        Deployed(s);
        var b = Deployed(s);
        var rollback = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(rollback, "summary");
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "deploy-beta");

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

    // Catches: a rollback run continued or rerun like a normal run (only `pl rollback --continue` resumes it).
    [Test]
    public async Task ARunContinuedPastTheCutStage_GoesOn_AndARollbackRunIsNotContinuedThatWay()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        var inFlight = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(inFlight);
        s.MarkInProgress(inFlight, "deploy-prod");
        var rollback = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(rollback, "deploy-prod");
        s.Succeed(rollback, "deploy-beta");
        var prodAttempts = s.D.AttemptService.ListForStep(inFlight.Id, "deploy-prod").Count;

        var continued = s.D.Continuations.ContinueRun(inFlight.Id, s.Get(inFlight).Input);

        // Only the cut stage's steps are blocked: deploy-prod, after it, goes on.
        await Assert.That(continued.Succeeded).IsTrue();
        await Assert.That(s.D.AttemptService.ListForStep(inFlight.Id, "deploy-prod")).Count().IsEqualTo(prodAttempts + 1);
        await Assert.That(s.Get(inFlight).HeldAt).IsNull();
        await Assert.That(s.D.Continuations.ContinueRun(rollback.Id, s.Get(rollback).Input).Succeeded).IsFalse();
        await Assert.That(s.D.Continuations.RerunStep(rollback.Id, "deploy-beta", continueAfter: false).Succeeded).IsFalse();
    }

    [Test]
    public async Task ARollback_CancelsRunsPastTheCut_AndIsNotSuperseded()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        var inFlight = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(inFlight);
        s.MarkInProgress(inFlight, "deploy-prod");
        var plan = Plan(s);

        var rollback = ((RollbackOutcome.Started)Execute(s, plan)).Run;

        // Beta goes from the in-flight build back to #2. Prod's last good build is #2, but the in-flight deploy may have
        // changed it, so it is deployed again; summary already ran #2 and stays.
        await Assert.That(Steps(plan)).IsEquivalentTo(new (string, int, int?)[] { ("deploy-prod", inFlight.Number - 1, inFlight.Number - 1), ("deploy-beta", inFlight.Number, inFlight.Number - 1) }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(s.Get(inFlight).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(s.Latest(inFlight, "deploy-prod")!.Status is Cancelled).IsTrue();
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "deploy-prod" });
    }

    [Test]
    public async Task AFailedStep_StopsTheRollback_TheStepsStayBlocked_AndContinueResumesFromIt_BlockingThemAgain()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        var rollback = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(rollback, "summary");
        s.Succeed(rollback, "deploy-prod");
        s.Fail(rollback, "deploy-beta");

        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Failed);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
        Unblock(s, "deploy-beta");

        TestRunDomain.Pick(s.D.Rollbacks.Continue(s.Pipeline.Id, "tester"));

        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "deploy-beta" });
        await Assert.That(s.All(rollback, "deploy-prod").Count).IsEqualTo(1);
    }

    [Test]
    public async Task ARefusal_BlocksTheCutStagesSteps_AndAChangedDeployment_IsAConflict_ThatBlocksNothing()
    {
        var s = Scenario();
        var a = Deployed(s);
        var plan = Plan(s);

        var refused = Execute(s, plan);

        await Assert.That(refused).IsTypeOf<RollbackOutcome.Refused>();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });

        Unblock(s, "deploy-beta");
        Deployed(s);
        var stale = s.D.Rollbacks.Execute(s.Pipeline.Id, "beta", null, [new ExpectedStep("deploy-beta", 99, a.Number)], "tester", AllSecrets);
        await Assert.That(stale.TryPickProblems(out var problems)).IsTrue();
        await Assert.That(problems!.Single().FormattedMessage).Contains("plan again");
        await Assert.That(Blocked(s)).IsEmpty();
    }

    [Test]
    public async Task ASecondRollback_JoinsTheRunningOne_AndAnEarlierCutTakesOverALaterOne()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        var prodOnly = ((RollbackOutcome.Started)Execute(s, Plan(s, "prod"), "prod")).Run;
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-prod" });

        var again = Execute(s, Plan(s, "prod"), "prod");
        await Assert.That(again).IsTypeOf<RollbackOutcome.Joined>();

        var fromBeta = Execute(s, Plan(s), "beta");
        await Assert.That(fromBeta).IsTypeOf<RollbackOutcome.Started>();
        await Assert.That(s.Get(prodOnly).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta", "deploy-prod" });
    }

    // Catches: a refused plan reported as joining the running rollback (exit 0, its --build silently dropped).
    [Test]
    public async Task ARefusedPlan_DoesNotJoinTheRunningRollback()
    {
        var s = Scenario();
        Deployed(s);
        var betaOnly = Deployed(s, deployTo: "beta");
        Deployed(s);
        var running = ((RollbackOutcome.Started)Execute(s, Plan(s, "prod"), "prod")).Run;

        var refused = s.D.Rollbacks.Execute(s.Pipeline.Id, "prod", betaOnly.Number, [], "tester", AllSecrets);

        await Assert.That(TestRunDomain.Pick(refused)).IsTypeOf<RollbackOutcome.Refused>();
        await Assert.That(s.Get(running).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-prod" });
    }

    // Catches: a joined request whose --build differs from the running rollback's targets dropped silently (exit 0, joined).
    [Test]
    public async Task AJoinWithADifferentBuild_IsAConflict_AndChangesNothing()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s);
        Deployed(s);
        var running = ((RollbackOutcome.Started)Execute(s, Plan(s, "prod"), "prod")).Run;

        var other = s.D.Rollbacks.Execute(s.Pipeline.Id, "prod", a.Number, [.. Plan(s, "prod", a.Number).Steps.Select(p => new ExpectedStep(p.Step, p.Current, p.Target!.Value))], "tester", AllSecrets);

        await Assert.That(other.TryPickProblems(out var problems)).IsTrue();
        await Assert.That(problems!.Single()).IsTypeOf<ConflictProblem>();
        await Assert.That(problems!.Single().FormattedMessage).IsEqualTo(
            $"Rollback run #{running.Number} (until prod) is running and goes to summary #{b.Number}, deploy-prod #{b.Number}; your plan differs (summary #{a.Number}, deploy-prod #{a.Number}). Wait for it (`pl wait rollback`) and plan again.");
        await Assert.That(s.Get(running).Status).IsEqualTo(RunStatus.Running);
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-prod" });
    }

    // Catches: a later request joining once the running rollback had already reverted its cut stage: that rollback's
    // attempt counts as the target build there, so the request goes one build further back, and joining dropped it.
    // A repeat of the running rollback itself still agrees with it (a stage already on the target is left unchanged).
    [Test]
    public async Task ALaterCutAlreadyReverted_IsAConflict_ARepeatStillJoins()
    {
        var s = Scenario();
        Deployed(s);
        var b = Deployed(s);
        Deployed(s);
        var running = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        await Assert.That(Execute(s, Plan(s))).IsTypeOf<RollbackOutcome.Joined>();
        await Assert.That(Execute(s, Plan(s, "prod"), "prod")).IsTypeOf<RollbackOutcome.Joined>();
        s.Succeed(running, "summary");
        s.Succeed(running, "deploy-prod");

        await Assert.That(Execute(s, Plan(s))).IsTypeOf<RollbackOutcome.Joined>();
        var later = s.D.Rollbacks.Execute(s.Pipeline.Id, "prod", null, [.. Plan(s, "prod").Steps.Select(p => new ExpectedStep(p.Step, p.Current, p.Target!.Value))], "tester", AllSecrets);
        await Assert.That(later.TryPickProblems(out var problems)).IsTrue();
        await Assert.That(problems!.Single()).IsTypeOf<ConflictProblem>();
        await Assert.That(problems!.Single().FormattedMessage).StartsWith($"Rollback run #{running.Number} (until beta) is running and goes to summary #{b.Number}, deploy-prod #{b.Number}, deploy-beta #{b.Number}; your plan differs");
        await Assert.That(s.Active(running)).IsEquivalentTo(new[] { "deploy-beta" });
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta" });
    }

    // Catches: a normal run whose attempt lost a step to the rollback run's ending Superseded by the rollback run, so
    // `pl wait` followed it there and reported the rollback's result as the run's.
    [Test]
    public async Task ARunThatLosesAStepToTheRollbackRun_IsCancelled_NotSuperseded()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        var failed = s.Start(SchedulerScenario.Input("prod", publishCli: false));
        s.SucceedThroughDeployBeta(failed);
        s.Succeed(failed, "deploy-prod");
        s.Fail(failed, "summary");
        var rollback = ((RollbackOutcome.Started)Execute(s, Plan(s, "prod"), "prod")).Run;
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });

        // The rerun's attempt and the rollback run's both wait to run summary: the rollback wins.
        TestRunDomain.Pick(s.D.Continuations.RerunStep(failed.Id, "summary", continueAfter: true));

        var lost = s.Latest(failed, "summary")!;
        await Assert.That(lost.Status is Cancelled { Reason: var reason } && reason == $"cancelled: rollback run #{rollback.Number}").IsTrue();
        await Assert.That(s.Get(failed).Status).IsEqualTo(RunStatus.Cancelled);
        await Assert.That(s.Get(failed).SupersededBy).IsNull();
        await Assert.That(s.Active(rollback)).IsEquivalentTo(new[] { "summary" });
    }

    // Catches: a rollback with a later cut lifting the earlier one's blocks, which let held runs deploy the stages in between.
    [Test]
    public async Task ALaterCut_AddsItsStagesSteps_AndLiftsNone()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        Deployed(s);
        var fromBeta = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(fromBeta, "summary");
        s.Succeed(fromBeta, "deploy-prod");
        s.Succeed(fromBeta, "deploy-beta");

        var fromProd = Execute(s, Plan(s, "prod"), "prod");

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
        Deployed(s);
        Deployed(s);
        var fromBeta = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(fromBeta, "summary");
        s.Succeed(fromBeta, "deploy-prod");
        s.Succeed(fromBeta, "deploy-beta");

        // Prod now runs the first build: nothing older to go back to.
        var refused = TestRunDomain.Pick(s.D.Rollbacks.Execute(s.Pipeline.Id, "prod", null, [], "tester", AllSecrets));

        await Assert.That(refused).IsTypeOf<RollbackOutcome.Refused>();
        await Assert.That(Blocked(s)).IsEquivalentTo(new[] { "deploy-beta", "deploy-prod" });
    }

    // Catches: a run held at the cut ending Superseded by the rollback run (newer, and it ran the held step) on unblock.
    [Test]
    public async Task ARunHeldBeforeARollback_GoesOnAfterUnblock()
    {
        var s = Scenario();
        Deployed(s);
        Deployed(s);
        Deployed(s);
        var first = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(first, "summary");
        s.Succeed(first, "deploy-prod");
        s.Succeed(first, "deploy-beta");
        var held = s.Start(SchedulerScenario.Input("prod", publishCli: false, sha: SchedulerScenario.OtherSha));
        s.Succeed(held, "checkout");
        s.Succeed(held, "build");
        s.Succeed(held, "test");
        var second = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;
        s.Succeed(second, "summary");
        s.Succeed(second, "deploy-prod");
        s.Succeed(second, "deploy-beta");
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
        Deployed(s);
        Deployed(s);

        var plan = Plan(s);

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
        Deployed(s);
        Deployed(s, deployTo: "beta");

        var plan = Plan(s);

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
        var started = (RollbackOutcome.Started)Execute(s, Plan(s));
        var rollback = started.Run;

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
        await Assert.That(Plan(s).Stages.SelectMany(st => st.Steps).Single(p => p.Step == "deploy-prod").Current).IsEqualTo(a.Number);
        await Assert.That(s.Get(rollback).Status).IsEqualTo(RunStatus.Succeeded);
    }

    [Test]
    public async Task AFailingOverride_StopsTheRollback_AndTheCutStaysBlocked()
    {
        var s = WithOverrides("summary");
        Deployed(s);
        Deployed(s);
        var rollback = ((RollbackOutcome.Started)Execute(s, Plan(s))).Run;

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
    public async Task ADefaultTargetThatCantBeRedeployed_Refuses_AndNamesTheBuildsToPickWithBuild()
    {
        var s = Scenario();
        var a = Deployed(s);
        var b = Deployed(s, deployTo: "beta");
        var c = Deployed(s, deployTo: "beta");
        // b's beta deploy ran with a built image tarball: it can't be redeployed.
        const string tarball = """{"image":{"repository":"r","tag":"t","digest":"sha256:1","tar":{"run":1}}}""";
        var attempt = s.D.AttemptService.ListForStep(b.Id, "deploy-beta").Single();
        s.D.Attempts.Set(attempt with { Input = tarball });

        var plan = Plan(s);

        await Assert.That(plan.Stages.Single(st => st.Stage.SystemName == "beta").Target).IsEqualTo(b.Number);
        await Assert.That(plan.Refusals).Contains($"pick another build with --build <run>; stage 'beta' could also go back to #{a.Number}");
        await Assert.That(Plan(s, build: a.Number).Refusals).IsEmpty();
        _ = c;
    }

    [Test]
    public async Task ACut_MayBeAtTheFirstStage_LikeAnyOther()
    {
        // Owner decided 2026-12-16: any stage can be the cut; whether it deploys doesn't matter.
        var s = Scenario(r => r["stages"]![0]!["systemName"] = "source");
        var a = Deployed(s);
        var b = Deployed(s);

        var plan = Plan(s, stage: "source");

        await Assert.That(plan.Refusals).IsEmpty();
        await Assert.That(plan.Cut.SystemName).IsEqualTo("source");
        await Assert.That(plan.Steps.Select(p => p.Step)).Contains("checkout");
        await Assert.That(plan.Steps.Last().Step).IsEqualTo("checkout");
        await Assert.That(plan.Steps.All(p => p.Target == a.Number && p.Current == b.Number)).IsTrue();
    }
}
