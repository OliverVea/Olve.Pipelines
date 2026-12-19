using System.Text;
using System.Text.Json;
using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.Shared;
using Olve.Pipelines.Shared.Persistence;

namespace Olve.Pipelines.Pipelines.Manifests;

/// <summary>
/// The manifests of pipeline versions and CI builds, each stored once in Garage by its hash
/// (<see cref="StorageLayout.ManifestKey"/>), so entities carry only the hash. A manifest is held in memory until it is
/// written, then read back on demand through a cache bounded by size; parsed manifests live in the plan caches that use
/// them. Without storage (ephemeral mode) every manifest stays in memory. Singleton.
/// </summary>
public class ManifestStore(
    EntityStore<PipelineVersion> versions,
    EntityStore<CiBuild> builds,
    ILogger<ManifestStore> logger,
    ISnapshotStore? store = null,
    long cacheBytes = ManifestStore.DefaultCacheBytes)
{
    public const long DefaultCacheBytes = 8 * 1024 * 1024;

    /// <summary>When work that could not read a manifest tries again.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromSeconds(30);

    private readonly Lock _gate = new();
    private readonly Dictionary<string, byte[]> _unsaved = new(StringComparer.Ordinal);
    private readonly LruCache<string, byte[]> _cache = new(cacheBytes, b => b.Length);
    private readonly SemaphoreSlim _writes = new(1, 1);

    /// <summary>The bytes held in memory: manifests not written yet plus the cache.</summary>
    public long RetainedBytes
    {
        get
        {
            lock (_gate) return _unsaved.Values.Sum(b => (long)b.Length) + _cache.Weight;
        }
    }

    /// <summary>Keeps <paramref name="text"/> under <paramref name="hash"/>, in memory until <see cref="PersistAsync"/> writes it.</summary>
    public void Put(string hash, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        lock (_gate) _unsaved[hash] = bytes;
    }

    /// <summary>The manifest's UTF-8 bytes. A cache miss reads storage and blocks: hot callers hit the plan caches first.</summary>
    public Result<byte[]> Read(string hash)
    {
        if (TryLocal(hash, out var local))
            return local;
        if (store is null)
            return Missing(hash);
        logger.LogDebug("Manifest {ManifestHash} is not cached; reading it from storage", hash);
        return ReadStoredAsync(store, hash, CancellationToken.None).GetAwaiter().GetResult();
    }

    public async Task<Result<byte[]>> ReadAsync(string hash, CancellationToken ct)
    {
        if (TryLocal(hash, out var local))
            return local;
        if (store is null)
            return Missing(hash);
        return await ReadStoredAsync(store, hash, ct);
    }

    public async Task<Result<string>> TextAsync(string hash, CancellationToken ct) =>
        (await ReadAsync(hash, ct)).Map(b => Encoding.UTF8.GetString(b));

    public Result<Manifest> Parse(string hash) =>
        Read(hash).Bind(b => ManifestParser.Parse(b));

    /// <summary>Writes the manifest if it is still only in memory. Call before writing anything that references it.</summary>
    public async Task PersistAsync(string hash, CancellationToken ct)
    {
        if (store is null)
            return;
        byte[]? bytes;
        lock (_gate) _unsaved.TryGetValue(hash, out bytes);
        if (bytes is null)
            return;
        await _writes.WaitAsync(ct);
        try
        {
            await store.WriteAsync(StorageLayout.ManifestKey(hash), bytes, ct);
            lock (_gate)
            {
                if (_unsaved.TryGetValue(hash, out var current) && ReferenceEquals(current, bytes))
                    _unsaved.Remove(hash);
            }

            _cache.Set(hash, bytes);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>Deletes the stored manifest once no version or CI build has it. Serialized with writes, so one put back meanwhile is written again.</summary>
    public async Task DeleteIfUnusedAsync(string hash, CancellationToken ct)
    {
        await _writes.WaitAsync(ct);
        try
        {
            lock (_gate)
            {
                if (InUse(hash) || (store is not null && _unsaved.ContainsKey(hash)))
                    return;
                _unsaved.Remove(hash);
            }

            _cache.Remove(hash);
            if (store is not null)
                await store.DeleteAsync(StorageLayout.ManifestKey(hash), ct);
        }
        finally
        {
            _writes.Release();
        }
    }

    /// <summary>The manifest's <c>codeHash</c>, read without parsing the rest.</summary>
    public static string? CodeHashOf(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            return null;
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("codeHash"u8))
                return reader.Read() && reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            reader.Read();
            reader.Skip();
        }

        return null;
    }

    public static string? CodeHashOf(string text) => CodeHashOf(Encoding.UTF8.GetBytes(text));

    private bool InUse(string hash) =>
        versions.List().Any(v => v.ManifestHash == hash) || builds.List().Any(b => b.ManifestHash == hash);

    private bool TryLocal(string hash, out byte[] bytes)
    {
        lock (_gate)
        {
            if (_unsaved.TryGetValue(hash, out var unsaved))
            {
                bytes = unsaved;
                return true;
            }
        }

        if (_cache.TryGet(hash, out var cached))
        {
            bytes = cached;
            return true;
        }

        bytes = [];
        return false;
    }

    private async Task<Result<byte[]>> ReadStoredAsync(ISnapshotStore snapshots, string hash, CancellationToken ct)
    {
        byte[]? bytes;
        try
        {
            bytes = await snapshots.TryReadAsync(StorageLayout.ManifestKey(hash), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not read manifest {ManifestHash} from storage", hash);
            return new UnavailableProblem(ex, "Manifest '{0}' could not be read from storage.", hash);
        }

        if (bytes is null)
            return Missing(hash);
        _cache.Set(hash, bytes);
        return bytes;
    }

    private static Result<byte[]> Missing(string hash) =>
        new NotFoundProblem("Manifest '{0}' is not in storage.", hash);
}
