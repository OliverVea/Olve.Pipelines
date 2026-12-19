using System.Text.Json;

namespace Olve.Pipelines.Pipelines.Manifests;

/// <summary>
/// Writes manifest DTOs back to JSON in the manifest encoding (the inverse of <see cref="ManifestParser"/>).
/// Combine with <see cref="CanonicalJson"/> for canonical text and hashes; a parsed describe output
/// round-trips to its exact bytes.
/// </summary>
public static class ManifestWriter
{
    public static string ToCanonicalJson(Manifest manifest) => CanonicalJson.Serialize(ToElement(w => Write(w, manifest)));

    public static JsonElement ToElement(Manifest manifest) => ToElement(w => Write(w, manifest));

    public static JsonElement ToElement(StepDescriptor step) => ToElement(w => Write(w, step));

    public static JsonElement ToElement(ModelSchemas schemas) => ToElement(w => Write(w, schemas));

    public static JsonElement ToElement(Mapping mapping) => ToElement(w => Write(w, mapping));

    /// <summary>Builds a detached JsonElement with a Utf8JsonWriter (AOT-safe, no serializer).</summary>
    public static JsonElement ToElement(Action<Utf8JsonWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
            write(writer);
        using var doc = JsonDocument.Parse(stream.ToArray());
        return doc.RootElement.Clone();
    }

