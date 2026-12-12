using Olve.Pipelines.Pipelines.Deployments;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.UnitTests.Manifests;
using Olve.Utilities.Paginations;
using Contract = Olve.Pipelines.Api;

namespace Olve.Pipelines.UnitTests.Deployments;

/// <summary>An environment's history in slices (offset and limit), its order, and the summary view.</summary>
public class DeploymentHistoryPagingTests
{
    private const string Input = """{"source":{"repo":"o/r","sha":"0123abc"},"image":{"repository":"r/app","tag":"t1","digest":"sha256:42"},"worker":{"repository":"r/w","tag":"t2","digest":"sha256:43"},"$config":{"tag":"x","digest":"y"}}""";

    private static TestRunDomain Setup(out Pipelines.Pipeline pipeline)
    {
        var d = new TestRunDomain().WireEvents();
        var manifest = ManifestFixture.Edit(r => ManifestFixture.Step(r, "deploy-beta")["env"] = "beta");
        pipeline = d.CreatePipeline("app");
        d.AddVersion(pipeline.Id, manifest);
        return d;
    }

    private static Attempt Start(TestRunDomain d, Pipelines.Pipeline pipeline)
    {
        var run = d.CreateRun(d.VersionService.ListByPipeline(pipeline.Id).Single());
        var attempt = TestRunDomain.Pick(d.AttemptService.Schedule(run.Id, "deploy-beta", input: Input));
        TestRunDomain.Pick(d.AttemptService.MarkInProgress(attempt.Id));
        return d.Get(attempt.Id);
    }

    private static Attempt Deploy(TestRunDomain d, Pipelines.Pipeline pipeline)
    {
        var attempt = Start(d, pipeline);
        _ = d.AttemptService.MarkSucceeded(attempt.Id, """{"release":"app"}""");
        return attempt;
    }

    private static Slice<Deployment> Slice(TestRunDomain d, Pipelines.Pipeline pipeline, int offset, int limit) =>
        d.DeploymentService.History(pipeline.Id, "beta", new OffsetPagination(offset, limit));

    private static async Task<Contract.EnvironmentsHistoryResponse> Handle(TestRunDomain d, Pipelines.Pipeline pipeline, int? offset, int? limit, Contract.DeploymentView? view = null) =>
        await new GetEnvironmentHistoryHandler(d.DeploymentService, d.PipelineService)
            .HandleAsync(new Contract.EnvironmentsHistoryRequest(pipeline.Id.Value.Value, "beta", offset, limit, view), CancellationToken.None);

