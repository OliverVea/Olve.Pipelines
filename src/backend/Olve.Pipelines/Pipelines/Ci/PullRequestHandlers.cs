using Olve.TypeSpec;
using Contract = Olve.Pipelines.Api;
using Olve.Utilities.Paginations;

namespace Olve.Pipelines.Pipelines.Ci;

/// <summary>Open pull requests, or closed and merged ones, newest first by number: a field that never changes, so pages keep their order.</summary>
[OperationHandler]
public sealed class ListPullsHandler(PipelineService pipelines, PullRequestService pulls, CiRunViewService views) : Contract.ICiPullsListHandler
{
    public Task<Contract.CiPullsListResponse> HandleAsync(Contract.CiPullsListRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (!pipelines.TryGet(id, out _))
            return Task.FromResult<Contract.CiPullsListResponse>(new Contract.CiPullsListResponse.NotFound(PipelineViews.NotFound(id)));

        var all = pulls.ListByPipeline(id);
        var closed = request.State == "closed";
        return Task.FromResult<Contract.CiPullsListResponse>(all
            .Where(p => (p.State != PullRequestState.Open) == closed)
            .OrderByDescending(p => p.Number)
            .Paginate(request.Pagination)
            .Map(views.Pull));
    }
}

[OperationHandler]
public sealed class GetPullHandler(PipelineService pipelines, PullRequestService pulls, CiRunViewService views) : Contract.ICiPullsGetHandler
{
    public Task<Contract.CiPullsGetResponse> HandleAsync(Contract.CiPullsGetRequest request, CancellationToken cancellationToken)
    {
        var id = PipelineViews.PipelineId(request.PipelineId);
        if (!pipelines.TryGet(id, out _))
            return Task.FromResult<Contract.CiPullsGetResponse>(new Contract.CiPullsGetResponse.NotFound(PipelineViews.NotFound(id)));
        if (!pulls.TryGet(id, request.Pull, out var pull))
            return Task.FromResult<Contract.CiPullsGetResponse>(new Contract.CiPullsGetResponse.NotFound(
                ApiProblems.Of(new NotFoundProblem("Pull request #{0} not found in pipeline '{1}'.", request.Pull, id))));

        return Task.FromResult<Contract.CiPullsGetResponse>(views.PullDetail(pull));
    }
}
