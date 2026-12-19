using System.Text.Json.Nodes;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Shared.Persistence;
using Olve.Results.TUnit;

namespace Olve.Pipelines.UnitTests.Manifests;

/// <summary>What the version and CI build stores keep in memory, with manifests the size of Olve.Pipelines' own (134 KB).</summary>
public class ManifestMemoryTests
{
    private static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "Manifests", "Fixtures", "olve-pipelines.manifest.json");

    private sealed class DiskSnapshotStore : ISnapshotStore, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("olve-manifests-").FullName;

        private string PathOf(string key) => Path.Combine(_root, key.Replace('/', '_'));

        public async Task<byte[]?> TryReadAsync(string key, CancellationToken cancellationToken) =>
            File.Exists(PathOf(key)) ? await File.ReadAllBytesAsync(PathOf(key), cancellationToken) : null;

        public Task WriteAsync(string key, byte[] content, CancellationToken cancellationToken) =>
            File.WriteAllBytesAsync(PathOf(key), content, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken)
        {
            File.Delete(PathOf(key));
            return Task.CompletedTask;
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
    }

    private static string Variant(JsonObject root, int n)
    {
        root["codeHash"] = "sha256:" + n.ToString("x64");
        return ManifestWriter.ToCanonicalJson(ManifestFixture.ParseNode(root));
    }

    /// <summary>Adds versions and CI builds as reconcile and CI do, saves their manifests, and reads each plan once (as views do).</summary>
    private static async Task<(TestRunDomain Domain, CiPlanCache CiPlans)> Populate(ISnapshotStore storage, JsonObject root, int versions, int builds,
        long cacheBytes = ManifestStore.DefaultCacheBytes)
    {
        var domain = new TestRunDomain(manifestStorage: storage, manifestCacheBytes: cacheBytes);
        var pipeline = domain.CreatePipeline();
        var ciBuilds = new CiBuildService(domain.CiBuilds, domain.Manifests, new IdProvider(), TimeProvider.System);
        var ciPlans = new CiPlanCache(domain.Plans, domain.VersionService, ciBuilds, domain.Manifests);
        for (var i = 0; i < versions; i++)
        {
            var version = domain.AddVersion(pipeline.Id, Variant(root, i), commit: $"{i:x40}");
            await domain.Manifests.PersistAsync(version.ManifestHash, default);
            TestRunDomain.Pick(domain.Plans.Get(version.Id));
        }

        for (var i = 0; i < builds; i++)
        {
            var build = ciBuilds.Finish(ciBuilds.Start(pipeline.Id, $"{i:x40}"), Variant(root, versions + i), null);
            await domain.Manifests.PersistAsync(build.ManifestHash!, default);
            TestRunDomain.Pick(ciPlans.Manifest(build));
        }

        return (domain, ciPlans);
    }

    // Catches: manifests held in memory for every version and CI build again, or a cache that grows without bound.
    [Test]
    public async Task Saved_manifests_stay_in_memory_only_up_to_the_cache_budget()
    {
        using var storage = new DiskSnapshotStore();
        var root = JsonNode.Parse(await File.ReadAllTextAsync(FixturePath))!.AsObject();

        const long budget = 1024 * 1024;

        var (domain, ciPlans) = await Populate(storage, root, versions: 10, builds: 10, budget);

        await Assert.That(domain.Manifests.RetainedBytes).IsLessThanOrEqualTo(budget);
        var first = domain.Versions.List().MinBy(v => v.Number)!;
        await Assert.That(domain.Manifests.Parse(first.ManifestHash).Map(m => m.CodeHash ?? "")).SucceededAndValue(c => c.IsEqualTo("sha256:" + 0.ToString("x64")));
        GC.KeepAlive(ciPlans);
    }

    private sealed class CountingStore : ISnapshotStore
    {
        private readonly MemorySnapshotStore _inner = new();
        public int Reads;

        public Task<byte[]?> TryReadAsync(string key, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Reads);
            return _inner.TryReadAsync(key, cancellationToken);
        }

        public Task WriteAsync(string key, byte[] content, CancellationToken cancellationToken) => _inner.WriteAsync(key, content, cancellationToken);
        public Task DeleteAsync(string key, CancellationToken cancellationToken) => _inner.DeleteAsync(key, cancellationToken);
    }

    // Catches: a scan over history (reliability, views) evicting the plan of the version new runs start on, so
    // scheduling reads storage under its lock.
    [Test]
    public async Task The_active_versions_plan_stays_cached_while_others_come_and_go()
    {
        var storage = new CountingStore();
        var domain = new TestRunDomain(manifestStorage: storage, manifestCacheBytes: 0);
        var pipeline = domain.CreatePipeline();
        var root = ManifestFixture.Node();
        var all = new List<Olve.Pipelines.Pipelines.Versions.PipelineVersion>();
        for (var i = 0; i <= RunPlanCache.Capacity + 8; i++)
        {
            var version = domain.AddVersion(pipeline.Id, Variant(root, i));
            await domain.Manifests.PersistAsync(version.ManifestHash, default);
            all.Add(version);
        }

        var active = all[0];
        domain.Activations.Set(pipeline.Id, new Olve.Pipelines.Pipelines.Versions.PipelineActivation.Active(active.Id, active.Number, DateTimeOffset.UnixEpoch));
        TestRunDomain.Pick(domain.Plans.Get(active.Id));
        foreach (var other in all.Skip(1))
            TestRunDomain.Pick(domain.Plans.Get(other.Id));
        var reads = storage.Reads;

        await Assert.That(domain.Plans.Get(active.Id)).Succeeded();
        await Assert.That(storage.Reads).IsEqualTo(reads);
        await Assert.That(domain.Plans.Get(all[1].Id)).Succeeded();
        await Assert.That(storage.Reads).IsEqualTo(reads + 1);
    }

    [Test, Explicit]
    public async Task Retained_memory_of_versions_and_ci_builds_at_prod_sizes()
    {
        const int versions = 295, builds = 300;
        using var storage = new DiskSnapshotStore();
        var root = JsonNode.Parse(await File.ReadAllTextAsync(FixturePath))!.AsObject();

        var before = GC.GetTotalMemory(true);
        var (domain, ciPlans) = await Populate(storage, root, versions, builds);
        var retained = GC.GetTotalMemory(true) - before;

        Console.WriteLine($"Retained by {versions} versions and {builds} CI builds, each plan read once: {retained / (1024.0 * 1024):F1} MiB " +
                          $"(manifest cache {domain.Manifests.RetainedBytes / (1024.0 * 1024):F1} MiB, plan caches {RunPlanCache.Capacity} entries each)");
        GC.KeepAlive(domain);
        GC.KeepAlive(ciPlans);
    }
}
