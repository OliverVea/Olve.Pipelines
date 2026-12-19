using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Configuration;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Shared.Persistence;
using Olve.Utilities.Ids;
using Olve.Utilities.Stores;
using static Olve.Pipelines.UnitTests.Ci.PullRequestFixtures;

namespace Olve.Pipelines.UnitTests.Ci;

public class CiPersistenceServiceTests
{
    private static (CiPersistenceService Service, EntityStore<PullRequest> Store, PersistenceReadiness Readiness) Create(ISnapshotStore store)
    {
        var pulls = new EntityStore<PullRequest>([]);
        var readiness = new PersistenceReadiness();
        return (new CiPersistenceService(pulls, new EntityStore<CiRun>([]), new EntityStore<CiAttempt>([]), new EntityStore<CiBuild>([]), new StorageOptions("bucket"), readiness, NullLogger<CiPersistenceService>.Instance, store), pulls, readiness);
    }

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
        CiPersistenceService Service(EntityStore<CiBuild> builds) => new(new EntityStore<PullRequest>([]), new EntityStore<CiRun>([]),
            new EntityStore<CiAttempt>([]), builds, new StorageOptions("bucket"), new PersistenceReadiness(), NullLogger<CiPersistenceService>.Instance, snapshots);
        var written = new EntityStore<CiBuild>([]);
        var writer = Service(written);
        await writer.StartingAsync(default);
        var service = new CiBuildService(written, new IdProvider(), TimeProvider.System);
        var pipelineId = Id.New<Pipeline>();
        service.Finish(service.Start(pipelineId, new string('a', 40)), "{\"apiVersion\":\"2.0\"}", null);
        service.Finish(service.Start(pipelineId, new string('b', 40)), null, ["Build/describe failed: the build failed (exit 1)."]);
        service.Start(pipelineId, new string('c', 40));
        await writer.SaveIfDirtyAsync();
        service.Finish(service.Start(pipelineId, new string('a', 40)), "{\"apiVersion\":\"2.1\"}", null);
        await writer.SaveIfDirtyAsync();

        var read = new EntityStore<CiBuild>([]);
        await Service(read).StartingAsync(default);

