using System.Text.Json;
using System.Text.RegularExpressions;
using Olve.Pipelines.Pipelines.Manifests;

namespace Olve.Pipelines.Jobs;

/// <summary>The image a step's Job runs in: its fixed <c>image</c>, or the image an <c>imageFrom</c> input names, pinned by digest.</summary>
public static partial class StepImages
{
    public static Result<string> Resolve(StepDescriptor step, string inputJson)
    {
        if (step.ImageFrom is null)
            return Fixed(step);
        try
        {
            using var doc = JsonDocument.Parse(inputJson);
            return Resolve(step, doc.RootElement);
        }
        catch (JsonException)
        {
            return new ResultProblem("the input of step '{0}' is not JSON", step.Name);
        }
    }

    public static Result<string> Resolve(StepDescriptor step, JsonElement input)
    {
        if (step.ImageFrom is not { } key)
            return Fixed(step);
        if (input.ValueKind != JsonValueKind.Object || !input.TryGetProperty(key, out var image) || image.ValueKind != JsonValueKind.Object)
            return new ResultProblem("input '{0}' of step '{1}' is not an image", key, step.Name);
        var digest = Text(image, "digest");
        if (digest is null || !DigestRegex().IsMatch(digest))
            return new ResultProblem("input '{0}' of step '{1}' has no sha256 digest", key, step.Name);
        var repository = Text(image, "repository");
        if (string.IsNullOrEmpty(repository))
            return new ResultProblem("input '{0}' of step '{1}' has no repository", key, step.Name);
        var tag = Text(image, "tag");
        return tag is not null && TagRegex().IsMatch(tag) ? $"{repository}:{tag}@{digest}" : $"{repository}@{digest}";
    }

    private static Result<string> Fixed(StepDescriptor step) =>
        step.Image is { } image ? image : new ResultProblem("step '{0}' has no image", step.Name);

    private static string? Text(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    [GeneratedRegex("^sha256:[0-9a-f]{64}$")]
    private static partial Regex DigestRegex();

    // The OCI distribution spec's tag grammar.
    [GeneratedRegex("^[A-Za-z0-9_][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex TagRegex();
}
