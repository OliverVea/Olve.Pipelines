using System.Text.Json.Nodes;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.UnitTests.Http;
using Olve.Pipelines.UnitTests.Scheduling;

namespace Olve.Pipelines.UnitTests.Runs;

/// <summary>The run read endpoints over HTTP, on the real API wiring.</summary>
public class RunEndpointTests
{
    private const string Head = "0123456789abcdef0123456789abcdef01234567";

    // Catches: a field the run list serves and the run detail leaves null (pushSha was mapped on the summary only).
    [Test]
    public async Task APushRun_ShowsItsPushSha_InTheRunAndInTheList()
    {
        await using var host = await AppHost.StartAsync();
        var trigger = new RunTrigger(RunTriggerKind.Push, Origin: new RunOrigin(DateTimeOffset.UnixEpoch, "webhook", PushSha: Head));
        var run = TestRunDomain.Pick(host.Get<RunService>().Create(host.Pipeline.Id, host.Version.Id, "{}", trigger));
        var runs = $"/api/pipelines/{host.Pipeline.Id.Value.Value}/runs";

        var detail = JsonNode.Parse(await host.Client.GetStringAsync($"{runs}/{run.Number}"))!;
        var list = JsonNode.Parse(await host.Client.GetStringAsync(runs))!;

        await Assert.That(detail["pushSha"]?.GetValue<string>()).IsEqualTo(Head);
        await Assert.That(list["items"]![0]!["pushSha"]?.GetValue<string>()).IsEqualTo(Head);
    }
}
