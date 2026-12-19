using Olve.Pipelines.Jobs;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Results.TUnit;

namespace Olve.Pipelines.UnitTests.Harness;

public class StepImagesTests
{
    private const string Digest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static StepDescriptor Step(string? image, string? imageFrom) =>
        new("test", "", "custom", image, new Dictionary<string, InputType>(), new Dictionary<string, Mapping>(), null, [], null, null, null, null)
        { ImageFrom = imageFrom };

    private static string Build(string fields) => "{\"build\":{" + fields + "}}";

    public static IEnumerable<(string Name, string Input, string Expected)> Resolved() =>
    [
        ("tag and digest", Build($$"""
            "repository":"registry.ovea.pro/olve-trains-build","tag":"src-1a2b","digest":"{{Digest}}"
            """), $"registry.ovea.pro/olve-trains-build:src-1a2b@{Digest}"),
        ("tag that is not a tag", Build($$"""
            "repository":"ghcr.io/o/x","tag":"-bad tag","digest":"{{Digest}}"
            """), $"ghcr.io/o/x@{Digest}"),
        ("no tag", Build($$"""
            "repository":"ghcr.io/o/x","digest":"{{Digest}}"
            """), $"ghcr.io/o/x@{Digest}"),
    ];

    [Test]
    [MethodDataSource(nameof(Resolved))]
    public async Task ImageFrom_ResolvesToTheRepositoryPinnedByDigest(string name, string input, string expected)
    {
        await Assert.That(StepImages.Resolve(Step(null, "build"), input)).SucceededAndValue(v => v.IsEqualTo(expected));
    }

    public static IEnumerable<(string Name, string Input, string Message)> Refused() =>
    [
        ("no such input", """{"other":{}}""", "input 'build' of step 'test' is not an image"),
        ("not an object", """{"build":"ghcr.io/o/x"}""", "input 'build' of step 'test' is not an image"),
        ("no digest", Build("\"repository\":\"ghcr.io/o/x\",\"tag\":\"v1\""), "input 'build' of step 'test' has no sha256 digest"),
        ("digest not sha256", Build("\"repository\":\"ghcr.io/o/x\",\"tag\":\"v1\",\"digest\":\"sha256:ABC\""), "input 'build' of step 'test' has no sha256 digest"),
        ("no repository", Build($$"""
            "repository":"","tag":"v1","digest":"{{Digest}}"
            """), "input 'build' of step 'test' has no repository"),
    ];

    [Test]
    [MethodDataSource(nameof(Refused))]
    public async Task ImageFrom_RefusesAnInputThatIsNotAPinnedImage(string name, string input, string message)
    {
        await StepImages.Resolve(Step(null, "build"), input).Problems.IsSingle<ResultProblem>(message);
    }

    [Test]
    public async Task AFixedImage_IsUsedAsWritten_WhateverTheInput()
    {
        await Assert.That(StepImages.Resolve(Step("alpine:3.22", null), "not json")).SucceededAndValue(v => v.IsEqualTo("alpine:3.22"));
    }
}
