using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Kubernetes;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Sync;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Pipelines.UnitTests.Scheduling;
using Olve.Results.TUnit;

namespace Olve.Pipelines.UnitTests;

public class PipelineSecretServiceTests
{
    private sealed record Fixture(SchedulerScenario S, PipelineSecretCopyServiceTests.FakeSecrets K8s, PipelineSecretService Service,
        PipelinePullSecretService PullSecrets, CapturingLogger PullLog);

    internal sealed class CapturingLogger : ILogger<PipelinePullSecretService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception) + (exception is null ? "" : "\n" + exception));
    }

    private static Fixture Create(bool kubernetes = true, string? manifest = null)
    {
        var s = new SchedulerScenario(manifest ?? SchedulerScenario.Mutated(root =>
        {
            ManifestFixture.Step(root, "build")["secrets"] = new System.Text.Json.Nodes.JsonArray("REGISTRY");
            root["secrets"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["name"] = "REGISTRY", ["description"] = "registry creds" });
        }));
        var bindings = new PipelineConfigBindingService(new EntityStore<PipelineConfigBinding>([]), new IdProvider(), TimeProvider.System);
        TestRunDomain.Pick(bindings.Create(s.Pipeline.Id, "o/r", "main", ".pipelines", "GITHUB_TOKEN"));

        var k8s = new PipelineSecretCopyServiceTests.FakeSecrets();
        var services = new ServiceCollection();
        services.AddSingleton(new KubernetesOptions("runners"));
        if (kubernetes)
            services.AddSingleton<IKubernetesClient>(k8s);
        else
            services.AddSingleton<IKubernetesClient>(_ => throw new InvalidOperationException("Kubernetes is not configured."));

        var sp = services.BuildServiceProvider();
        var pullLog = new CapturingLogger();
        var pullSecrets = new PipelinePullSecretService(s.D.PipelineService, s.D.ActivationService, s.D.Plans, sp, pullLog);
        var service = new PipelineSecretService(new PipelineSecretEvents(), s.D.PipelineService, bindings, s.D.ActivationService, s.D.Plans, s.D.ConfigSnapshots,
            s.D.SecretExpiryService, pullSecrets, sp, NullLogger<PipelineSecretService>.Instance);
        return new Fixture(s, k8s, service, pullSecrets, pullLog);
    }

    [Test]
    public async Task List_UnionsDeclaredAndSetSecrets_WithUsersAndState()
    {
        var f = Create();
        f.K8s.Secrets[PipelineSecrets.Name(f.S.Pipeline.Id)] = new() { ["REGISTRY"] = "x", ["LEFTOVER"] = "y" };

        var secrets = TestRunDomain.Pick(await f.Service.ListAsync(f.S.Pipeline.Id));

        await Assert.That(secrets.Select(x => x.Name)).Contains("LEFTOVER");
        var registry = secrets.Single(x => x.Name == "REGISTRY");
        await Assert.That(registry.DeclaredBy).IsEquivalentTo(["build"]);
        await Assert.That(registry.Description).IsEqualTo("registry creds");
        await Assert.That(registry.IsSet).IsTrue();
        await Assert.That(secrets.Single(x => x.Name == "GITHUB_TOKEN").DeclaredBy).Contains("binding");
        await Assert.That(secrets.Single(x => x.Name == "GITHUB_TOKEN").IsSet).IsFalse();
        await Assert.That(secrets.Single(x => x.Name == "LEFTOVER").DeclaredBy).IsEmpty();
    }

    [Test]
    public async Task ASecretTheConfigCanReference_IsNeededOnlyWhereItDoes()
    {
        var f = Create(manifest: Configs.ConfigManifests.Text());
        var secret = Configs.ConfigManifests.Secret;

        TestRunDomain.Pick(f.S.D.ConfigSnapshots.Add(f.S.Pipeline.Id, "auth: { mode: none }\ntarget: { host: h }\n", "dev"));
        var unused = TestRunDomain.Pick(await f.Service.ListAsync(f.S.Pipeline.Id)).Single(x => x.Name == secret);
        TestRunDomain.Pick(f.S.D.ConfigSnapshots.Add(f.S.Pipeline.Id,
            $"auth: {{ mode: dex, clientId: c, clientSecret: {{ secret: {secret} }} }}\ntarget: {{ host: h }}\n", "dev"));
        var used = TestRunDomain.Pick(await f.Service.ListAsync(f.S.Pipeline.Id)).Single(x => x.Name == secret);

        await Assert.That(unused.DeclaredBy).IsEquivalentTo(["hello"]);
        await Assert.That(unused.Needed).IsFalse();
        await Assert.That(used.Needed).IsTrue();
    }

    [Test]
    public async Task AStepSecret_IsNeeded_AndAnUndeclaredOneIsNot()
    {
        var f = Create();
        f.K8s.Secrets[PipelineSecrets.Name(f.S.Pipeline.Id)] = new() { ["LEFTOVER"] = "y" };

        var secrets = TestRunDomain.Pick(await f.Service.ListAsync(f.S.Pipeline.Id));

        await Assert.That(secrets.Single(x => x.Name == "REGISTRY").Needed).IsTrue();
        await Assert.That(secrets.Single(x => x.Name == "LEFTOVER").Needed).IsFalse();
    }

    [Test]
    public async Task WithoutKubernetes_ListReportsUnknown_AndChangesFailCleanly()
    {
        var f = Create(kubernetes: false);

        var secrets = TestRunDomain.Pick(await f.Service.ListAsync(f.S.Pipeline.Id));

        await Assert.That(secrets.Select(x => x.Name)).Contains("REGISTRY");
        await Assert.That(secrets.Select(x => x.Name)).Contains("GITHUB_TOKEN");
        await Assert.That(secrets.All(x => x.IsSet is null)).IsTrue();
        await (await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "v")).Problems.IsSingle<UnavailableProblem>("Kubernetes is not configured or unreachable; pipeline secrets cannot be changed.");
    }

    private static void RaceOnce(Fixture f, Action write)
    {
        var raced = false;
        f.K8s.AfterRead = () =>
        {
            if (raced)
                return;
            raced = true;
            write();
        };
    }

    // Catches: a first set that lost the create race dropping its value, the bug of two parallel PUTs on a new pipeline.
    [Test]
    public async Task Set_ThatLosesTheRaceToCreateTheSecret_KeepsBothValues()
    {
        var f = Create();
        var name = PipelineSecrets.Name(f.S.Pipeline.Id);
        RaceOnce(f, () => f.K8s.CreateSecretAsync("runners", name, new() { ["OTHER"] = "theirs" }).GetAwaiter().GetResult());

        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "MINE", "ours")).Succeeded();

        await Assert.That(f.K8s.Secrets[name]).IsEquivalentTo(new Dictionary<string, string> { ["OTHER"] = "theirs", ["MINE"] = "ours" });
    }

    [Test]
    public async Task Set_OverAConcurrentWriteOfAnotherKey_KeepsBothValues()
    {
        var f = Create();
        var name = PipelineSecrets.Name(f.S.Pipeline.Id);
        f.K8s.Secrets[name] = new() { ["FIRST"] = "1" };
        RaceOnce(f, () => f.K8s.UpdateSecretAsync("runners", name, new() { ["FIRST"] = "1", ["OTHER"] = "theirs" }).GetAwaiter().GetResult());

        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "MINE", "ours")).Succeeded();

        await Assert.That(f.K8s.Secrets[name]).IsEquivalentTo(new Dictionary<string, string> { ["FIRST"] = "1", ["OTHER"] = "theirs", ["MINE"] = "ours" });
    }

    // Catches: removing the last key deleting a value another writer just added.
    [Test]
    public async Task Delete_OfTheLastKey_KeepsAValueSetMeanwhile()
    {
        var f = Create();
        var name = PipelineSecrets.Name(f.S.Pipeline.Id);
        f.K8s.Secrets[name] = new() { ["ONLY"] = "1" };
        RaceOnce(f, () => f.K8s.UpdateSecretAsync("runners", name, new() { ["ONLY"] = "1", ["OTHER"] = "theirs" }).GetAwaiter().GetResult());

        await Assert.That(await f.Service.DeleteAsync(f.S.Pipeline.Id, "ONLY")).Succeeded();

        await Assert.That(f.K8s.Secrets[name]).IsEquivalentTo(new Dictionary<string, string> { ["OTHER"] = "theirs" });
    }

    [Test]
    public async Task AnExpiry_IsListedWithTheValue_AndGoesWhenTheValueIsSetWithoutOneOrDeleted()
    {
        var f = Create();
        var at = new DateTimeOffset(2027, 1, 25, 0, 0, 0, TimeSpan.Zero);
        DateTimeOffset? Listed() => TestRunDomain.Pick(f.Service.ListAsync(f.S.Pipeline.Id).GetAwaiter().GetResult())
            .Single(s => s.Name == "REGISTRY").ExpiresAt;

        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "v1", at)).Succeeded();
        await Assert.That(Listed()).IsEqualTo(at);

        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "v2")).Succeeded();
        await Assert.That(Listed()).IsNull();

        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "v3", at)).Succeeded();
        await Assert.That(await f.Service.DeleteAsync(f.S.Pipeline.Id, "REGISTRY")).Succeeded();
        await Assert.That(Listed()).IsNull();
    }

    [Test]
    public async Task Delete_OfTheLastKey_RemovesTheSecret()
    {
        var f = Create();
        var name = PipelineSecrets.Name(f.S.Pipeline.Id);
        f.K8s.Secrets[name] = new() { ["ONLY"] = "1" };

        await Assert.That(await f.Service.DeleteAsync(f.S.Pipeline.Id, "ONLY")).Succeeded();

        await Assert.That(f.K8s.Secrets.ContainsKey(name)).IsFalse();
    }

    // Writers that never stop leave no version to write at: the caller is told, nothing is silently dropped.
    [Test]
    public async Task Set_UnderEndlessConcurrentWrites_FailsWithAConflict()
    {
        var f = Create();
        var name = PipelineSecrets.Name(f.S.Pipeline.Id);
        f.K8s.Secrets[name] = new() { ["FIRST"] = "1" };
        f.K8s.AfterRead = () => f.K8s.UpdateSecretAsync("runners", name, new() { ["FIRST"] = "1" }).GetAwaiter().GetResult();

        var result = await f.Service.SetAsync(f.S.Pipeline.Id, "MINE", "ours");

        await Assert.That(result.TryPickProblems(out var problems) ? problems.Single().FormattedMessage : "").IsEqualTo($"Secret '{name}' kept changing under concurrent writes; try again.");
    }

    [Test]
    public async Task DeleteAll_RemovesThePipelinesSecret()
    {
        var f = Create();
        var name = PipelineSecrets.Name(f.S.Pipeline.Id);
        f.K8s.Secrets[name] = new() { ["REGISTRY"] = "x" };

        await f.Service.DeleteAllAsync(f.S.Pipeline.Id);

        await Assert.That(f.K8s.Secrets.ContainsKey(name)).IsFalse();
    }

    // Catches: a deleted pipeline's secret values left in the cluster for good; retention only sweeps URL Secrets.
    [Test]
    public async Task DeletingAPipeline_DeletesItsSecret()
    {
        var f = Create();
        var name = PipelineSecrets.Name(f.S.Pipeline.Id);
        f.K8s.Secrets[name] = new() { ["REGISTRY"] = "x" };
        var services = new ServiceCollection().AddSingleton(f.Service).BuildServiceProvider();
        await Assert.That(new PipelineSecretEventRegistration(f.S.D.PipelineEvents, services).Run()).Succeeded();

        await Assert.That(f.S.D.PipelineService.Delete(f.S.Pipeline.Id)).Succeeded();

        await Assert.That(f.K8s.Secrets.ContainsKey(name)).IsFalse();
    }

    /// <summary>The fixture with registry.ovea.pro pulled with a literal username and ghcr.io with a secret one.</summary>
    private static string ImagePullManifest() => SchedulerScenario.Mutated(root =>
    {
        foreach (var name in (string[])["REGISTRY", "GHCR_USER", "GHCR_TOKEN"])
            root["secrets"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["name"] = name, ["description"] = "" });
        root["imagePull"] = System.Text.Json.Nodes.JsonNode.Parse("""
            {
              "registry.ovea.pro": { "username": "olve-trains", "password": { "secret": "REGISTRY" } },
              "ghcr.io": { "username": { "secret": "GHCR_USER" }, "password": { "secret": "GHCR_TOKEN" } }
            }
            """);
    });

    private static string? PullConfig(Fixture f) =>
        f.K8s.Secrets.GetValueOrDefault(PipelineSecrets.PullName(f.S.Pipeline.Id))?[PipelinePullSecretService.DataKey];

    // Catches: a pull Secret that isn't a dockerconfigjson (the kubelet ignores it), an entry for a host whose secrets
    // aren't all set, or a Secret left behind once nothing completes an entry.
    [Test]
    public async Task SettingASecret_WritesAPullEntryForEachHostWhoseSecretsAreSet_AndDeletingItRemovesThem()
    {
        var f = Create(manifest: ImagePullManifest());
        var pull = PipelineSecrets.PullName(f.S.Pipeline.Id);

        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "reg-pw")).Succeeded();
        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "GHCR_TOKEN", "gh-pw")).Succeeded();
        var oneHost = PullConfig(f);
        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "GHCR_USER", "oliver")).Succeeded();
        var bothHosts = PullConfig(f);
        await Assert.That(await f.Service.DeleteAsync(f.S.Pipeline.Id, "REGISTRY")).Succeeded();
        await Assert.That(await f.Service.DeleteAsync(f.S.Pipeline.Id, "GHCR_TOKEN")).Succeeded();

        await Assert.That(oneHost).IsEqualTo("""{"auths":{"registry.ovea.pro":{"username":"olve-trains","password":"reg-pw","auth":"b2x2ZS10cmFpbnM6cmVnLXB3"}}}""");
        await Assert.That(bothHosts).IsEqualTo("""{"auths":{"ghcr.io":{"username":"oliver","password":"gh-pw","auth":"b2xpdmVyOmdoLXB3"},"registry.ovea.pro":{"username":"olve-trains","password":"reg-pw","auth":"b2x2ZS10cmFpbnM6cmVnLXB3"}}}""");
        await Assert.That(f.K8s.Secrets.ContainsKey(pull)).IsFalse();
    }

    [Test]
    public async Task APullSecret_IsWrittenAsADockerConfigJsonSecret()
    {
        var f = Create(manifest: ImagePullManifest());

        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "reg-pw")).Succeeded();

        await Assert.That(f.K8s.Types[PipelineSecrets.PullName(f.S.Pipeline.Id)]).IsEqualTo("kubernetes.io/dockerconfigjson");
    }

    // Catches: a version that drops (or adds) a host leaving the old pull Secret in place.
    [Test]
    public async Task ActivatingAVersionWithoutImagePull_RemovesThePullSecret_OnTheNextSync()
    {
        var f = Create(manifest: ImagePullManifest());
        await Assert.That(await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "reg-pw")).Succeeded();
        var plain = f.S.AddVersion(SchedulerScenario.Mutated(root =>
            root["secrets"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["name"] = "REGISTRY", ["description"] = "" })));

        TestRunDomain.Pick(f.S.D.Switches.Switch(f.S.Pipeline.Id, plain.Id));
        await f.PullSecrets.SyncAsync(f.S.Pipeline.Id);

        await Assert.That(f.K8s.Secrets.ContainsKey(PipelineSecrets.PullName(f.S.Pipeline.Id))).IsFalse();
    }

    // Catches: a sync before a pipeline has an active version (a sweep, a secret set first) deleting its pull Secret.
    [Test]
    public async Task APipelineWithoutAnActiveVersion_KeepsItsPullSecret()
    {
        var f = Create(manifest: ImagePullManifest());
        var other = f.S.D.CreatePipeline("no-version-yet");
        var pull = PipelineSecrets.PullName(other.Id);
        f.K8s.Secrets[pull] = new() { [PipelinePullSecretService.DataKey] = "{}" };

        await f.PullSecrets.SyncAsync(other.Id);

        await Assert.That(f.K8s.Secrets.ContainsKey(pull)).IsTrue();
    }

    [Test]
    public async Task ImagePullSecrets_AreListedAsUsedByTheirHost()
    {
        var f = Create(manifest: ImagePullManifest());

        var secrets = TestRunDomain.Pick(await f.Service.ListAsync(f.S.Pipeline.Id));

        await Assert.That(secrets.Single(x => x.Name == "GHCR_USER").DeclaredBy).IsEquivalentTo(["imagePull:ghcr.io"]);
        await Assert.That(secrets.Single(x => x.Name == "REGISTRY").Needed).IsTrue();
    }

    // Catches: a failed sync failing the secret change, or a value or the base64 auth reaching the log.
    [Test]
    public async Task AFailedSync_LeavesTheSecretChangeDone_AndLogsThePipelineButNoValue()
    {
        var f = Create(manifest: ImagePullManifest());
        f.K8s.Secrets[PipelineSecrets.PullName(f.S.Pipeline.Id)] = new() { ["leftover"] = "x" };

        var result = await f.Service.SetAsync(f.S.Pipeline.Id, "REGISTRY", "reg-pw");

        await Assert.That(result).Succeeded();
        var log = string.Join("\n", f.PullLog.Messages);
        await Assert.That(log).Contains("Could not sync the image pull Secret of pipeline 'olve-pipelines'");
        await Assert.That(log).DoesNotContain("reg-pw");
        await Assert.That(log).DoesNotContain("b2x2ZS10cmFpbnM6cmVnLXB3");
    }
}
