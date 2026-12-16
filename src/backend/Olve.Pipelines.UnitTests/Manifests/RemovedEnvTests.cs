using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Manifests;

namespace Olve.Pipelines.UnitTests.Manifests;

/// <summary>
/// `env` on a step was removed; versions stored before then still carry it (and old SDKs may still emit it), and runs
/// re-parse their version's manifest, so it must keep parsing and validating, ignored, whatever its value.
/// </summary>
public class RemovedEnvTests
{
    // Catches: a stored version with `env` no longer parsing, which breaks every run and rollback on it.
    [Test]
    [Arguments("beta")]
    [Arguments("Not A Name")]
    [Arguments(1)]
    public async Task AStepWithEnv_StillParsesAndValidates_AsIfItHadNone(object value)
    {
        var withEnv = ManifestFixture.Mutate(r => ManifestFixture.Step(r, "deploy-beta")["env"] = value is int n ? JsonValue.Create(n) : JsonValue.Create((string)value));
        var without = ManifestFixture.Parse();

        var a = ManifestValidator.Validate(withEnv);
        var b = ManifestValidator.Validate(without);
        await Assert.That(a.Errors.Select(i => i.Message)).IsEquivalentTo(b.Errors.Select(i => i.Message));
        await Assert.That(a.Warnings.Select(i => i.Message)).IsEquivalentTo(b.Warnings.Select(i => i.Message));
    }
}
