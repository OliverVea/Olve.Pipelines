using System.Text;
using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Manifests;

namespace Olve.Pipelines.UnitTests.Manifests;

/// <summary>The self-deploy manifest (real `olve-dev describe` output) plus JSON mutation helpers.</summary>
internal static class ManifestFixture
{
    public static readonly string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Manifests", "Fixtures", "self-deploy.manifest.json");

    public static byte[] Bytes => File.ReadAllBytes(Path);

    public static string Text => Encoding.UTF8.GetString(Bytes);

    public static JsonObject Node() => JsonNode.Parse(Text)!.AsObject();

    public static Manifest Parse() => ParseNode(Node());

    public static Manifest ParseNode(JsonNode node)
    {
        if (!ManifestParser.TryParse(Encoding.UTF8.GetBytes(node.ToJsonString()), out var manifest, out var issues))
            throw new InvalidOperationException("fixture mutation does not parse: " + string.Join("; ", issues));
        return manifest;
    }

    public static Manifest Mutate(Action<JsonObject> mutate)
    {
        var node = Node();
        mutate(node);
        return ParseNode(node);
    }

    public static string Edit(Action<JsonObject> edit)
    {
        var node = Node();
        edit(node);
        return node.ToJsonString();
    }

    public static JsonNode CommitSchema() => new JsonObject
    {
        ["schema"] = new JsonObject
        {
            ["output"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["properties"] = new JsonObject
                {
                    ["repo"] = new JsonObject { ["type"] = "string" },
                    ["sha"] = new JsonObject { ["type"] = "string" },
                },
                ["required"] = new JsonArray("repo", "sha"),
            },
        },
    };

    /// <summary>Finds a step object by name (stages, nested when blocks, failure handlers).</summary>
    public static JsonObject Step(JsonObject root, string name) =>
        FindStep(root["stages"]!.AsArray(), name)
        ?? root["failureHandlers"]!.AsArray().Select(fh => fh!["step"]!.AsObject()).FirstOrDefault(s => (string?)s["name"] == name)
        ?? throw new InvalidOperationException($"no step '{name}' in fixture");

    private static JsonObject? FindStep(JsonArray stages, string name)
    {
        foreach (var stage in stages)
        {
            if (stage!["steps"] is JsonArray steps)
            {
                var hit = steps.Select(s => s!.AsObject()).FirstOrDefault(s => (string?)s["name"] == name);
                if (hit is not null) return hit;
            }
            if (stage["stages"] is JsonArray inner && FindStep(inner, name) is { } found) return found;
        }
        return null;
    }

    /// <summary>Gives build's output a field <c>x</c> of <paramref name="source"/> and maps <c>build.x{path}</c> into a deploy-beta input of <paramref name="target"/>.</summary>
    public static void MapField(JsonObject root, string source, string path, string target)
    {
        root["models"]!["BuildArtifact"]!["output"]!["properties"]!["x"] = JsonNode.Parse(source);
        MapInto(root, target, Ref("build.x" + path));
    }

    /// <summary>Maps an object with the given fields into a deploy-beta input of <paramref name="target"/>.</summary>
    public static void MapObject(JsonObject root, string target, JsonObject? fields = null) => MapInto(root, target, fields ?? new JsonObject());

    private static void MapInto(JsonObject root, string target, JsonNode mapping)
    {
        var deploy = Step(root, "deploy-beta");
        deploy["inputTypes"]!["x"] = new JsonObject { ["schema"] = new JsonObject { ["output"] = JsonNode.Parse(target) } };
        deploy["input"]!["x"] = mapping;
    }

    /// <summary>Adds CI: checkout, then build and test, the pipeline's own steps, on the pipeline's input model.</summary>
    public static void WithCi(JsonObject root)
    {
        JsonObject Stage(params string[] steps) => new() { ["steps"] = new JsonArray(steps.Select(n => Step(root, n).DeepClone()).ToArray()) };
        root["ci"] = new JsonObject
        {
            ["input"] = "DeployRequest",
            ["secrets"] = new JsonArray("GITHUB_TOKEN"),
            ["stages"] = new JsonArray(Stage("checkout"), Stage("build", "test")),
        };
    }

