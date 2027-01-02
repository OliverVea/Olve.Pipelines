using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Configuration;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Kubernetes;
using Olve.Pipelines.Kubernetes.Harness;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Failures;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Shared.Storage;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Pipelines.UnitTests.Scheduling;
using Olve.Results;
using Olve.Results.TUnit;
using Olve.Utilities.Ids;
using static Olve.Pipelines.Pipelines.Runs.AttemptStatus;

namespace Olve.Pipelines.UnitTests;

public class KubernetesJobExecutorTests
{
    private static readonly HarnessContainerState InitOk = HarnessPodStates.InitOk;
    private static readonly HarnessPodState Running = HarnessPodStates.Running;
    private static readonly HarnessPodState Exited0 = HarnessPodStates.Exited0;

    private sealed class FakeApplicationLifetime : IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => _stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => _stopping.Cancel();
    }

    private sealed record Harness(
        KubernetesJobExecutor Executor,
        FakeKubernetes K8s,
        FakeStorage Storage,
        SchedulerScenario Scenario,
        Run Run,
        JobWatcherRegistry Registry,
        FakeApplicationLifetime Lifetime,
        HarnessJobFactory Factory,
        HarnessJobControl Control,
        FakeDurability Durability)
    {
        public Attempt Hello => Scenario.Latest(Scenario.Get(Run), "hello")!;
        public AttemptService Attempts => Scenario.D.AttemptService;
    }

    private static Harness Build(string input = """{"sha":"abcdef1","mode":"normal"}""", TimeProvider? time = null, string? manifest = null)
    {
        // A deleted Job is gone at the next poll (a cancelled attempt's watcher waits for that).
        var k8s = new FakeKubernetes { PollsUntilGone = 0 };
        var storage = new FakeStorage();
        var durability = new FakeDurability();
        var scenario = new SchedulerScenario(manifest ?? TestFixtureManifest.Text);
        var run = scenario.Start(input);

        var registry = new JobWatcherRegistry(NullLogger<JobWatcherRegistry>.Instance);
        var lifetime = new FakeApplicationLifetime();
        var presigner = new S3UrlPresigner(
            new PresignOptions(new Uri("http://garage.test:3900"), "bucket", "us-east-1", TimeSpan.FromHours(1)),
            new StubS3CredentialsProvider(), TimeProvider.System);
        var factory = new HarnessJobFactory(presigner, new HarnessOptions());
        var control = new HarnessJobControl(k8s, k8s, new KubernetesOptions("runners"),
            time ?? TimeProvider.System, new PodChangeSignals(time ?? TimeProvider.System), NullLogger<HarnessJobControl>.Instance)
        { FatalWaitingGrace = TimeSpan.Zero };

        KubernetesJobExecutor? executor = null;
        var services = new ServiceCollection();
        services.AddSingleton(scenario.D.AttemptService);
        services.AddTransient<IJobExecutor>(_ => executor!);
        var sp = services.BuildServiceProvider();

        executor = new KubernetesJobExecutor(
            sp.GetRequiredService<IServiceScopeFactory>(), registry, lifetime, control, factory, storage,
            scenario.D.AttemptService, scenario.D.Launches,
            new CallbackInputUrls(new CallbackKeyStore(new MemorySnapshotStore(), NullLogger<CallbackKeyStore>.Instance), new WebhookOptions(null)),
            durability,
            NullLogger<KubernetesJobExecutor>.Instance)
        {
            SubmissionRetryDelay = TimeSpan.Zero,
            PollInterval = TimeSpan.Zero,
        };

        return new Harness(executor, k8s, storage, scenario, run, registry, lifetime, factory, control, durability);
    }

    private static Task RunWatcher(Harness h, Id<Attempt> id)
    {
        h.Executor.EnsureRunning(id);
        return h.Registry.WhenStopped(id).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Test]
    public async Task FreshSubmit_UploadsInput_CreatesSecretThenJob_CollectsAndSucceeds()
    {
        var h = Build();
        h.K8s.States.Add(Running);
        h.K8s.States.Add(Exited0);
        h.K8s.Logs["step"] = "hi\n---OLVE-RESULT-BEGIN---\n{\"status\":\"succeeded\",\"output\":{}}\n---OLVE-RESULT-END---\n";
        h.Storage.Collection = new(new HarnessResultContents(new HarnessEnvelope.Succeeded("""{"message":"m"}"""), "{}", []), []);
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        var after = h.Scenario.D.Get(attempt.Id);
        await Assert.That(after.Status).IsTypeOf<Succeeded>();
        await Assert.That(after.Output!.Json).IsEqualTo("""{"message":"m"}""");
        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(1);
        await Assert.That(h.K8s.UpsertedSecrets).IsEquivalentTo(new[] { HarnessStorageKeys.UrlSecretName(attempt.Id) });
        await Assert.That(h.K8s.DeletedSecrets).IsEquivalentTo(new[] { HarnessStorageKeys.UrlSecretName(attempt.Id) });
        await Assert.That(h.Storage.Objects[HarnessStorageKeys.AttemptInputKey(attempt)]).IsEqualTo(attempt.Input!);
        await Assert.That(h.Storage.Objects[StorageLayout.AttemptLogKey(attempt)]).StartsWith("hi\n");
        await Assert.That(h.Storage.Deleted).Contains(HarnessStorageKeys.AttemptResultArchiveKey(attempt));
    }

    [Test]
    public async Task FreshSubmit_JobIsTheHarnessSpecOfTheAttempt()
    {
        var h = Build();
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        var job = h.K8s.LastJob!;
        await Assert.That(job.Metadata.Name).IsEqualTo(attempt.KubernetesJobName);
        var step = job.Spec.Template.Spec.Containers.Single();
        await Assert.That(step.Image).IsEqualTo("alpine:3.22");
        await Assert.That(step.Command!.TakeLast(2)).IsEquivalentTo(new[] { "run", "hello" });
        await Assert.That(job.Spec.ActiveDeadlineSeconds).IsEqualTo(300 + new HarnessOptions().StartupGraceSeconds);
        await Assert.That(h.K8s.LastSecretData![HarnessJobBuilder.StepUrlKey])
            .Contains(StorageLayout.VersionBinaryKey(attempt.PipelineId, h.Scenario.Version.Number));
    }

    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>The fixture with <c>hello</c> running in the image its input names (the pipeline input, shaped like a pushed image).</summary>
    private static string ImageFromManifest()
    {
        var root = JsonNode.Parse(TestFixtureManifest.Text)!.AsObject();
        foreach (var view in (string[])["input", "output"])
        {
            var schema = root["models"]!["TestInput"]![view]!.AsObject();
            foreach (var field in (string[])["repository", "tag", "digest"])
            {
                schema["properties"]![field] = new JsonObject { ["type"] = "string" };
                schema["required"]!.AsArray().Add(field);
            }
        }
        var hello = ManifestFixture.Step(root, "hello");
        hello.Remove("image");
        hello["imageFrom"] = "request";
        return root.ToJsonString();
    }

    private static string ImageInput(string tag, string digest) =>
        $$"""{"sha":"abcdef1","mode":"normal","repository":"registry.ovea.pro/olve-trains-build","tag":"{{tag}}","digest":"{{digest}}"}""";

    // Catches: the Job running the manifest's image instead of the input's, the image recorded after the save the Job waits for, or the API not serving it.
    [Test]
    public async Task AStepWithImageFrom_RunsInTheImageItsInputNames_PinnedByDigest_AndRecordsIt()
    {
        var h = Build(ImageInput("src-1a2b", Digest), manifest: ImageFromManifest());
        string? recordedWhenCreated = null;
        var savesWhenCreated = -1;
        h.K8s.OnCreateJob = () => (recordedWhenCreated, savesWhenCreated) = (h.Hello.Image, h.Durability.Saves);

        await RunWatcher(h, h.Hello.Id);

        var expected = $"registry.ovea.pro/olve-trains-build:src-1a2b@{Digest}";
        await Assert.That(h.K8s.LastJob!.Spec.Template.Spec.Containers.Single().Image).IsEqualTo(expected);
        await Assert.That(recordedWhenCreated).IsEqualTo(expected);
        await Assert.That(savesWhenCreated).IsGreaterThan(0);
        await Assert.That(RunViews.ToApi(h.Hello).Image).IsEqualTo(expected);
    }

    [Test]
    public async Task AStepWithAFixedImage_RecordsItAsWritten()
    {
        var h = Build();

        await RunWatcher(h, h.Hello.Id);

        await Assert.That(h.Hello.Image).IsEqualTo("alpine:3.22");
    }

    [Test]
    public async Task AnImageInputWithoutADigest_FailsTheAttemptAtLaunch_WithoutAJob()
    {
        var h = Build(ImageInput("src-1a2b", "latest"), manifest: ImageFromManifest());

        await RunWatcher(h, h.Hello.Id);

        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
        await Assert.That(h.Hello.Status is Failed { Reason: var reason, Kind: AttemptFailureKind.LaunchFailed } ? reason : "")
            .IsEqualTo("cannot launch: input 'request' of step 'hello' has no sha256 digest");
    }

    [Test]
    public async Task FinishedPod_RecordsTheStepsLinks()
    {
        var h = Build();
        h.K8s.States.Add(Exited0);
        IReadOnlyList<AttemptLink> links = [new("https://app.example.com", "App")];
        h.Storage.Collection = new(new HarnessResultContents(new HarnessEnvelope.Succeeded("null") { Links = links }, "{}", []), []);

        await RunWatcher(h, h.Hello.Id);

        var after = h.Scenario.D.Get(h.Hello.Id);
        await Assert.That(after.Status).IsTypeOf<Succeeded>();
        await Assert.That(after.Links).IsEquivalentTo(links);
    }

    // Catches: the handler's links replacing the waiting link the attempt already showed.
    [Test]
    public async Task FinishedPod_KeepsTheWaitingLinksFirst_AndAddsTheStepsNewOnes()
    {
        var h = Build();
        AttemptLink review = new("https://vr.example/reviews/7", "Review");
        await Assert.That(h.Scenario.D.AttemptService.Update(h.Hello.Id, a => a with { Links = [review] })).Succeeded();
        h.K8s.States.Add(Exited0);
        IReadOnlyList<AttemptLink> handler = [new("https://vr.example/reviews/7", "Same review"), new("https://app.example.com", "App")];
        h.Storage.Collection = new(new HarnessResultContents(new HarnessEnvelope.Succeeded("null") { Links = handler }, "{}", []), []);

        await RunWatcher(h, h.Hello.Id);

        await Assert.That(h.Scenario.D.Get(h.Hello.Id).Links).IsEquivalentTo([review, new AttemptLink("https://app.example.com", "App")]);
    }

    /// <summary>The fixture with <c>hello</c> waiting for a callback after its preflight.</summary>
    private static string PreflightManifest()
    {
        var root = JsonNode.Parse(TestFixtureManifest.Text)!.AsObject();
        root["models"]!["Go"] = new JsonObject
        {
            ["output"] = new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject { ["ok"] = new JsonObject { ["type"] = "boolean" } },
                ["required"] = new JsonArray("ok"),
                ["additionalProperties"] = false,
            },
        };
        var hello = ManifestFixture.Step(root, "hello");
        hello["externalInputs"] = new JsonObject
        {
            ["go"] = new JsonObject { ["model"] = "Go", ["title"] = "Go?", ["from"] = new JsonArray(new JsonObject { ["kind"] = "callback" }) },
        };
        hello["preflight"] = true;
        return root.ToJsonString();
    }

    private const string PreflightLog =
        "submitted\n---OLVE-RESULT-BEGIN---\n{\"status\":\"succeeded\",\"output\":null,\"links\":[{\"url\":\"https://vr.example/reviews/7\",\"label\":\"Review\"}]}\n---OLVE-RESULT-END---\n";

    // Catches: the preflight sharing the attempt's Job (a restart would reattach the wrong one), uploading a result, or
    // the attempt not waiting with the preflight's link; then the handler's Job missing or its log dropping the preflight's.
    [Test]
    public async Task Preflight_RunsAsAJobOfItsOwn_ThenTheAttemptWaits_AndItsAnswerRunsTheHandler()
    {
        var h = Build(manifest: PreflightManifest());
        var attempt = h.Hello;
        var preflightJob = $"olve-{attempt.Id.Value.Value:N}-preflight";
        var preflightSecret = $"olve-urls-{attempt.Id.Value.Value:N}-preflight";
        await Assert.That(attempt.InPreflight).IsTrue();
        h.K8s.Logs["step"] = PreflightLog;

        await RunWatcher(h, attempt.Id);

        var job = h.K8s.LastJob!;
        await Assert.That(job.Metadata.Name).IsEqualTo(preflightJob);
        await Assert.That(job.Spec.Template.Spec.Containers.Single().Command!.TakeLast(2)).IsEquivalentTo(new[] { "preflight", "hello" });
        await Assert.That(h.K8s.LastSecretData!.ContainsKey(HarnessJobBuilder.ResultUrlKey)).IsFalse();
        await Assert.That(h.K8s.UpsertedSecrets).IsEquivalentTo(new[] { preflightSecret });
        await Assert.That(h.K8s.DeletedSecrets).IsEquivalentTo(new[] { preflightSecret });
        var waiting = h.Scenario.D.Get(attempt.Id);
        await Assert.That(waiting.Status).IsTypeOf<Waiting>();
        await Assert.That(waiting.Links).IsEquivalentTo([new AttemptLink("https://vr.example/reviews/7", "Review")]);

        TestRunDomain.Pick(h.Scenario.D.Inputs.Answer(h.Scenario.Pipeline.Id, h.Run.Number, "hello", null,
            JsonDocument.Parse("""{"ok":true}""").RootElement.Clone(), new Answerer("callback", "vr")));
        h.K8s.Created = false;
        h.K8s.Logs["step"] = "handled\n";

        await RunWatcher(h, attempt.Id);

        var after = h.Scenario.D.Get(attempt.Id);
        await Assert.That(after.Status).IsTypeOf<Succeeded>();
        await Assert.That(h.K8s.LastJob!.Metadata.Name).IsEqualTo($"olve-{attempt.Id.Value.Value:N}");
        await Assert.That(h.K8s.LastJob!.Spec.Template.Spec.Containers.Single().Command!.TakeLast(2)).IsEquivalentTo(new[] { "run", "hello" });
        await Assert.That(h.Storage.Objects[StorageLayout.AttemptLogKey(after)]).IsEqualTo(PreflightLog + "handled\n");
        await Assert.That(after.Links).IsEquivalentTo([new AttemptLink("https://vr.example/reviews/7", "Review")]);
    }

    // Catches: a failed preflight leaving the attempt waiting (or running the handler) instead of failing it.
    [Test]
    public async Task FailedPreflight_FailsTheAttemptWithoutWaiting()
    {
        var h = Build(manifest: PreflightManifest());
        h.K8s.States.Add(new HarnessPodState(null, null, InitOk, new HarnessContainerState("step", 1, "Error", null)));
        h.K8s.Logs["step"] = "---OLVE-RESULT-BEGIN---\n{\"status\":\"failed\",\"error\":{\"kind\":\"handler\",\"message\":\"step 'hello' preflight failed: tool down\"}}\n---OLVE-RESULT-END---\n";

        await RunWatcher(h, h.Hello.Id);

        var after = h.Scenario.D.Get(h.Hello.Id);
        await Assert.That(after.Status).IsEqualTo(new Failed(((Failed)after.Status).StartedAt, ((Failed)after.Status).FinishedAt,
            "step 'hello' preflight failed: tool down", AttemptFailureKind.Handler));
        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(1);
    }

    [Test]
    public async Task FinishedPod_RecordsItsTimings()
    {
        var h = Build();
        var t0 = DateTimeOffset.Parse("2026-10-25T10:00:00Z");
        h.K8s.States.Add(new HarnessPodState(null, null,
            InitOk with { StartedAt = t0.AddSeconds(2), FinishedAt = t0.AddSeconds(3) },
            new HarnessContainerState("step", 0, "Completed", null, t0.AddSeconds(5), t0.AddSeconds(15)),
            t0));
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Timings! with { ObservedAt = null }).IsEqualTo(new AttemptTimings(t0, t0.AddSeconds(2), t0.AddSeconds(3), t0.AddSeconds(5), t0.AddSeconds(15)));
        await Assert.That(h.Hello.Timings!.ObservedAt).IsNotNull();
        var phases = AttemptPhases.From(h.Hello)!;
        await Assert.That(phases.Fetch).IsEqualTo(1);
        await Assert.That(phases.Image).IsEqualTo(2);
        await Assert.That(phases.Active).IsEqualTo(10);
    }

    [Test]
    public async Task SkippedEnvelope_MarksSkipped()
    {
        var h = Build();
        h.Storage.Collection = new(new HarnessResultContents(new HarnessEnvelope.Skipped("nothing to do"), "{}", []), []);

        await RunWatcher(h, h.Hello.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<Skipped>();
        await Assert.That(((Skipped)h.Hello.Status).Reason).IsEqualTo("nothing to do");
    }

    [Test]
    public async Task InitFailure_FailsWithInitLog()
    {
        var h = Build();
        h.K8s.States.Add(new HarnessPodState(null, null,
            new HarnessContainerState("olve-init", 65, "Error", null), new HarnessContainerState("step", null, "PodInitializing", null)));
        h.K8s.Logs["olve-init"] = "olve-init: HTTP/1.1 403 Forbidden\n";
        h.Storage.Collection = new(null, []);
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        var failed = (Failed)h.Hello.Status;
        await Assert.That(failed.Reason!).Contains("olve-init failed");
        await Assert.That(h.Storage.Objects[StorageLayout.AttemptLogKey(attempt)]).Contains("403 Forbidden");
    }

    [Test]
    public async Task StuckContainer_FailsAndDeletesTheJob()
    {
        var h = Build();
        h.K8s.States.Add(new HarnessPodState(null, null, InitOk,
            new HarnessContainerState("step", null, "CreateContainerConfigError", "secret key FOO not found")));
        h.Storage.Collection = new(null, []);
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        var failed = (Failed)h.Hello.Status;
        await Assert.That(failed.Reason!).Contains("CreateContainerConfigError");
        await Assert.That(h.K8s.DeletedJobs).Contains(attempt.KubernetesJobName);
    }

    [Test]
    public async Task CancelledWhileInProgress_DeletesTheJob()
    {
        var h = Build();
        var attempt = h.Hello;
        var polls = 0;
        h.K8s.States.Add(Running);
        h.K8s.OnPoll = () => { if (++polls == 2) h.Attempts.Cancel(attempt.Id).DiscardResult(); };

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<Cancelled>();
        await Assert.That(h.K8s.DeletedJobs).Contains(attempt.KubernetesJobName);
        await Assert.That(h.K8s.DeletedSecrets).Contains(HarnessStorageKeys.UrlSecretName(attempt.Id));
    }

    // Case 10 (rollback): the watcher of a cancelled attempt ends only once its Job (deleted in the foreground) is gone,
    // so the step's key stays busy while the pod shuts down.
    [Test]
    public async Task CancelledWhileInProgress_WaitsUntilTheJobIsGone()
    {
        var h = Build();
        var attempt = h.Hello;
        var polls = 0;
        h.K8s.States.Add(Running);
        h.K8s.PollsUntilGone = 3;
        h.K8s.OnPoll = () => { if (++polls == 2) h.Attempts.Cancel(attempt.Id).DiscardResult(); };

        await RunWatcher(h, attempt.Id);

        var afterDelete = h.K8s.Calls.SkipWhile(c => c != "delete-job").ToList();
        await Assert.That(afterDelete).IsEquivalentTo(new[] { "delete-job", "poll", "poll", "poll", "poll", "delete-secret" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ObsoletedWhileSubmitting_DeletesTheJobInsteadOfRunningIt()
    {
        var h = Build();
        var attempt = h.Hello;
        h.K8s.States.Add(Running);
        h.K8s.OnCreateJob = () => h.Attempts.Update(attempt.Id, a => a with { Status = new Obsolete(attempt.Id) }).DiscardResult();

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<Obsolete>();
        await Assert.That(h.K8s.DeletedJobs).Contains(attempt.KubernetesJobName);
        await Assert.That(h.K8s.DeletedSecrets).Contains(HarnessStorageKeys.UrlSecretName(attempt.Id));
    }

    // Catches: a Job (and its pod) created for an attempt latest-wins already replaced, overlapping the newer one.
    [Test]
    public async Task ObsoletedBeforeTheJobIsCreated_CreatesNoJob()
    {
        var h = Build();
        var attempt = h.Hello;
        h.Storage.OnPut = _ => h.Attempts.Update(attempt.Id, a => a with { Status = new Obsolete(attempt.Id) }).DiscardResult();

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<Obsolete>();
        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
        await Assert.That(h.K8s.UpsertedSecrets).IsEmpty();
    }

    // Catches: a Job that keeps running, and a log that recreates objects, after its pipeline was deleted.
    [Test]
    public async Task DeletedWhileInProgress_DeletesTheJob_AndWritesNoLog()
    {
        var h = Build();
        var attempt = h.Hello;
        var polls = 0;
        h.K8s.States.Add(Running);
        h.K8s.OnPoll = () => { if (++polls == 2) h.Attempts.Delete(attempt.Id).DiscardResult(); };

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.K8s.DeletedJobs).Contains(attempt.KubernetesJobName);
        await Assert.That(h.K8s.DeletedSecrets).Contains(HarnessStorageKeys.UrlSecretName(attempt.Id));
        await Assert.That(h.Storage.Objects.Keys).DoesNotContain(StorageLayout.AttemptLogKey(attempt));
    }

    // Catches: a Job created after the deletion's listing of the pipeline's Jobs, which nothing would delete.
    [Test]
    public async Task DeletedBeforeTheJobIsCreated_CreatesNoJob()
    {
        var h = Build();
        var attempt = h.Hello;
        h.Storage.OnPut = _ => h.Attempts.Delete(attempt.Id).DiscardResult();

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
        await Assert.That(h.K8s.UpsertedSecrets).IsEmpty();
    }

    // Catches: a Job that a crash leaves with no saved attempt.
    [Test]
    public async Task TheAttemptIsSavedBeforeItsJobExists()
    {
        var h = Build();
        var savesWhenCreated = -1;
        h.K8s.OnCreateJob = () => savesWhenCreated = h.Durability.Saves;

        await RunWatcher(h, h.Hello.Id);

        await Assert.That(savesWhenCreated).IsGreaterThan(0);
    }

    [Test]
    public async Task AnAttemptThatCannotBeSaved_GetsNoJob_AndFailsSaying()
    {
        var h = Build();
        h.Durability.Fail = true;
        var attempt = h.Hello;

        for (var i = 0; i < KubernetesJobExecutor.MaxSubmissionAttempts; i++)
            await RunWatcher(h, attempt.Id);

        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
        await Assert.That(h.Hello.Status is Failed { Reason: var reason } ? reason : "")
            .IsEqualTo("K8s submission failed after 3 attempts: The change was made but could not be saved; it may be lost if the server restarts.");
    }

    [Test]
    public async Task CancelledWhileSaving_CreatesNoJob()
    {
        var h = Build();
        var attempt = h.Hello;
        h.Durability.OnSave = () => h.Attempts.Cancel(attempt.Id).DiscardResult();

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
    }

    // Catches: a kill after the delete and before the flush, which turns a success into "uploaded no result.tar.gz".
    [Test]
    public async Task TheArchiveOutlivesTheSaveOfTheTerminalStatus()
    {
        var h = Build();
        var attempt = h.Hello;
        var archive = HarnessStorageKeys.AttemptResultArchiveKey(attempt);
        var deletedBeforeATerminalSave = true;
        h.Durability.OnSave = () =>
        {
            if (h.Attempts.TryGet(attempt.Id, out var current) && !current.Status.IsActive())
                deletedBeforeATerminalSave = h.Storage.Deleted.Contains(archive);
        };

        await RunWatcher(h, attempt.Id);

        await Assert.That(deletedBeforeATerminalSave).IsFalse();
        await Assert.That(h.Storage.Deleted).Contains(archive);
    }

    [Test]
    public async Task ATerminalStatusThatCannotBeSaved_KeepsTheArchive()
    {
        var h = Build();
        var attempt = h.Hello;
        h.K8s.OnCreateJob = () => h.Durability.Fail = true;

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<Succeeded>();
        await Assert.That(h.Storage.Deleted).DoesNotContain(HarnessStorageKeys.AttemptResultArchiveKey(attempt));
    }

    [Test]
    public async Task Reattach_ExistingJob_DoesNotSubmitAgain()
    {
        var h = Build();
        h.K8s.Existing = Running;
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
        await Assert.That(h.K8s.UpsertedSecrets).IsEmpty();
        await Assert.That(h.Hello.Status).IsTypeOf<Succeeded>();
    }

    [Test]
    public async Task Reattach_InProgressAttempt_KeepsOriginalStartTime()
    {
        var h = Build();
        h.K8s.Existing = Running;
        var attempt = h.Hello;
        var originalStart = new DateTimeOffset(2025, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await Assert.That(h.Attempts.Update(attempt.Id, a => a with { Status = new InProgress(originalStart) })).Succeeded();

        await RunWatcher(h, attempt.Id);

        await Assert.That(((Succeeded)h.Hello.Status).StartedAt).IsEqualTo(originalStart);
    }

    [Test]
    public async Task InProgressAttempt_WhoseJobIsGone_FailsWithoutResubmitting()
    {
        var h = Build();
        var attempt = h.Hello;
        await Assert.That(h.Attempts.MarkInProgress(attempt.Id)).Succeeded();

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(0);
        await Assert.That(((Failed)h.Hello.Status).Reason!).Contains("no longer exists");
    }

    // A controller restart (e.g. v2's own self-deploy) cancels the watcher while the Job runs: the URL
    // Secret must survive so the reattach finds working URLs, and the attempt stays InProgress.
    [Test]
    public async Task ShutdownDuringWatch_PreservesUrlSecret()
    {
        var h = Build();
        h.K8s.Existing = Running;
        h.K8s.States.Add(Running);
        h.K8s.OnPoll = h.Lifetime.StopApplication;
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.K8s.DeletedSecrets).IsEmpty();
        await Assert.That(h.Hello.Status).IsTypeOf<InProgress>();
    }

    // Catches: a poll error on a running attempt counted as a submission failure, which fails a healthy
    // attempt while its Job runs on. The watcher stops instead, and the next one picks the Job up.
    [Test]
    public async Task APollErrorOnARunningAttempt_LeavesItRunning_ForTheNextWatcher()
    {
        var h = Build();
        h.K8s.OnPoll = () =>
        {
            h.K8s.OnPoll = null;
            throw new HttpRequestException("the API server is restarting");
        };
        h.Storage.Collection = new(new HarnessResultContents(new HarnessEnvelope.Succeeded("""{"message":"m"}"""), "{}", []), []);
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<InProgress>();
        await Assert.That(h.K8s.DeletedJobs).IsEmpty();
        await Assert.That(h.Storage.Objects.Values.Any(text => text.Contains("failed to submit"))).IsFalse();

        await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<Succeeded>();
        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SubmissionKeepsFailing_MarksFailedAfterMaxAttempts(bool preflight)
    {
        var h = Build(manifest: preflight ? PreflightManifest() : null);
        h.K8s.FailCreateJobTimes = 99;
        var attempt = h.Hello;
        var urlSecret = HarnessStorageKeys.UrlSecretName(attempt.Id) + (preflight ? "-preflight" : "");

        for (var i = 0; i < KubernetesJobExecutor.MaxSubmissionAttempts; i++)
            await RunWatcher(h, attempt.Id);

        await Assert.That(h.Hello.Status).IsTypeOf<Failed>();
        await Assert.That(h.K8s.CreateJobCalls).IsEqualTo(KubernetesJobExecutor.MaxSubmissionAttempts);
        await Assert.That(h.K8s.DeletedSecrets).Contains(urlSecret);
        await Assert.That(h.Storage.Objects[StorageLayout.AttemptLogKey(attempt)]).Contains("giving up");
    }

    [Test]
    public async Task SubmissionFailsThenRecovers_Completes()
    {
        var h = Build();
        h.K8s.FailCreateJobTimes = 1;
        var attempt = h.Hello;

        await RunWatcher(h, attempt.Id);
        await Assert.That(h.Hello.Status).IsTypeOf<Scheduled>();
        await Assert.That(((Scheduled)h.Hello.Status).SubmissionAttempts).IsEqualTo(1);

        await RunWatcher(h, attempt.Id);
        await Assert.That(h.Hello.Status).IsTypeOf<Succeeded>();
    }

    // ---- failure handlers (untracked harness Jobs) ----

    /// <summary>Fails the fixture run at echo (hello, count succeed) and plans its log-failure handler.</summary>
    private static FailureHandlerDispatch FailAndPlan(Harness h)
    {
        var s = h.Scenario;
        var run = h.Run;
        s.Succeed(run, "hello", $$"""{"file":{{SchedulerScenario.FileRef(run.Number, "hello", 1, "greeting.txt")}},"message":"m"}""");
        s.Succeed(run, "count", """{"lines":1}""");
        var echo = s.Fail(run, "echo", "handler threw: on purpose");
        var failedRun = s.Get(run);
        var (dispatches, _) = FailureHandlerPlanner.Plan(s.Pipeline, failedRun, s.Version, TestFixtureManifest.Parse(), [echo], "https://p.example");
        return dispatches.Single();
    }

    private static HarnessFailureHandlerLauncher Launcher(Harness h)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IHarnessStorage>(h.Storage);
        services.AddSingleton(h.Factory);
        services.AddSingleton(h.Control);
        services.AddSingleton(new HarnessOptions());
        return new HarnessFailureHandlerLauncher(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(), h.Lifetime,
            NullLogger<HarnessFailureHandlerLauncher>.Instance)
        { PollInterval = TimeSpan.Zero };
    }

    private static string ImagePullManifest()
    {
        var root = JsonNode.Parse(TestFixtureManifest.Text)!.AsObject();
        root["secrets"]!.AsArray().Add(new JsonObject { ["name"] = "REGISTRY", ["description"] = "" });
        ManifestFixture.ImagePull(root, password: "REGISTRY");
        return root.ToJsonString();
    }

    // Catches: a pod that doesn't name the pull Secret, so a private registry's image fails with ErrImagePull, or a pod
    // naming one for a pipeline that maps no registry.
    [Test]
    public async Task AStepJob_NamesThePipelinesPullSecret_OnlyWhenItsManifestMapsARegistry()
    {
        var mapped = Build(manifest: ImagePullManifest());
        var plain = Build();

        await RunWatcher(mapped, mapped.Hello.Id);
        await RunWatcher(plain, plain.Hello.Id);

        await Assert.That(mapped.K8s.LastJob!.Spec.Template.Spec.ImagePullSecrets!.Select(s => s.Name))
            .IsEquivalentTo([PipelineSecrets.PullName(mapped.Scenario.Pipeline.Id)]);
        await Assert.That(plain.K8s.LastJob!.Spec.Template.Spec.ImagePullSecrets).IsNull();
    }

    [Test]
    public async Task AFailureHandlerJob_NamesThePipelinesPullSecret()
    {
        var h = Build("""{"sha":"abcdef1","mode":"fail"}""", manifest: ImagePullManifest());
        var s = h.Scenario;
        var hello = s.Fail(h.Run, "hello", "handler threw: on purpose");
        var manifest = TestRunDomain.Pick(Olve.Pipelines.Pipelines.Manifests.ManifestParser.Parse(ImagePullManifest()));
        var dispatch = FailureHandlerPlanner.Plan(s.Pipeline, s.Get(h.Run), s.Version, manifest, [hello], "https://p.example").Dispatches.Single();
        h.K8s.States.Add(Exited0);

        await Launcher(h).RunAsync(dispatch, CancellationToken.None);

        await Assert.That(h.K8s.LastJob!.Spec.Template.Spec.ImagePullSecrets!.Select(x => x.Name)).IsEquivalentTo([PipelineSecrets.PullName(s.Pipeline.Id)]);
    }

    [Test]
    public async Task FailureHandler_RunsAsAnUntrackedHarnessJob_AndPersistsItsLog()
    {
        var h = Build("""{"sha":"abcdef1","mode":"fail"}""");
        var dispatch = FailAndPlan(h);
        var attemptsBefore = h.Attempts.List().Count;
        h.K8s.States.Add(Running);
        h.K8s.States.Add(Exited0);
        h.K8s.Logs["step"] = "run failed run=p#1\n---OLVE-RESULT-BEGIN---\n{\"status\":\"succeeded\",\"output\":null}\n---OLVE-RESULT-END---\n";

        await Launcher(h).RunAsync(dispatch, CancellationToken.None);

        await Assert.That(h.Storage.Objects[dispatch.InputKey]).IsEqualTo(dispatch.InputJson);
        var job = h.K8s.LastJob!;
        await Assert.That(job.Metadata.Name).IsEqualTo(dispatch.JobName);
        await Assert.That(job.Metadata.Labels!["olve-role"]).IsEqualTo(HarnessJobBuilder.FailureHandlerRole);
        await Assert.That(job.Metadata.Labels!["olve-pipeline"]).IsEqualTo(h.Scenario.Pipeline.Id.Value.Value.ToString("N"));
        var step = job.Spec.Template.Spec.Containers.Single();
        await Assert.That(step.Image).IsEqualTo("alpine:3.22");
        await Assert.That(step.Command!.TakeLast(2).ToArray()).IsEquivalentTo(new[] { "run", "log-failure" });
        await Assert.That(step.Env!.Select(e => e.Name)).DoesNotContain(HarnessJobBuilder.ResultUrlKey);
        await Assert.That(job.Spec.TtlSecondsAfterFinished).IsEqualTo(new HarnessOptions().TtlSecondsAfterFinished);
        await Assert.That(h.K8s.UpsertedSecrets).IsEquivalentTo(new[] { dispatch.UrlSecretName });
        await Assert.That(h.K8s.LastSecretData!.Keys.Order().ToArray()).IsEquivalentTo(new[] { HarnessJobBuilder.InputUrlKey, HarnessJobBuilder.StepUrlKey });
        await Assert.That(h.K8s.DeletedSecrets).IsEquivalentTo(new[] { dispatch.UrlSecretName });
        await Assert.That(h.Storage.Objects[dispatch.LogKey]).Contains("run failed run=p#1");
        await Assert.That(h.Storage.Objects[dispatch.LogKey]).Contains("controller: failure handler succeeded");
        // Untracked: no attempt, and the run stays Failed.
        await Assert.That(h.Attempts.List().Count).IsEqualTo(attemptsBefore);
        await Assert.That(h.Scenario.Get(h.Run).Status).IsEqualTo(RunStatus.Failed);
    }

    // Catches: a handler abandoned at its deadline, before the startup grace it was promised.
    [Test]
    public async Task AStuckFailureHandler_IsWaitedForUntilItsDeadlinePlusTheGrace()
    {
        var time = new MonotonicTimeProvider();
        var h = Build("""{"sha":"abcdef1","mode":"fail"}""", time);
        var dispatch = FailAndPlan(h);
        var polls = 0;
        h.K8s.States.Add(Running);
        h.K8s.OnPoll = () =>
        {
            polls++;
            time.Advance(TimeSpan.FromSeconds(100)); // 120 s timeout, then 120 s startup grace, twice over
        };

        await Launcher(h).RunAsync(dispatch, CancellationToken.None);

        await Assert.That(polls).IsEqualTo(4);
    }

    [Test]
    public async Task FailureHandler_ThatFails_IsLoggedOnly()
    {
        var h = Build("""{"sha":"abcdef1","mode":"fail"}""");
        var dispatch = FailAndPlan(h);
        h.K8s.States.Add(new HarnessPodState(null, null, InitOk, new HarnessContainerState("step", 1, "Error", null)));
        h.K8s.Logs["step"] = "---OLVE-RESULT-BEGIN---\n{\"status\":\"failed\",\"error\":{\"kind\":\"handler\",\"message\":\"nope\"}}\n---OLVE-RESULT-END---\n";

        await Launcher(h).RunAsync(dispatch, CancellationToken.None);

        await Assert.That(h.Storage.Objects[dispatch.LogKey]).Contains("controller: failure handler failed (handler): nope");
        await Assert.That(h.K8s.DeletedSecrets).IsEquivalentTo(new[] { dispatch.UrlSecretName });
        await Assert.That(h.Scenario.Get(h.Run).Status).IsEqualTo(RunStatus.Failed);
    }
}
