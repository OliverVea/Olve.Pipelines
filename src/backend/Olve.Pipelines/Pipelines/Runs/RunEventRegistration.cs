using Olve.Pipelines.Jobs;
using Olve.Pipelines.Pipelines.Deployments;
using Olve.Pipelines.Shared;

namespace Olve.Pipelines.Pipelines.Runs;

public class RunEventRegistration(
    EntityStore<Run> runStore,
    EntityStore<Attempt> attemptStore,
    RunEvents runEvents,
    AttemptEvents attemptEvents,
    PipelineEvents pipelineEvents,
    IServiceProvider sp) : IRunOnStartup
{
    public Result Run()
    {
        runStore.OnAdded.Subscribe(runEvents.OnAdded.Invoke);
        runStore.OnUpdated.Subscribe(runEvents.OnUpdated.Invoke);
        runStore.OnDeleted.Subscribe(runEvents.OnDeleted.Invoke);

        attemptStore.OnAdded.Subscribe(attemptEvents.OnAdded.Invoke);
        attemptStore.OnUpdated.Subscribe(attemptEvents.OnUpdated.Invoke);
        attemptStore.OnDeleted.Subscribe(attemptEvents.OnDeleted.Invoke);

        pipelineEvents.OnDeleted.Subscribe(e => sp.GetRequiredService<RunCleanupService>().HandlePipelineDeleted(e.Id));
        // After the run cascade: deleting the Job of a live attempt would fail that attempt instead.
        pipelineEvents.OnDeleted.Subscribe(e => _ = sp.GetRequiredService<PipelineJobCleanupService>().HandlePipelineDeletedAsync(e.Entity));
        runEvents.OnDeleted.Subscribe(e => sp.GetRequiredService<RunCleanupService>().HandleRunDeleted(e.Entity));
        runEvents.OnDeleted.Subscribe(e => sp.GetRequiredService<DeploymentService>().HandleRunDeleted(e.Entity));
        attemptEvents.OnUpdated.Subscribe(e =>
        {
            if (e.After.Status is AttemptStatus.Succeeded && e.Before.Status is not AttemptStatus.Succeeded)
                sp.GetRequiredService<DeploymentService>().HandleAttemptSucceeded(e.After);
        });

        return Result.Success();
    }
}
