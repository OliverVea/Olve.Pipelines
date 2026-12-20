using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Configuration;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Sync;
using Olve.Pipelines.Pipelines.Sync.ConfigSource;
using Olve.Pipelines.Pipelines.Triggers;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.UnitTests.Harness;
using Olve.Pipelines.UnitTests.Scheduling;
using Olve.Results.TUnit;
using Olve.Utilities.Ids;
using static Olve.Pipelines.UnitTests.Scheduling.SchedulerScenario;
using Contract = Olve.Pipelines.Api;

namespace Olve.Pipelines.UnitTests;

/// <summary>Disabling and enabling a pipeline, handler by handler, over the real services and the scheduler.</summary>
public class PipelineAvailabilityApiTests
{
    private const string Reason = "Parked while it isn't being developed";

    private static HttpContextAccessor As(string user) => new()
    {
        HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("preferred_username", user)], "test")) },
    };

    private static Task<Contract.PipelinesDisableResponse> Disable(SchedulerScenario s, string? reason = Reason, DateTimeOffset? enableAt = null,
        string user = "oliver", Guid? pipelineId = null) =>
        new DisablePipelineHandler(s.D.PipelineService, s.D.AvailabilityService, new FakeDurability(), As(user), NullLogger<DisablePipelineHandler>.Instance)
            .HandleAsync(new Contract.PipelinesDisableRequest(pipelineId ?? s.Pipeline.Id.Value.Value,
                new Contract.DisablePipeline { Reason = reason!, EnableAt = enableAt }), default);

    private static Task<Contract.PipelinesEnableResponse> Enable(SchedulerScenario s, string user = "oliver") =>
        new EnablePipelineHandler(s.D.PipelineService, s.D.AvailabilityService, null!, new FakeDurability(), As(user), NullLogger<EnablePipelineHandler>.Instance)
            .HandleAsync(new Contract.PipelinesEnableRequest(s.Pipeline.Id.Value.Value, new Contract.EnablePipeline()), default);

    private static async Task<Contract.PipelineHealth> Health(SchedulerScenario s) =>
        ((Contract.PipelinesHealthResponse.Ok)await new GetPipelineHealthHandler(s.D.PipelineService, s.D.Health)
            .HandleAsync(new Contract.PipelinesHealthRequest(s.Pipeline.Id.Value.Value), default)).Body;

    private static async Task<IReadOnlyList<Contract.PipelineAvailabilityEvent>> History(SchedulerScenario s) =>
        ((Contract.PipelinesAvailabilityResponse.Ok)await new GetPipelineAvailabilityHandler(s.D.PipelineService, s.D.AvailabilityService)
            .HandleAsync(new Contract.PipelinesAvailabilityRequest(s.Pipeline.Id.Value.Value, new Olve.Utilities.Paginations.OffsetPagination(0, 100)), default)).Body.Items;

    private static (string Change, string By, int? SkippedCount) Row(Contract.PipelineAvailabilityEvent e) => e switch
    {
        Contract.PipelineAvailabilityEnabled x => ("enabled", x.By, x.SkippedCount),
        Contract.PipelineAvailabilityDisabled x => ("disabled", x.By, null),
        _ => throw new InvalidOperationException(e.GetType().Name),
    };

    private static string Message(Contract.PipelinesDisableResponse response) => response switch
    {
        Contract.PipelinesDisableResponse.BadRequest b => $"400 {b.Body.Detail}",
        Contract.PipelinesDisableResponse.NotFound n => $"404 {n.Body.Detail}",
        _ => response.GetType().Name,
    };

    [Test]
    public async Task Disabling_ShowsInHealth_AsDisabled_WithTheReasonWhoWhenAndEnableAt()
    {
        var s = new SchedulerScenario();
        var enableAt = s.Clock.GetUtcNow().AddDays(30);

        var disabled = await Disable(s, "  " + Reason + " ", enableAt);

        var body = ((Contract.PipelinesDisableResponse.Ok)disabled).Body;
        await Assert.That(body.Reason).IsEqualTo(Reason);
        await Assert.That(body.By).IsEqualTo("oliver");
        await Assert.That(body.EnableAt).IsEqualTo(enableAt);
        var health = await Health(s);
        await Assert.That(health.Status).IsEqualTo(Contract.PipelineStatus.Disabled);
        await Assert.That(health.Disabled!.Reason).IsEqualTo(Reason);
        await Assert.That(health.Disabled.At).IsEqualTo(body.At);
    }

    // Catches: a disabled pipeline whose last run failed, or whose run still finishes, reading Unhealthy or Running in
    // health (and to whatever alerts on it).
    [Test]
    public async Task Disabled_WinsOverAFailedAndARunningRun()
    {
        var s = new SchedulerScenario();
        var failed = s.Start(Input());
        s.Fail(failed, "checkout");
        s.Start(Input(sha: OtherSha));

        await Disable(s);

        await Assert.That((await Health(s)).Status).IsEqualTo(Contract.PipelineStatus.Disabled);
        await Assert.That((await Health(s)).RunningRuns).IsEqualTo(1);
    }

    [Test]
    [Arguments(null, 0, "400 A reason is required.")]
    [Arguments("   ", 0, "400 A reason is required.")]
    [Arguments(Reason, -1, "400 The enable-at time 1970-01-01 00:00:00Z is not in the future.")]
    public async Task Disabling_IsRefused_WithoutAReasonOrWithAPastEnableAt(string? reason, int enableInDays, string expected)
    {
        var s = new SchedulerScenario();
        DateTimeOffset? enableAt = enableInDays == 0 ? null : DateTimeOffset.UnixEpoch;

        var response = await Disable(s, reason, enableAt);

        await Assert.That(Message(response)).IsEqualTo(expected);
        await Assert.That((await Health(s)).Disabled).IsNull();
        await Assert.That(await History(s)).IsEmpty();
    }

    [Test]
    public async Task Disabling_AnUnknownPipeline_IsNotFound()
    {
        var s = new SchedulerScenario();
        var unknown = Guid.NewGuid();

        await Assert.That(Message(await Disable(s, pipelineId: unknown))).IsEqualTo($"404 Pipeline '{unknown}' not found.");
    }

    // Catches: a parked pipeline deploying because someone triggered, reran or continued it.
    [Test]
    public async Task WhileDisabled_ManualStartsRerunsAndContinuesAreRefused_WithTheReason()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input());
        s.Fail(run, "checkout");
        await Disable(s);
        const string refused = "Pipeline 'olve-pipelines' is disabled: " + Reason;

        await s.D.Starts.Start(s.Pipeline.Id, Input(), new RunTrigger(RunTriggerKind.Manual)).Problems.IsSingle<ConflictProblem>(refused);
        await s.D.Starts.RerunRun(run.Id).Problems.IsSingle<ConflictProblem>(refused);
        await s.D.Continuations.RerunStep(run.Id, "checkout", continueAfter: true).Problems.IsSingle<ConflictProblem>(refused);
        await s.D.Continuations.ContinueRun(run.Id, Input()).Problems.IsSingle<ConflictProblem>(refused);
        await Assert.That(s.D.RunService.ListByPipeline(s.Pipeline.Id)).Count().IsEqualTo(1);
    }

    [Test]
    public async Task ARunInProgress_Finishes_WhileDisabled()
    {
        var s = new SchedulerScenario();
        var run = s.Start(Input(deployTo: "beta"));
        await Disable(s);

        s.SucceedThroughDeployBeta(run);

        await Assert.That(s.Latest(run, "deploy-beta")!.Status).IsTypeOf<AttemptStatus.Succeeded>();
    }

    [Test]
    public async Task Enabling_StartsRunsAgain_AndTheHistoryNamesWhoDidWhatAndWhatWasSkipped()
    {
        var s = new SchedulerScenario();
        await Disable(s, user: "oliver");
        s.D.AvailabilityService.RecordSkip(s.Pipeline.Id, SkippedTriggerKinds.Push, "push", Sha);

        await Assert.That(await Enable(s, "claude-agent")).IsTypeOf<Contract.PipelinesEnableResponse.Ok>();
        await Enable(s, "someone-else"); // already enabled: nothing is recorded

        await Assert.That(s.D.Starts.Start(s.Pipeline.Id, Input(), new RunTrigger(RunTriggerKind.Manual))).Succeeded();
        var history = await History(s);
        await Assert.That(history.Select(Row)).IsEquivalentTo([("enabled", "claude-agent", (int?)1), ("disabled", "oliver", (int?)null)]);
        await Assert.That(((Contract.PipelineAvailabilityDisabled)history[1]).Reason).IsEqualTo(Reason);
        await Assert.That((await Health(s)).Disabled).IsNull();
    }

    [Test]
    public async Task DisablingAgain_ReplacesTheReasonAndEnableAt_AndKeepsWhatWasSkipped()
    {
        var s = new SchedulerScenario();
        await Disable(s, enableAt: s.Clock.GetUtcNow().AddDays(1));
        s.D.AvailabilityService.RecordSkip(s.Pipeline.Id, SkippedTriggerKinds.Poll, "release", "v2");

        await Disable(s, "Router upgrade");

        var disabled = (await Health(s)).Disabled!;
        await Assert.That(disabled.Reason).IsEqualTo("Router upgrade");
        await Assert.That(disabled.EnableAt).IsNull();
        await Assert.That(disabled.SkippedCount).IsEqualTo(1);
        await Assert.That(disabled.Skipped.Single().Kind).IsEqualTo(Contract.SkippedTriggerKind.Poll);
        await Assert.That(await History(s)).Count().IsEqualTo(2);
    }

    // Catches: a pipeline staying disabled past its enable-at time because the timer was late, or enabling itself
    // without an audit entry.
    [Test]
    public async Task AtItsEnableAtTime_ItIsEnabled_AndTheTimerRecordsIt()
    {
        var s = new SchedulerScenario();
        var enableAt = s.Clock.GetUtcNow().AddDays(30);
        await Disable(s, enableAt: enableAt);
        await Assert.That(s.D.AvailabilityService.EnableDue()).IsEmpty();

        s.Clock.Advance(TimeSpan.FromDays(31));

        await Assert.That((await Health(s)).Status).IsNotEqualTo(Contract.PipelineStatus.Disabled);
        await Assert.That(s.D.Starts.Start(s.Pipeline.Id, Input(), new RunTrigger(RunTriggerKind.Manual))).Succeeded();
        await Assert.That(s.D.AvailabilityService.EnableDue()).IsEquivalentTo([s.Pipeline.Id]);
        await Assert.That(s.D.AvailabilityService.EnableDue()).IsEmpty();
        var enabled = (Contract.PipelineAvailabilityEnabled)(await History(s))[0];
        await Assert.That(enabled.By).IsEqualTo(PipelineAvailabilityService.EnableAtActor);
        await Assert.That(enabled.At).IsEqualTo(enableAt);
    }

    // Catches: a disable after the enable-at time passed, before the timer ran, losing the automatic enable from the
    // history and carrying the old disable's skips over.
    [Test]
    public async Task DisablingAfterTheEnableAtTime_RecordsTheAutomaticEnableFirst()
    {
        var s = new SchedulerScenario();
        await Disable(s, enableAt: s.Clock.GetUtcNow().AddDays(1));
        s.D.AvailabilityService.RecordSkip(s.Pipeline.Id, SkippedTriggerKinds.Push, "push", Sha);
        s.Clock.Advance(TimeSpan.FromDays(2));

        await Disable(s, "Router upgrade");

        await Assert.That((await History(s)).Select(e => (Row(e).Change, Row(e).By)))
            .IsEquivalentTo([("disabled", "oliver"), ("enabled", PipelineAvailabilityService.EnableAtActor), ("disabled", "oliver")]);
        await Assert.That((await Health(s)).Disabled!.SkippedCount).IsEqualTo(0);
    }

    // Catches: a run start queued during a switch starting after the pipeline was disabled.
    [Test]
    public async Task ARunStartQueuedDuringASwitch_IsDropped_AndRecordedAsSkipped()
    {
        var s = new SchedulerScenario();
        var old = s.Start(Input());
        var checkout = s.MarkInProgress(old, "checkout");
        var v2 = s.AddVersion();
        TestRunDomain.Pick(s.D.ActivationService.BeginSwitch(s.Pipeline.Id, v2.Id));
        await Assert.That(s.StartOutcome(Input(sha: OtherSha))).IsTypeOf<RunStartOutcome.Queued>();
        await Disable(s);

        await Assert.That(s.D.AttemptService.MarkFailed(checkout.Id, "pod lost")).Succeeded();
        s.D.Switches.TryCompleteDrain(s.Pipeline.Id);

        await Assert.That(s.D.RunService.ListByPipeline(s.Pipeline.Id)).Count().IsEqualTo(1);
        await Assert.That(s.D.PendingStarts.TryGet(s.Pipeline.Id, out _)).IsFalse();
        await Assert.That((await Health(s)).Disabled!.Skipped.Single().Kind).IsEqualTo(Contract.SkippedTriggerKind.Queued);
    }

    // ---- the push trigger, over the full service container ----

    private sealed class Reconciled : IConfigReconciler
    {
        public Task<Result<ReconcileReport>> ReconcileAsync(PipelineConfigBinding binding, string commitSha, CancellationToken ct) =>
            Task.FromResult<Result<ReconcileReport>>(new ReconcileReport(
                new PipelineVersion(Id.New<PipelineVersion>(), binding.PipelineId, 1, "sha256:x", commitSha, "k",
                    new Dictionary<string, int>(), new Dictionary<string, int>(), DateTimeOffset.UnixEpoch), Created: false, [], [], []));
    }

    private sealed class RecordedPushes : IPushTriggerHandler
    {
        public List<string> Fired { get; } = [];

        public Task<Result> FireAsync(PipelineConfigBinding binding, string headSha, CancellationToken ct, RunOrigin? origin = null)
        {
            Fired.Add(headSha);
            return Task.FromResult(Result.Success());
        }
    }

    private sealed record Bound(ServiceProvider Provider, Pipeline Pipeline, FakeConfigSource Source, RecordedPushes Pushes) : IAsyncDisposable
    {
        public T Get<T>() where T : notnull => Provider.GetRequiredService<T>();

        public Task<Contract.PipelinesEnableResponse> Enable(bool push) =>
            new EnablePipelineHandler(Get<PipelineService>(), Get<PipelineAvailabilityService>(), Get<PushTriggerService>(), new FakeDurability(),
                    As("oliver"), NullLogger<EnablePipelineHandler>.Instance)
                .HandleAsync(new Contract.PipelinesEnableRequest(Pipeline.Id.Value.Value, new Contract.EnablePipeline { Push = push }), default);

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private static Bound Bind(bool onPush)
    {
        var source = new FakeConfigSource { BranchHeadSha = "head-1" };
        var pushes = new RecordedPushes();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new ManualClock());
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddPipelineServices();
        services.AddSingleton<IConfigSource>(source);
        services.AddSingleton<IConfigReconciler>(new Reconciled());
        services.AddSingleton<IPushTriggerHandler>(pushes);
        var provider = services.BuildServiceProvider();
        var pipeline = TestRunDomain.Pick(provider.GetRequiredService<PipelineService>().Create("widgets"));
        TestRunDomain.Pick(provider.GetRequiredService<PipelineConfigBindingService>().Create(pipeline.Id, "acme/widgets", "main", ".pipelines", null));
        var manifest = Mutated(r => { if (!onPush) r["triggers"]!.AsArray().RemoveAt(0); });
        var version = TestRunDomain.Pick(provider.GetRequiredService<PipelineVersionService>().Add(
            pipeline.Id, manifest, "sha256:x", null, new Dictionary<string, int>(), new Dictionary<string, int>()));
        TestRunDomain.Pick(provider.GetRequiredService<SwitchService>().Switch(pipeline.Id, version.Id));
        TestRunDomain.Pick(provider.GetRequiredService<PipelineAvailabilityService>().Disable(pipeline.Id, Reason, null, "oliver"));
        return new Bound(provider, pipeline, source, pushes);
    }

    // Catches: `enable --push` with nothing to push enabling the pipeline anyway, or answering success for a run that never starts.
    [Test]
    public async Task EnablingWithPush_WithoutAnOnPush_IsAConflict_AndChangesNothing()
    {
        await using var b = Bind(onPush: false);

        var response = await b.Enable(push: true);

        await Assert.That(((Contract.PipelinesEnableResponse.Conflict)response).Body.Detail).IsEqualTo("Pipeline 'widgets' declares no push trigger (onPush).");
        await Assert.That(b.Get<PipelineAvailabilityService>().Current(b.Pipeline.Id)).IsNotNull();
    }

    [Test]
    public async Task EnablingWithPush_FiresThePushTriggerForTheBranchHead()
    {
        await using var b = Bind(onPush: true);

        await Assert.That(await b.Enable(push: true)).IsTypeOf<Contract.PipelinesEnableResponse.Ok>();
        await b.Get<PushTriggerService>().PushHeadAsync(b.Pipeline.Id, CancellationToken.None);

        await Assert.That(b.Get<PipelineAvailabilityService>().Current(b.Pipeline.Id)).IsNull();
        await Assert.That(b.Pushes.Fired).Contains("head-1");
        await Assert.That(TestRunDomain.Pick(b.Get<PipelineConfigBindingService>().GetByPipelineId(b.Pipeline.Id)).LastPushSha).IsEqualTo("head-1");
    }
}