        await Assert.That(read.List().OrderBy(b => b.CommitSha).Select(b => (b.CommitSha[0], b.Status, b.Manifest, string.Join("|", b.Problems ?? []))))
            .IsEquivalentTo(new[]
            {
                ('a', CiBuildStatus.Succeeded, (string?)"{\"apiVersion\":\"2.1\"}", ""),
                ('b', CiBuildStatus.Failed, null, "Build/describe failed: the build failed (exit 1)."),
                ('c', CiBuildStatus.Building, null, ""),
            });
    }

    // Catches: losing the builds a snapshot from before builds had objects of their own held inline.
    [Test]
    public async Task Builds_held_inline_by_an_older_snapshot_move_to_their_own_objects()
    {
        var snapshots = new MemorySnapshotStore();
        var pipelineId = Id.New<Pipeline>();
        var build = new CiBuild(Id.New<CiBuild>(), pipelineId, new string('a', 40), CiBuildStatus.Succeeded, DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch, "{\"apiVersion\":\"2.0\"}");
        snapshots.Objects[CiPersistenceService.Key] = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new CiStateSnapshot([], [], [build]), CiPersistenceJsonContext.Default.CiStateSnapshot);
        CiPersistenceService Service(EntityStore<CiBuild> builds) => new(new EntityStore<PullRequest>([]), new EntityStore<CiRun>([]),
            new EntityStore<CiAttempt>([]), builds, new StorageOptions("bucket"), new PersistenceReadiness(), NullLogger<CiPersistenceService>.Instance, snapshots);
        await Service(new EntityStore<CiBuild>([])).StartingAsync(default);

        var read = new EntityStore<CiBuild>([]);
        await Service(read).StartingAsync(default);

        await Assert.That(read.List()).IsEquivalentTo([build]);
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
        var service = new CiPersistenceService(pullStore, new EntityStore<CiRun>([]), new EntityStore<CiAttempt>([]), buildStore,
            new StorageOptions("bucket"), new PersistenceReadiness(), NullLogger<CiPersistenceService>.Instance, snapshots);
        await service.StartingAsync(default);
        var pipelineId = Id.New<Pipeline>();
        var pulls = new PullRequestService(pullStore, new IdProvider(), PullRequestFixtures.AllowedAuthors);
        for (var number = 1; number <= 400; number++)
            pulls.Observe(pipelineId, "main", Pull(number: number), DateTimeOffset.UnixEpoch);
        var builds = new CiBuildService(buildStore, new IdProvider(), TimeProvider.System);
        var manifest = string.Concat(Enumerable.Repeat("{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\"}}},", 2_400));
        const int buildCount = 650;
        for (var i = 0; i < buildCount; i++)
            builds.Finish(builds.Start(pipelineId, i.ToString("x40")), manifest, null);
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
        CiPersistenceService Service(EntityStore<CiQueueEntry> entries, CiQueueService queue) => new(new EntityStore<PullRequest>([]), new EntityStore<CiRun>([]),
            new EntityStore<CiAttempt>([]), new EntityStore<CiBuild>([]), new StorageOptions("bucket"), new PersistenceReadiness(),
            NullLogger<CiPersistenceService>.Instance, snapshots, entries, queue);
        var written = new EntityStore<CiQueueEntry>([]);
        var writtenQueue = new CiQueueService(written, new IdProvider(), TimeProvider.System);
        var writer = Service(written, writtenQueue);
        await writer.StartingAsync(default);
        tracked.TryGet(pipelineId, 3, out var three);
        tracked.TryGet(pipelineId, 4, out var four);
        writtenQueue.Testing(TestRunDomain.Pick(writtenQueue.Enqueue(three!, CiQueueVia.Api, "oliver")), 12);
        TestRunDomain.Pick(writtenQueue.Enqueue(four!, CiQueueVia.AutoMerge, null));
        writtenQueue.Split(pipelineId, 3);
        await writer.SaveIfDirtyAsync();

        var read = new EntityStore<CiQueueEntry>([]);
        var readQueue = new CiQueueService(read, new IdProvider(), TimeProvider.System);
        await Service(read, readQueue).StartingAsync(default);

        await Assert.That(readQueue.Unfinished(pipelineId)).IsEquivalentTo(writtenQueue.Unfinished(pipelineId), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(readQueue.Limit(pipelineId)).IsEqualTo(new CiQueueLimit(pipelineId, 2, 3));
    }

    // Catches: a restart forgetting a preview, so its pull request closing would leave it up for good.
    [Test]
    public async Task Previews_survive_a_restart()
    {
        var snapshots = new MemorySnapshotStore();
        CiPersistenceService Service(EntityStore<Preview> previews) => new(new EntityStore<PullRequest>([]), new EntityStore<CiRun>([]),
            new EntityStore<CiAttempt>([]), new EntityStore<CiBuild>([]), new StorageOptions("bucket"), new PersistenceReadiness(),
            NullLogger<CiPersistenceService>.Instance, snapshots, previews: previews);
        var written = new EntityStore<Preview>([]);
        var writer = Service(written);
        await writer.StartingAsync(default);
        var preview = new Preview(Id.New<Preview>(), Id.New<Pipeline>(), 7, PreviewState.Failing, Id.New<CiRun>(), 12, DateTimeOffset.UnixEpoch,
            [new Olve.Pipelines.Pipelines.Runs.AttemptLink("https://pr-7.example", "web")], Id.New<CiRun>(), 2, DateTimeOffset.UnixEpoch.AddMinutes(5));
        written.Set(preview);
        await writer.SaveIfDirtyAsync();

        var read = new EntityStore<Preview>([]);
        await Service(read).StartingAsync(default);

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
