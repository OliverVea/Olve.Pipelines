using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Olve.Pipelines.UnitTests.Scheduling;

namespace Olve.Pipelines.UnitTests.Http;

/// <summary>
/// Responses discriminated on a field they always had, over HTTP: the tag keeps its name and values, and a variant
/// carries only its own fields, so clients reading the old flat shape see a missing key where a null was.
/// </summary>
public class TaggedResponseTests
{
    private static string[] Keys(JsonNode? node) => [.. node!.AsObject().Select(p => p.Key).Order(StringComparer.Ordinal)];

    // Catches: a run start answered without its `outcome` tag, or with the queued variant's shape.
    [Test]
    public async Task AStartedRun_IsTaggedStarted_AndCarriesTheRun()
    {
        await using var host = await AppHost.StartAsync();

        using var response = await host.Client.PostAsync($"/api/pipelines/{host.Pipeline.Id.Value.Value}/runs",
            new StringContent(SchedulerScenario.Input(), Encoding.UTF8, "application/json"));
        var start = JsonNode.Parse(await response.Content.ReadAsStringAsync());

        await Assert.That(Keys(start)).IsEquivalentTo(["outcome", "run"]);
        await Assert.That(start!["outcome"]!.GetValue<string>()).IsEqualTo("started");
        await Assert.That(start["run"]!["number"]!.GetValue<int>()).IsEqualTo(1);
    }

    // Catches: a history entry losing its `change` tag, or carrying the other change's fields.
    [Test]
    public async Task TheAvailabilityHistory_TagsEachEntry_WithOnlyItsOwnFields()
    {
        await using var host = await AppHost.StartAsync();
        var pipeline = $"/api/pipelines/{host.Pipeline.Id.Value.Value}";

        (await host.Client.PostAsJsonAsync($"{pipeline}/disable", new JsonObject { ["reason"] = "Router upgrade" })).EnsureSuccessStatusCode();
        (await host.Client.PostAsJsonAsync($"{pipeline}/enable", new JsonObject())).EnsureSuccessStatusCode();
        var items = JsonNode.Parse(await host.Client.GetStringAsync($"{pipeline}/availability"))!["items"]!.AsArray();

        await Assert.That(items.Select(i => i!["change"]!.GetValue<string>())).IsEquivalentTo(["enabled", "disabled"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(Keys(items[0])).IsEquivalentTo(["at", "by", "change", "id", "skippedCount"]);
        await Assert.That(Keys(items[1])).IsEquivalentTo(["at", "by", "change", "enableAt", "id", "reason"]);
        await Assert.That(items[1]!["reason"]!.GetValue<string>()).IsEqualTo("Router upgrade");
        await Assert.That(items[1]!["enableAt"]).IsNull();
    }
}