    [Test]
    public async Task Slices_CrossAPageBoundary_WithoutGapsOrRepeats()
    {
        var d = Setup(out var pipeline);
        var runs = Enumerable.Range(0, 5).Select(_ => Deploy(d, pipeline).RunNumber).ToList();

        var first = Slice(d, pipeline, 0, 2);
        var second = Slice(d, pipeline, 2, 2);
        var last = Slice(d, pipeline, 4, 2);

        await Assert.That(first.TotalCount).IsEqualTo(5);
        await Assert.That(first.Next).IsEqualTo(new OffsetPagination(2, 2));
        await Assert.That(last.Next).IsNull();
        await Assert.That(first.Items.Concat(second.Items).Concat(last.Items).Select(x => x.RunNumber))
            .IsEquivalentTo(Enumerable.Reverse(runs), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ARecordThatFinishes_KeepsItsPlace_BecauseHistoryIsOrderedByStart()
    {
        var d = Setup(out var pipeline);
        var running = Start(d, pipeline);
        var newer = Deploy(d, pipeline);

        var before = Slice(d, pipeline, 0, 10).Items.Select(x => x.RunNumber).ToList();
        _ = d.AttemptService.MarkSucceeded(running.Id, """{"release":"app"}""");
        var after = Slice(d, pipeline, 0, 10).Items.Select(x => x.RunNumber).ToList();

        await Assert.That(before).IsEquivalentTo(new[] { newer.RunNumber, running.RunNumber }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(after).IsEquivalentTo(before, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task ARecordAddedBetweenSlices_ShiftsTheNextSliceByOne_AndTheIdDedupesIt()
    {
        var d = Setup(out var pipeline);
        var older = Enumerable.Range(0, 4).Select(_ => Deploy(d, pipeline)).ToList();

        var first = Slice(d, pipeline, 0, 2).Items;
        var added = Deploy(d, pipeline);
        var second = Slice(d, pipeline, 2, 2).Items;
        var third = Slice(d, pipeline, 4, 2).Items;

        var read = first.Concat(second).Concat(third).ToList();
        var deduped = read.DistinctBy(x => x.Id).Select(x => x.RunNumber).ToList();
        await Assert.That(second[0].Id).IsEqualTo(first[^1].Id);
        await Assert.That(deduped).IsEquivalentTo(older.Select(a => a.RunNumber).Reverse(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(read.Select(x => x.RunNumber)).DoesNotContain(added.RunNumber);
    }

    [Test]
    public async Task TheSummaryView_LeavesOutInputAndOutput_ButKeepsTheImages()
    {
        var d = Setup(out var pipeline);
        var attempt = Deploy(d, pipeline);

        var full = ((Contract.EnvironmentsHistoryResponse.Ok)await Handle(d, pipeline, null, null)).Body;
        var summary = ((Contract.EnvironmentsHistoryResponse.Ok)await Handle(d, pipeline, null, null, Contract.DeploymentView.Summary)).Body;

        await Assert.That(full.Items.Single().Input).IsNotNull();
        await Assert.That(full.Items.Single().Output).IsNotNull();
        await Assert.That(summary.Items.Single().Input).IsNull();
        await Assert.That(summary.Items.Single().Output).IsNull();
        await Assert.That(summary.Items.Single().Images!).IsEquivalentTo(new[] { "t1", "t2" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(summary.Items.Single().Id).IsEqualTo(attempt.Id.Value.Value);
        await Assert.That((summary.Offset, summary.Limit, summary.TotalCount)).IsEqualTo((full.Offset, full.Limit, full.TotalCount));
        await Assert.That(full.Limit).IsEqualTo(DeploymentService.DefaultHistoryLimit);
    }

    [Test]
    public async Task TheSummaryRowOfAnEnvironment_LeavesOutInputAndOutput_OnItsAttemptToo()
    {
        var d = Setup(out var pipeline);
        Deploy(d, pipeline);
        var failed = Start(d, pipeline);
        _ = d.AttemptService.MarkFailed(failed.Id, "helm failed", AttemptFailureKind.Handler);

        var env = d.DeploymentService.Environments().Single();
        var summary = DeploymentViews.ToApi(env, "app", d.DeploymentService, Contract.DeploymentView.Summary);
        var full = DeploymentViews.ToApi(env, "app", d.DeploymentService);

        await Assert.That(summary.Input).IsNull();
        await Assert.That(summary.Attempted!.Input).IsNull();
        await Assert.That(summary.Attempted.Images!).IsEquivalentTo(new[] { "t1", "t2" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(full.Input).IsNotNull();
        await Assert.That(full.Attempted!.Input).IsNotNull();
    }

    [Test]
    [Arguments(null, 0, "limit", "limit must be an integer from 1 to 500.")]
    [Arguments(null, 501, "limit", "limit must be an integer from 1 to 500.")]
    [Arguments(null, -1, "limit", "limit must be an integer from 1 to 500.")]
    [Arguments(-1, null, "offset", "offset must be an integer from 0 up.")]
    public async Task ABadLimitOrOffset_Is400_NamingTheAllowedRange(int? offset, int? limit, string field, string message)
    {
        var d = Setup(out var pipeline);

        var response = await Handle(d, pipeline, offset, limit);

        var bad = (Contract.EnvironmentsHistoryResponse.BadRequest)response;
        var error = bad.Body.Errors.Single();
        await Assert.That(error.Field).IsEqualTo(field);
        await Assert.That(error.Message).IsEqualTo(message);
    }

    [Test]
    public async Task AnOffsetPastTheEnd_IsAnEmptySlice()
    {
        var d = Setup(out var pipeline);
        Deploy(d, pipeline);

        var slice = Slice(d, pipeline, 5, 2);

        await Assert.That(slice.Items).IsEmpty();
        await Assert.That(slice.TotalCount).IsEqualTo(1);
    }
}
