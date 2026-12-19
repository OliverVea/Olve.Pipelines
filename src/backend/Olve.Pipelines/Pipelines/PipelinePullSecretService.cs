using System.Text;
using System.Text.Json;
using Olve.Pipelines.Kubernetes;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Versions;

namespace Olve.Pipelines.Pipelines;

/// <summary>
/// Keeps a pipeline's image pull Secret (<see cref="PipelineSecrets.PullName"/>) in step with the active version's
/// <c>imagePull</c> mapping and the pipeline's secret values: one <c>auths</c> entry per mapped host whose secrets are
/// set, and no Secret when there is none. Values are read and written server-side and never returned or logged.
/// Singleton: syncs of one pipeline run one at a time, each reading the current state, so the last one wins.
/// </summary>
public class PipelinePullSecretService(
    PipelineService pipelines,
    PipelineActivationService activations,
    RunPlanCache plans,
    IServiceProvider services,
    ILogger<PipelinePullSecretService> logger)
{
    public const string SecretType = "kubernetes.io/dockerconfigjson";
    public const string DataKey = ".dockerconfigjson";

    private readonly Lock _gate = new();
    private readonly Dictionary<Id<Pipeline>, SemaphoreSlim> _locks = [];

    /// <summary>Rebuilds the pull Secret. A failure is logged with the pipeline's name and never thrown.</summary>
    public async Task SyncAsync(Id<Pipeline> pipelineId, CancellationToken ct = default)
    {
        var name = pipelines.TryGet(pipelineId, out var pipeline) ? pipeline.Name : null;
        var gate = Lock(pipelineId);
        await gate.WaitAsync(ct);
        try
        {
            // No active version: nothing to sync, and a deleted pipeline's Secret goes with PipelineSecretService.DeleteAllAsync.
            if (!activations.TryGet(pipelineId, out var activation))
                return;
            if (ImagePull(activation) is not { } mapping)
            {
                logger.LogWarning("Not syncing the image pull Secret of pipeline '{PipelineName}' ({PipelineId}): its active version's manifest can't be read",
                    name, pipelineId);
                return;
            }

            var client = services.GetRequiredService<IKubernetesClient>();
            var ns = services.GetRequiredService<KubernetesOptions>().Namespace;
            var secretName = PipelineSecrets.PullName(pipelineId);
            var values = mapping.Count == 0 ? null : await client.GetSecretAsync(ns, PipelineSecrets.Name(pipelineId), ct);
            var hosts = Entries(mapping, values ?? []);
            if (hosts.Count == 0)
            {
                await client.DeleteSecretAsync(ns, secretName, ct);
                return;
            }

            await client.UpsertSecretAsync(ns, secretName, SecretType, new() { [DataKey] = DockerConfig(hosts) }, ct);
            logger.LogInformation("Synced image pull Secret {SecretName} of pipeline '{PipelineName}' ({PipelineId}) for {Hosts}",
                secretName, name, pipelineId, string.Join(", ", hosts.Keys));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("Could not sync the image pull Secret of pipeline '{PipelineName}' ({PipelineId}): {Error}", name, pipelineId, ex.Message);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>The active version's mapping (empty when it has none); null when its manifest can't be read.</summary>
    private IReadOnlyDictionary<string, ImagePullCredential>? ImagePull(PipelineActivation activation)
    {
        var versionId = activation switch
        {
            PipelineActivation.Active a => a.VersionId,
            PipelineActivation.Draining d => d.ToVersionId,
            _ => throw new InvalidOperationException("Unknown activation."),
        };
        return plans.Get(versionId).TryPickProblems(out _, out var plan)
            ? null
            : plan.Manifest.ImagePull ?? new Dictionary<string, ImagePullCredential>();
    }

    /// <summary>The hosts whose secrets are all set, with their username and password.</summary>
    internal static SortedDictionary<string, (string Username, string Password)> Entries(
        IReadOnlyDictionary<string, ImagePullCredential> mapping, IReadOnlyDictionary<string, string> values)
    {
        var entries = new SortedDictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var (host, credential) in mapping)
        {
            var username = credential.UsernameSecret is { } user ? values.GetValueOrDefault(user) : credential.Username;
            if (string.IsNullOrEmpty(username) || values.GetValueOrDefault(credential.PasswordSecret) is not { Length: > 0 } password)
                continue;
            entries[host] = (username, password);
        }
        return entries;
    }

    internal static string DockerConfig(IReadOnlyDictionary<string, (string Username, string Password)> hosts)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteStartObject("auths");
            foreach (var (host, (username, password)) in hosts)
            {
                w.WriteStartObject(host);
                w.WriteString("username", username);
                w.WriteString("password", password);
                w.WriteString("auth", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")));
                w.WriteEndObject();
            }
            w.WriteEndObject();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private SemaphoreSlim Lock(Id<Pipeline> pipelineId)
    {
        lock (_gate)
        {
            if (!_locks.TryGetValue(pipelineId, out var gate))
                _locks[pipelineId] = gate = new SemaphoreSlim(1, 1);
            return gate;
        }
    }
}

/// <summary>Syncs every pipeline's image pull Secret once at startup, so a sync that failed is put right without waiting for a change.</summary>
public class PipelinePullSecretSweep(EntityStore<Pipeline> pipelines, PipelinePullSecretService pullSecrets) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        foreach (var pipeline in pipelines.List())
            await pullSecrets.SyncAsync(pipeline.Id, ct);
    }
}
