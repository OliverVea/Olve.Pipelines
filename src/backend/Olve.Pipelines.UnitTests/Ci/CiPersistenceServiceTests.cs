using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Configuration;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Results.TUnit;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Pipelines.Shared.Persistence;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using static Olve.Pipelines.UnitTests.Ci.PullRequestFixtures;

namespace Olve.Pipelines.UnitTests.Ci;

public class CiPersistenceServiceTests
{
    internal static ManifestStore Manifests(ISnapshotStore store, EntityStore<CiBuild> builds) =>
        new(new EntityStore<PipelineVersion>([]), builds, NullLogger<ManifestStore>.Instance, store);

    private static CiPersistenceService Service(ISnapshotStore store, EntityStore<CiBuild> builds, ManifestStore? manifests = null,
        EntityStore<PullRequest>? pulls = null, PersistenceReadiness? readiness = null, EntityStore<CiQueueEntry>? entries = null,
        CiQueueService? queue = null, EntityStore<Preview>? previews = null) =>
        new(pulls ?? new EntityStore<PullRequest>([]), new EntityStore<CiRun>([]), new EntityStore<CiAttempt>([]), builds,
            manifests ?? Manifests(store, builds), new StorageOptions("bucket"), readiness ?? new PersistenceReadiness(),
            NullLogger<CiPersistenceService>.Instance, store, entries, queue, previews);

    private static (CiPersistenceService Service, EntityStore<PullRequest> Store, PersistenceReadiness Readiness) Create(ISnapshotStore store)
    {
        var pulls = new EntityStore<PullRequest>([]);
        var readiness = new PersistenceReadiness();
        return (Service(store, new EntityStore<CiBuild>([]), pulls: pulls, readiness: readiness), pulls, readiness);
    }

    private static string Codes(char c) => "sha256:" + new string(c, 64);

    private static string ManifestWithCode(char c) => ManifestFixture.Edit(r => r["codeHash"] = Codes(c));

    private static string CanonicalHash(string manifest) =>
        CanonicalJson.HashText(ManifestWriter.ToCanonicalJson(ManifestFixture.ParseNode(System.Text.Json.Nodes.JsonNode.Parse(manifest)!)));

    [Test]
    public async Task Tracked_pull_requests_survive_a_restart()
    {
        var snapshots = new MemorySnapshotStore();
        var (writer, writerStore, _) = Create(snapshots);
        await writer.StartingAsync(default);
        var pipelineId = Id.New<Pipeline>();
        var pulls = new PullRequestService(writerStore, new IdProvider(), PullRequestFixtures.AllowedAuthors);
        pulls.Observe(pipelineId, "main", Pull(number: 3, draft: true, mergeable: false), DateTimeOffset.UnixEpoch);
        pulls.Observe(pipelineId, "main", Pull(number: 4, state: "closed", merged: true), DateTimeOffset.UnixEpoch);
        await writer.SaveIfDirtyAsync();

        var (reader, readerStore, readiness) = Create(snapshots);
        await reader.StartingAsync(default);

        await Assert.That(readerStore.List().OrderBy(p => p.Number)).IsEquivalentTo(writerStore.List().OrderBy(p => p.Number));
        await Assert.That(readiness.IsReady).IsTrue();
    }

    // Catches: a restart forgetting a pull request's own build, so its runs rebuild it or never settle; or a rebuilt
    // commit's object deleted with the build it replaced (they share a key).
    [Test]
    public async Task Builds_of_pull_requests_own_definitions_survive_a_restart()
    {
        var snapshots = new MemorySnapshotStore();
        var written = new EntityStore<CiBuild>([]);
        var manifests = Manifests(snapshots, written);
        var writer = Service(snapshots, written, manifests);
        await writer.StartingAsync(default);
        var service = new CiBuildService(written, manifests, new IdProvider(), TimeProvider.System);
        var pipelineId = Id.New<Pipeline>();
        service.Finish(service.Start(pipelineId, new string('a', 40)), ManifestWithCode('1'), null);
        service.Finish(service.Start(pipelineId, new string('b', 40)), null, ["Build/describe failed: the build failed (exit 1)."]);
        service.Start(pipelineId, new string('c', 40));
        await writer.SaveIfDirtyAsync();
        var first = CanonicalHash(ManifestWithCode('1'));
        await Assert.That(snapshots.Objects.ContainsKey(StorageLayout.ManifestKey(first))).IsTrue();
        service.Finish(service.Start(pipelineId, new string('a', 40)), ManifestWithCode('2'), null);
        await writer.SaveIfDirtyAsync();

        var read = new EntityStore<CiBuild>([]);
        var readManifests = Manifests(snapshots, read);
        await Service(snapshots, read, readManifests).StartingAsync(default);

        await Assert.That(read.List().OrderBy(b => b.CommitSha).Select(b => (b.CommitSha[0], b.Status, b.ManifestHash, b.CodeHash, string.Join("|", b.Problems ?? []))))
            .IsEquivalentTo(new[]
            {
                ('a', CiBuildStatus.Succeeded, (string?)CanonicalHash(ManifestWithCode('2')), (string?)Codes('2'), ""),
                ('b', CiBuildStatus.Failed, null, null, "Build/describe failed: the build failed (exit 1)."),
                ('c', CiBuildStatus.Building, null, null, ""),
            });
        await Assert.That(readManifests.Parse(read.List().Single(b => b.CommitSha[0] == 'a').ManifestHash!).Map(m => m.CodeHash ?? "")).SucceededAndValue(v => v.IsEqualTo(Codes('2')));
        await Assert.That(snapshots.Objects.ContainsKey(StorageLayout.ManifestKey(first))).IsFalse();
    }