    public static void Write(Utf8JsonWriter w, Manifest m)
    {
        w.WriteStartObject();
        w.WriteString("apiVersion", m.ApiVersion);
        w.WriteString("name", m.Name);
        if (m.Description is not null) w.WriteString("description", m.Description);
        w.WriteString("input", m.Input);
        w.WriteStartObject("harness");
        w.WriteString("bun", m.Harness.Bun);
        w.WriteString("sdk", m.Harness.Sdk);
        w.WriteString("sdkHash", m.Harness.SdkHash);
        w.WriteEndObject();
        if (m.CodeHash is not null) w.WriteString("codeHash", m.CodeHash);
        w.WriteStartObject("models");
        foreach (var (name, schemas) in m.Models)
        {
            w.WritePropertyName(name);
            Write(w, schemas);
        }
        w.WriteEndObject();
        w.WriteStartArray("secrets");
        foreach (var s in m.Secrets)
        {
            w.WriteStartObject();
            w.WriteString("name", s.Name);
            w.WriteString("description", s.Description);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteStartArray("triggers");
        foreach (var t in m.Triggers) Write(w, t);
        w.WriteEndArray();
        w.WriteStartArray("stages");
        foreach (var s in m.Stages) Write(w, s);
        w.WriteEndArray();
        w.WriteStartArray("failureHandlers");
        foreach (var fh in m.FailureHandlers)
        {
            w.WriteStartObject();
            w.WritePropertyName("step");
            Write(w, fh.Step);
            if (fh.Steps is null) w.WriteNull("steps");
            else WriteStrings(w, "steps", fh.Steps);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (m.Config.Count > 0)
        {
            w.WriteStartArray("config");
            foreach (var c in m.Config) Write(w, c);
            w.WriteEndArray();
        }
        if (m.Retention is { } r)
        {
            w.WriteStartObject("retention");
            if (r.KeepLatestRuns is { } keep) w.WriteNumber("keepLatestRuns", keep);
            if (r.MinRunAgeDays is { } age) w.WriteNumber("minRunAgeDays", age);
            if (r.BuildGraceDays is { } grace) w.WriteNumber("buildGraceDays", grace);
            w.WriteEndObject();
        }
        if (m.Ci is { } ci)
        {
            w.WritePropertyName("ci");
            Write(w, ci);
        }
        if (m.ImagePull is { } imagePull)
        {
            w.WriteStartObject("imagePull");
            foreach (var (host, credential) in imagePull)
            {
                w.WriteStartObject(host);
                if (credential.UsernameSecret is { } usernameSecret) WriteSecretRef(w, "username", usernameSecret);
                else w.WriteString("username", credential.Username);
                WriteSecretRef(w, "password", credential.PasswordSecret);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    private static void WriteSecretRef(Utf8JsonWriter w, string name, string secret)
    {
        w.WriteStartObject(name);
        w.WriteString("secret", secret);
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, ManifestCi ci)
    {
        w.WriteStartObject();
        if (ci.Description is not null) w.WriteString("description", ci.Description);
        w.WriteString("input", ci.Input);
        WriteStrings(w, "secrets", ci.Secrets);
        w.WriteStartArray("stages");
        foreach (var s in ci.Stages) Write(w, s);
        w.WriteEndArray();
        if (ci.OnClose is { } onClose)
        {
            w.WritePropertyName("onClose");
            Write(w, onClose);
        }
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, ManifestConfigEntry c)
    {
        w.WriteStartObject();
        w.WriteString("name", c.Name);
        w.WriteString("description", c.Description);
        w.WriteBoolean("required", c.Required);
        w.WritePropertyName("schema");
        c.Schema.WriteTo(w);
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, ModelSchemas s)
    {
        w.WriteStartObject();
        w.WritePropertyName("output");
        s.Output.WriteTo(w);
        if (s.Input is { } input)
        {
            w.WritePropertyName("input");
            input.WriteTo(w);
        }
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, ManifestTrigger t)
    {
        w.WriteStartObject();
        switch (t)
        {
            case PushTrigger:
                w.WriteString("kind", "push");
                w.WriteString("name", PushTrigger.PushName);
                break;
            case PollTrigger p:
                w.WriteString("kind", "poll");
                w.WriteString("name", p.Name);
                w.WriteString("url", p.Url);
                w.WriteStartObject("headers");
                foreach (var (k, v) in p.Headers) w.WriteString(k, v);
                w.WriteEndObject();
                WriteStrings(w, "secrets", p.Secrets);
                w.WriteString("valuePath", p.ValuePath);
                w.WriteNumber("intervalSeconds", p.IntervalSeconds);
                break;
            case WebhookTrigger h:
                w.WriteString("kind", "webhook");
                w.WriteString("name", h.Name);
                w.WriteStartObject("verify");
                switch (h.Verify)
                {
                    case HmacSha256TriggerVerify hmac:
                        w.WriteString("scheme", "hmac-sha256");
                        w.WriteString("secret", hmac.Secret);
                        w.WriteString("header", hmac.Header);
                        w.WriteString("prefix", hmac.Prefix);
                        break;
                    case BearerTriggerVerify bearer:
                        w.WriteString("scheme", "bearer");
                        w.WriteString("secret", bearer.Secret);
                        break;
                }
                w.WriteEndObject();
                break;
        }
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, ManifestStage s)
    {
        w.WriteStartObject();
        switch (s)
        {
            case StepsStage ss:
                w.WriteStartArray("steps");
                foreach (var step in ss.Steps) Write(w, step);
                w.WriteEndArray();
                if (ss.SystemName is not null) w.WriteString("systemName", ss.SystemName);
                if (ss.DisplayName is not null) w.WriteString("displayName", ss.DisplayName);
                break;
            case WhenStage ws:
                w.WriteStartObject("when");
                foreach (var (field, values) in ws.When)
                {
                    w.WriteStartArray(field);
                    foreach (var v in values) v.WriteTo(w);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
                w.WriteStartArray("stages");
                foreach (var inner in ws.Stages) Write(w, inner);
                w.WriteEndArray();
                break;
            case SelectStage sel:
                w.WriteString("select", sel.Select);
                w.WriteString("discriminator", sel.Discriminator);
                w.WriteStartObject("cases");
                foreach (var (value, stages) in sel.Cases)
                {
                    w.WriteStartArray(value);
                    foreach (var inner in stages) Write(w, inner);
                    w.WriteEndArray();
                }
                w.WriteEndObject();
                break;
        }
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, StepDescriptor s)
    {
        w.WriteStartObject();
        w.WriteString("name", s.Name);
        w.WriteString("description", s.Description);
        w.WriteString("kind", s.Kind);
        if (s.Image is not null) w.WriteString("image", s.Image);
        if (s.ImageFrom is not null) w.WriteString("imageFrom", s.ImageFrom);
        w.WriteStartObject("inputTypes");
        foreach (var (key, type) in s.InputTypes)
        {
            w.WritePropertyName(key);
            Write(w, type);
        }
        w.WriteEndObject();
        w.WriteStartObject("input");
        foreach (var (key, mapping) in s.Input)
        {
            w.WritePropertyName(key);
            Write(w, mapping);
        }
        w.WriteEndObject();
        if (s.Output is null) w.WriteNull("output");
        else w.WriteString("output", s.Output);
        WriteStrings(w, "secrets", s.Secrets);
        if (s.HandlerHash is not null) w.WriteString("handlerHash", s.HandlerHash);
        if (s.TimeoutSeconds is { } timeout) w.WriteNumber("timeoutSeconds", timeout);
        if (s.Retries is { } retries) w.WriteNumber("retries", retries);
        if (s.Config is not null)
        {
            w.WriteStartObject("config");
            foreach (var (k, v) in s.Config)
            {
                w.WritePropertyName(k);
                v.WriteTo(w);
            }
            w.WriteEndObject();
        }
        if (s.ConfigEntries.Count > 0) WriteStrings(w, "configEntries", s.ConfigEntries);
        if (s.ClusterAccess) w.WriteBoolean("clusterAccess", true);
        if (s.NeverReused) w.WriteBoolean("reuse", false);
        WriteExternalInputs(w, s, model => model);
        if (s.Preflight) w.WriteBoolean("preflight", true);
        if (s.RollbackAction) w.WriteBoolean("rollback", true);
        if (s.Matrix is { } matrix)
        {
            w.WritePropertyName("matrix");
            Write(w, matrix);
        }
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, ManifestMatrix matrix)
    {
        w.WriteStartObject();
        w.WriteStartArray("axes");
        foreach (var axis in matrix.Axes)
        {
            w.WriteStartObject();
            w.WriteString("name", axis.Name);
            WriteStrings(w, "values", axis.Values);
            w.WriteEndObject();
        }
        w.WriteEndArray();
        if (matrix.Exclude is { } exclude)
        {
            w.WriteStartArray("exclude");
            foreach (var entry in exclude)
            {
                w.WriteStartObject();
                foreach (var (axis, value) in entry) w.WriteString(axis, value);
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        w.WriteStartObject("failure");
        w.WriteString("kind", matrix.Failure);
        w.WriteEndObject();
        if (matrix.MaxParallel is { } maxParallel) w.WriteNumber("maxParallel", maxParallel);
        w.WriteEndObject();
    }

    /// <summary>Writes <c>externalInputs</c> when the step has any; <paramref name="model"/> names each input's model.</summary>
    public static void WriteExternalInputs(Utf8JsonWriter w, StepDescriptor s, Func<string, string> model)
    {
        if (s.ExternalInputs.Count == 0) return;
        w.WriteStartObject("externalInputs");
        foreach (var (key, input) in s.ExternalInputs)
        {
            w.WriteStartObject(key);
            w.WriteString("model", model(input.Model));
            w.WriteString("title", input.Title);
            w.WriteString("description", input.Description);
            w.WriteStartArray("from");
            foreach (var source in input.From)
            {
                w.WriteStartObject();
                if (source is ExternalSource.Poll poll)
                {
                    w.WriteNumber("intervalSeconds", poll.IntervalSeconds);
                    w.WriteString("kind", source.Kind);
                    w.WriteString("url", poll.Url);
                    w.WriteString("valuePath", poll.ValuePath);
                }
                else
                {
                    w.WriteString("kind", source.Kind);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray();
            if (input.Link is { } link)
            {
                w.WriteStartObject("link");
                w.WriteString("input", link.Input);
                if (link.Path is not null) w.WriteString("path", link.Path);
                if (link.Label is not null) w.WriteString("label", link.Label);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, InputType t)
    {
        w.WriteStartObject();
        switch (t)
        {
            case ModelInputType m:
                w.WriteString("model", m.Model);
                w.WriteBoolean("optional", m.Optional);
                if (m.Cells) w.WriteBoolean("cells", true);
                break;
            case SchemaInputType s:
                w.WritePropertyName("schema");
                Write(w, s.Schema);
                break;
        }
        w.WriteEndObject();
    }

    public static void Write(Utf8JsonWriter w, Mapping m)
    {
        w.WriteStartObject();
        switch (m)
        {
            case RefMapping r:
                w.WriteString("ref", r.Ref);
                break;
            case ConstMapping c:
                w.WritePropertyName("const");
                c.Value.WriteTo(w);
                break;
            case ObjectMapping o:
                foreach (var (k, v) in o.Fields)
                {
                    w.WritePropertyName(k);
                    Write(w, v);
                }
                break;
        }
        w.WriteEndObject();
    }

    private static void WriteStrings(Utf8JsonWriter w, string name, IEnumerable<string> values)
    {
        w.WriteStartArray(name);
        foreach (var v in values) w.WriteStringValue(v);
        w.WriteEndArray();
    }
}