    /// <summary>Gives <c>BuildArtifact</c> a pushed image's shape (required string repository, tag, digest) and runs deploy-beta in it.</summary>
    public static void ImageFromBuild(JsonObject root)
    {
        var output = root["models"]!["BuildArtifact"]!["output"]!.AsObject();
        foreach (var field in (string[])["repository", "tag", "digest"])
        {
            output["properties"]![field] = new JsonObject { ["type"] = "string" };
            output["required"]!.AsArray().Add(field);
        }
        Step(root, "deploy-beta").ReplaceImageWith("artifact");
    }

    /// <summary>Pulls images from <paramref name="host"/> with the declared GITHUB_TOKEN (or <paramref name="password"/>) as password.</summary>
    public static void ImagePull(JsonObject root, string host = "registry.ovea.pro", JsonNode? username = null, string password = "GITHUB_TOKEN") =>
        root["imagePull"] = new JsonObject
        {
            [host] = new JsonObject { ["username"] = username ?? "olve", ["password"] = new JsonObject { ["secret"] = password } },
        };

    /// <summary>The step runs in the image its input <paramref name="key"/> names instead of a fixed image.</summary>
    public static void ReplaceImageWith(this JsonObject step, string key)
    {
        step.Remove("image");
        step["imageFrom"] = key;
    }

    public static JsonObject CiStep(JsonObject root, string name) =>
        root["ci"]!["stages"]!.AsArray().SelectMany(s => s!["steps"]!.AsArray()).Single(s => (string?)s!["name"] == name)!.AsObject();

    public static JsonNode Ref(string r) => new JsonObject { ["ref"] = r };

    public static JsonNode Const(JsonNode? v) => new JsonObject { ["const"] = v };

    public static JsonNode StringSchema() => new JsonObject { ["schema"] = new JsonObject { ["output"] = new JsonObject { ["type"] = "string" } } };

    public static JsonNode ModelType(string model, bool optional = false) => new JsonObject { ["model"] = model, ["optional"] = optional };

    public static JsonNode CellsType(string model, bool optional = false) => new JsonObject { ["model"] = model, ["optional"] = optional, ["cells"] = true };

    /// <summary>A matrix: <c>os</c> × <c>arch</c> unless <paramref name="axes"/> says otherwise.</summary>
    public static JsonObject Matrix(string failure = "keepRunning", long? maxParallel = null, JsonArray? exclude = null, params (string Name, string[] Values)[] axes)
    {
        if (axes.Length == 0) axes = [("os", ["linux", "windows"]), ("arch", ["x64", "arm64"])];
        var matrix = new JsonObject
        {
            ["axes"] = new JsonArray(axes.Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["values"] = new JsonArray(a.Values.Select(v => (JsonNode)v).ToArray()) }).ToArray()),
            ["failure"] = new JsonObject { ["kind"] = failure },
        };
        if (exclude is not null) matrix["exclude"] = exclude;
        if (maxParallel is { } n) matrix["maxParallel"] = n;
        return matrix;
    }

    /// <summary>Makes <c>build</c> a matrix step and every reader of it a <c>cells</c> input.</summary>
    public static void MatrixBuild(JsonObject root, JsonObject? matrix = null)
    {
        Step(root, "build")["matrix"] = matrix ?? Matrix();
        foreach (var reader in new[] { "deploy-beta", "deploy-prod", "publish-cli" })
            Step(root, reader)["inputTypes"]!["artifact"] = CellsType("BuildArtifact");
    }

    /// <summary>The same JSON with every object's keys in reverse order (for order-independence tests).</summary>
    public static JsonNode? ReverseKeys(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Reverse().Select(kv => KeyValuePair.Create(kv.Key, ReverseKeys(kv.Value)))),
        JsonArray a => new JsonArray(a.Select(ReverseKeys).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };
}

/// <summary>The <c>.pipelines-test</c> fixture manifest (real <c>olve-build</c> output): hello | count, echo | when mode=normal: last.</summary>
internal static class TestFixtureManifest
{
    public static readonly string Path = System.IO.Path.Combine(AppContext.BaseDirectory, "Manifests", "Fixtures", "test-fixture.manifest.json");

    public static string Text => File.ReadAllText(Path);

    public static Manifest Parse()
    {
        if (!ManifestParser.TryParse(File.ReadAllBytes(Path), out var manifest, out var issues))
            throw new InvalidOperationException("test fixture does not parse: " + string.Join("; ", issues));
        return manifest;
    }
}