    // Catches: a build object from before manifests were stored by hash losing its manifest, or keeping it inline (and in memory).
    [Test]
    public async Task A_build_object_holding_its_manifest_inline_moves_it_to_the_manifest_store()
    {
        var snapshots = new MemorySnapshotStore();
        var pipelineId = Id.New<Pipeline>();
        var sha = new string('a', 40);
        var build = new CiBuild(Id.New<CiBuild>(), pipelineId, sha, CiBuildStatus.Succeeded, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, Manifest: ManifestWithCode('3'));
        snapshots.Objects[StorageLayout.CiBuildStateKey(pipelineId, sha)] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(build, CiPersistenceJsonContext.Default.CiBuild);
        snapshots.Objects[CiPersistenceService.Key] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new CiStateSnapshot([], [], BuildKeys: [new CiBuildKey(pipelineId, sha)]), CiPersistenceJsonContext.Default.CiStateSnapshot);

        var migrated = new EntityStore<CiBuild>([]);
        await Service(snapshots, migrated).StartingAsync(default);
        var read = new EntityStore<CiBuild>([]);
        var readManifests = Manifests(snapshots, read);
        await Service(snapshots, read, readManifests).StartingAsync(default);

        var hash = CanonicalHash(ManifestWithCode('3'));
        var expected = build with { ManifestHash = hash, CodeHash = Codes('3'), Manifest = null };
        await Assert.That(migrated.List()).IsEquivalentTo([expected]);
        await Assert.That(read.List()).IsEquivalentTo([expected]);
        await Assert.That(System.Text.Encoding.UTF8.GetString(snapshots.Objects[StorageLayout.CiBuildStateKey(pipelineId, sha)])).DoesNotContain("\"manifest\"");
        await Assert.That(readManifests.Parse(hash).Map(m => m.CodeHash ?? "")).SucceededAndValue(v => v.IsEqualTo(Codes('3')));
    }

    // Catches: losing the builds a snapshot from before builds had objects of their own held inline.
    [Test]
    public async Task Builds_held_inline_by_an_older_snapshot_move_to_their_own_objects()
    {
        var snapshots = new MemorySnapshotStore();
        var pipelineId = Id.New<Pipeline>();
        var build = new CiBuild(Id.New<CiBuild>(), pipelineId, new string('a', 40), CiBuildStatus.Succeeded, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, Manifest: ManifestWithCode('4'));
        snapshots.Objects[CiPersistenceService.Key] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new CiStateSnapshot([], [], [build]), CiPersistenceJsonContext.Default.CiStateSnapshot);
        await Service(snapshots, new EntityStore<CiBuild>([])).StartingAsync(default);

        var read = new EntityStore<CiBuild>([]);
        await Service(snapshots, read).StartingAsync(default);

        await Assert.That(read.List()).IsEquivalentTo([build with { ManifestHash = CanonicalHash(ManifestWithCode('4')), CodeHash = Codes('4'), Manifest = null }]);
        await Assert.That(snapshots.Objects.ContainsKey(StorageLayout.CiBuildStateKey(pipelineId, build.CommitSha))).IsTrue();
        await Assert.That(System.Text.Json.JsonSerializer.Deserialize(snapshots.Objects[CiPersistenceService.Key],
            CiPersistenceJsonContext.Default.CiStateSnapshot)!.Builds).IsNull();
    }

    // Catches: every save re-serializing every build's manifest. Prod crash-looped with OutOfMemoryException at 512Mi
    // once hundreds of pull requests' builds (a manifest of ~134 KB each) sat in ci-state.json.
    [Test]
    public async Task A_save_after_a_pull_request_changed_does_not_rewrite_the_builds()
    {
        var snapshots = new MemorySnapshotStore();
        var pullStore = new EntityStore<PullRequest>([]);
        var buildStore = new EntityStore<CiBuild>([]);
        var manifests = Manifests(snapshots, buildStore);
        var service = Service(snapshots, buildStore, manifests, pulls: pullStore);
        await service.StartingAsync(default);
        var pipelineId = Id.New<Pipeline>();
        var pulls = new PullRequestService(pullStore, new IdProvider(), PullRequestFixtures.AllowedAuthors);
        for (var number = 1; number <= 400; number++)
            pulls.Observe(pipelineId, "main", Pull(number: number), DateTimeOffset.UnixEpoch);
        var builds = new CiBuildService(buildStore, manifests, new IdProvider(), TimeProvider.System);
        var manifest = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Manifests", "Fixtures", "olve-pipelines.manifest.json"));
        const int buildCount = 650;
        var built = builds.Finish(builds.Start(pipelineId, 0.ToString("x40")), manifest, null);
        for (var i = 1; i < buildCount; i++)
            buildStore.Set(built with { Id = Id.New<CiBuild>(), CommitSha = i.ToString("x40") });
        await service.SaveIfDirtyAsync();

        pulls.Observe(pipelineId, "main", Pull(number: 1, title: "Renamed"), DateTimeOffset.UnixEpoch.AddMinutes(1));
        var before = GC.GetAllocatedBytesForCurrentThread();
        await service.SaveIfDirtyAsync();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        long stateBytes = snapshots.Objects[CiPersistenceService.Key].Length;
        var manifestBytes = (long)manifest.Length * buildCount;
        Console.WriteLine($"{buildCount} builds, {manifestBytes / 1_000_000} MB of manifests: ci-state.json {stateBytes / 1_000} KB, save allocated {allocated / 1_000_000.0:F1} MB");
        await Assert.That(stateBytes).IsLessThan(manifestBytes / 100);
        await Assert.That(allocated).IsLessThan(manifestBytes / 20);
    }

    // Catches: a restart forgetting the queue's order, an entry mid-test, or a split batch's limit (bisect would start over).
    [Test]
    public async Task The_merge_queue_and_its_batch_limit_survive_a_restart()
    {
        var snapshots = new MemorySnapshotStore();
        var pulls = new EntityStore<PullRequest>([]);
        var tracked = new PullRequestService(pulls, new IdProvider(), PullRequestFixtures.AllowedAuthors);
        var pipelineId = Id.New<Pipeline>();
        tracked.Observe(pipelineId, "main", Pull(number: 3), DateTimeOffset.UnixEpoch);
        tracked.Observe(pipelineId, "main", Pull(number: 4), DateTimeOffset.UnixEpoch);
        CiPersistenceService QueueService(EntityStore<CiQueueEntry> entries, CiQueueService queue) =>
            Service(snapshots, new EntityStore<CiBuild>([]), entries: entries, queue: queue);
        var written = new EntityStore<CiQueueEntry>([]);
        var writtenQueue = new CiQueueService(written, new IdProvider(), TimeProvider.System);
        var writer = QueueService(written, writtenQueue);
        await writer.StartingAsync(default);
        tracked.TryGet(pipelineId, 3, out var three);
        tracked.TryGet(pipelineId, 4, out var four);
        writtenQueue.Testing(TestRunDomain.Pick(writtenQueue.Enqueue(three!, CiQueueVia.Api, "oliver")), 12);
        TestRunDomain.Pick(writtenQueue.Enqueue(four!, CiQueueVia.AutoMerge, null));
        writtenQueue.Split(pipelineId, 3);
        await writer.SaveIfDirtyAsync();

        var read = new EntityStore<CiQueueEntry>([]);
        var readQueue = new CiQueueService(read, new IdProvider(), TimeProvider.System);
        await QueueService(read, readQueue).StartingAsync(default);

        await Assert.That(readQueue.Unfinished(pipelineId)).IsEquivalentTo(writtenQueue.Unfinished(pipelineId), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(readQueue.Limit(pipelineId)).IsEqualTo(new CiQueueLimit(pipelineId, 2, 3));
    }

    // Catches: a restart forgetting a preview, so its pull request closing would leave it up for good.
    [Test]
    public async Task Previews_survive_a_restart()
    {
        var snapshots = new MemorySnapshotStore();
        CiPersistenceService PreviewService(EntityStore<Preview> previews) => Service(snapshots, new EntityStore<CiBuild>([]), previews: previews);
        var written = new EntityStore<Preview>([]);
        var writer = PreviewService(written);
        await writer.StartingAsync(default);
        var preview = new Preview(Id.New<Preview>(), Id.New<Pipeline>(), 7, PreviewState.Failing, Id.New<CiRun>(), 12, DateTimeOffset.UnixEpoch,
            [new Olve.Pipelines.Pipelines.Runs.AttemptLink("https://pr-7.example", "web")], Id.New<CiRun>(), 2, DateTimeOffset.UnixEpoch.AddMinutes(5));
        written.Set(preview);
        await writer.SaveIfDirtyAsync();

        var read = new EntityStore<Preview>([]);
        await PreviewService(read).StartingAsync(default);

        await Assert.That(read.List()).IsEquivalentTo([preview]);
    }

    [Test]
    public async Task A_snapshot_that_cant_be_read_fails_startup_without_overwriting_it()
    {
        var snapshots = new MemorySnapshotStore();
        snapshots.Objects[CiPersistenceService.Key] = "{ not json"u8.ToArray();
        var (service, _, readiness) = Create(snapshots);

        Exception? thrown = null;
        try { await service.StartingAsync(default); }
        catch (Exception ex) { thrown = ex; }

        await Assert.That(thrown).IsNotNull();
        await Assert.That(snapshots.Objects[CiPersistenceService.Key]).IsEquivalentTo("{ not json"u8.ToArray());
        await Assert.That(readiness.IsReady).IsFalse();
    }
}
