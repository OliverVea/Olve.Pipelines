using Microsoft.Extensions.DependencyInjection.Extensions;
using Olve.Pipelines.Distribution;
using Olve.Pipelines.GitHub;
using Olve.Pipelines.Jobs;
using Olve.Pipelines.Kubernetes;
using Olve.Pipelines.Kubernetes.Harness;
using Olve.Pipelines.Pipelines;
using Olve.Pipelines.Pipelines.Ci;
using Olve.Pipelines.Pipelines.Configs;
using Olve.Pipelines.Pipelines.Failures;
using Olve.Pipelines.Pipelines.Manifests;
using Olve.Pipelines.Pipelines.Retention;
using Olve.Pipelines.Pipelines.Deployments;
using Olve.Pipelines.Pipelines.Runs;
using Olve.Pipelines.Pipelines.Scheduling;
using Olve.Pipelines.Pipelines.Sync;
using Olve.Pipelines.Pipelines.Sync.ConfigSource;
using Olve.Pipelines.Pipelines.Triggers;
using Olve.Pipelines.Pipelines.Versions;
using Olve.Pipelines.Shared;
using Olve.Pipelines.Shared.Persistence;
using Olve.Pipelines.Sources;
using Olve.Pipelines.Streaming;

namespace Olve.Pipelines.Configuration;

public static class ServiceConfiguration
{
    public static void AddPipelineServices(this IServiceCollection services)
    {
        // Services that own an EntityStoreIndex are singletons: CreateIndex subscribes to the store,
        // so an index must be disposed or live as long as the store. A transient owner that never
        // disposes leaks one index per resolution (#26). Their dependencies must be singletons too.
        services.AddSingleton<EntityStore<Pipeline>>();
        services.AddSingleton<PipelineEvents>();
        services.AddSingleton<IRunOnStartup, PipelineEventRegistration>();

        // Binding webhook auto-registration. PublicBaseUrl is config-bound (Webhooks:PublicBaseUrl);
        // null/empty disables auto-registration but leaves the inbound receiver working.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            return new WebhookOptions(config["Webhooks:PublicBaseUrl"]);
        });
        services.AddSingleton<IPipelineSecretReader, KubernetesPipelineSecretReader>();
        services.AddSingleton<PipelineSecretEvents>();
        services.AddTransient<PipelineSecretCopyService>();
        services.AddTransient<PipelineSecretService>();
        services.AddTransient<PipelineSecretExpiryService>();
        services.AddTransient<IPipelineSecretNames>(sp => sp.GetRequiredService<PipelineSecretService>());
        services.AddSingleton<IRunOnStartup, PipelineSecretEventRegistration>();
        services.AddSingleton<IGitHubClient, GitHubClient>();
        services.AddSingleton<EntityStore<PipelineConfigBinding>>();
        services.AddSingleton<PipelineConfigBindingEvents>();
        services.AddSingleton<PipelineConfigBindingService>();
        services.AddSingleton<PipelineConfigBindingCleanupService>();
        services.AddTransient<BindingWebhookReceiver>();
        services.AddSingleton<IRunOnStartup, PipelineConfigBindingEventRegistration>();
        // Binding webhook-mode deploy: auto-register/deregister the push hook.
        services.AddSingleton<BindingHookStateStore>();
        services.AddSingleton<BindingHookWorkQueue>();
        services.AddSingleton<IRunOnStartup, BindingWebhookEventRegistration>();
        services.AddHostedService<BindingHookRegistrationService>();
        services.AddHostedService<BindingHookPersistenceService>();
        services.AddSingleton<IConfigSource, GitHubConfigSource>();

        // CI: a binding's pull requests, from its webhook and a catch-up read of GitHub (on events and every poll interval).
        services.AddSingleton<EntityStore<PullRequest>>();
        services.AddSingleton(sp => new CiOptions([
            .. sp.GetRequiredService<IConfiguration>().GetSection("Ci:Authors").GetChildren()
                .Select(c => c.Value?.Trim()).Where(v => !string.IsNullOrEmpty(v)).Cast<string>(),
        ]));
        services.AddSingleton<PullRequestEvents>();
        services.AddSingleton<PullRequestService>();
        services.AddTransient<PullRequestCleanupService>();
        services.AddSingleton<IRunOnStartup, PullRequestEventRegistration>();
        services.TryAddSingleton<IPullRequestSource, GitHubPullRequestSource>();
        services.AddTransient<PullRequestCatchUp>();
        services.AddSingleton<PullRequestCatchUpQueue>();
        services.AddSingleton<IRunOnStartup, PullRequestCatchUpRegistration>();
        services.AddHostedService<PullRequestCatchUpService>();
        services.AddSingleton<PullRequestPollService>();
        services.AddSingleton<IPollSourceProvider>(sp => sp.GetRequiredService<PullRequestPollService>());
        services.AddSingleton<CiPersistenceService>();
        services.AddHostedService(sp => sp.GetRequiredService<CiPersistenceService>());
        // CI runs of pull requests: their own runs, attempts and scheduler over the shared harness.
        services.AddSingleton<EntityStore<CiRun>>();
        services.AddSingleton<EntityStore<CiAttempt>>();
        services.AddSingleton<CiRunEvents>();
        services.AddSingleton<CiAttemptEvents>();
        services.AddSingleton<CiRunService>();
        services.AddSingleton<CiAttemptService>();
        services.AddSingleton<CiPlanCache>();
        services.AddSingleton<EntityStore<CiBuild>>();
        services.AddSingleton<CiBuildService>();
        services.AddSingleton<CiDefinitionService>();
        services.TryAddTransient<ICiDefinitionBuilder, KubernetesCiDefinitionBuilder>();
        services.AddSingleton<CiSchedulingLock>();
        services.AddTransient<CiScheduler>();
        services.AddTransient<CiReuseService>();
        services.AddTransient<CiReliabilityService>();
        services.AddTransient<CiCancellationService>();
        services.AddTransient<CiRunStartService>();
        services.AddTransient<CiRunCleanupService>();
        services.AddTransient<CiRunViewService>();
        services.AddTransient<CiAttemptResolver>();
        services.AddTransient<CiLogService>();
        services.AddSingleton<CiTriggerService>();
        services.AddHostedService(sp => sp.GetRequiredService<CiTriggerService>());
        services.AddSingleton<IRunOnStartup, CiEventRegistration>();
        // Previews: what pull requests' CI runs deploy, removed by close runs.
        services.AddSingleton<EntityStore<Preview>>();
        services.AddSingleton<PreviewEvents>();
        services.AddSingleton<PreviewService>();
        services.AddTransient<PreviewGate>();
        services.AddTransient<PreviewLifecycle>();
        services.AddTransient<PreviewStatusReporter>();
        services.AddTransient<PreviewWarnings>();
        services.AddHostedService<PreviewRetryLoop>();
        services.AddSingleton<EntityStore<CiQueueEntry>>();
        services.AddSingleton<CiQueueEvents>();
        services.AddSingleton<CiQueueService>();
        services.AddTransient<CiQueueActions>();
        services.AddTransient<CiHealthService>();
        services.AddTransient<CiQueueStatuses>();
        services.TryAddSingleton<ICiQueueGitHub, GitHubCiQueueClient>();
        services.AddSingleton<CiQueueProcessor>();
        services.AddHostedService(sp => sp.GetRequiredService<CiQueueProcessor>());
        // olve/ci commit statuses on the pull requests' heads.
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var linkBase = config["Links:BaseUrl"];
            if (string.IsNullOrWhiteSpace(linkBase)) linkBase = config["Webhooks:PublicBaseUrl"];
            return new CiStatusOptions(linkBase ?? "");
        });
        services.AddTransient<CiStatusPlanner>();
        services.AddTransient<CiStatusReporter>();
        services.AddSingleton<CiStatusWarnings>();
        services.AddSingleton<CiWaitingHeads>();
        services.TryAddSingleton<ICommitStatusClient, GitHubCommitStatusClient>();
        services.AddSingleton<CiStatusDelivery>();
        services.AddHostedService(sp => sp.GetRequiredService<CiStatusDelivery>());
        services.AddTransient<IConfigReconciler, PipelineReconcileService>();
        services.AddTransient<IPushTriggerHandler, PushTriggerHandler>();
        services.AddTransient<RunInputService>();
        services.AddTransient<TriggerMappingService>();
        // One instance serves the scheduler, the reconcile-now endpoint and the webhook (it owns the
        // per-binding config ETag cache and locks); hosted only so shutdown cancels background reconciles.
        services.AddSingleton<DeployPollService>();
        services.AddHostedService(sp => sp.GetRequiredService<DeployPollService>());
        services.AddSingleton<PollTriggerService>();
        services.AddSingleton<IPollSourceProvider>(sp => sp.GetRequiredService<PollTriggerService>());
        services.AddSingleton<IPollSourceProvider>(sp => sp.GetRequiredService<DeployPollService>());
        services.AddSingleton<IConfigLock>(sp => sp.GetRequiredService<DeployPollService>());
        services.AddSingleton(sp => new ExternalInputPollOptions(sp.GetRequiredService<IConfiguration>()
            .GetSection("ExternalInputs:Poll:AllowedHosts").GetChildren().Select(c => c.Value).OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase)));
        services.AddSingleton<ExternalInputPollService>();
        services.AddSingleton<IPollSourceProvider>(sp => sp.GetRequiredService<ExternalInputPollService>());
        services.AddSingleton<PushTriggerService>();
        services.AddSingleton<IPollSourceProvider>(sp => sp.GetRequiredService<PushTriggerService>());
        services.AddHostedService(sp => sp.GetRequiredService<PushTriggerService>());
        services.AddHostedService<PollScheduler>();
        services.AddSingleton<WebhookTriggerService>();
        services.AddHostedService(sp => sp.GetRequiredService<WebhookTriggerService>());
        services.AddSingleton<IdProvider>();

        // v2 run domain: versions, activation (operational state), sequences, runs, attempts.
        services.AddSingleton<EntityStore<PipelineVersion>>();
        services.AddSingleton<AttachmentStore<Pipeline, PipelineActivation>>();
        services.AddSingleton<AttachmentStore<Pipeline, PipelineSequences>>();
        services.AddSingleton<AttachmentStore<Pipeline, EntityVersionMap>>();
        services.AddSingleton<PipelineNumberingService>();
        services.AddSingleton<PipelineVersionEvents>();
        services.AddSingleton<PipelineVersionService>();
        services.AddSingleton<PipelineActivationService>();
        services.AddTransient<PipelineVersionCleanupService>();
        services.AddSingleton<IRunOnStartup, PipelineVersionEventRegistration>();
        services.AddSingleton<EntityStore<Run>>();
        services.AddSingleton<EntityStore<Attempt>>();
        services.AddSingleton<RunEvents>();
        services.AddSingleton<AttemptEvents>();
        services.AddSingleton<RunService>();
        services.AddSingleton<AttemptService>();
        services.AddTransient<RunQueryService>();
        services.AddTransient<RunViewService>();
        services.AddTransient<CriticalPathService>();
        services.AddTransient<RunChangesService>();
        services.AddSingleton<CommitComparisonCache>();
        services.AddTransient<StepReliabilityService>();
        services.AddTransient<ActiveAttemptQuery>();
        services.AddTransient<AttemptFileService>();
        services.AddTransient<RunCleanupService>();
        services.AddSingleton<EntityStore<Deployment>>();
        services.AddTransient<DeploymentService>();
        services.AddSingleton<AttachmentStore<Pipeline, Pipelines.Rollbacks.PipelineRollbackBlock>>();
        services.AddTransient<Pipelines.Rollbacks.RollbackPlanner>();
        services.AddTransient<Pipelines.Rollbacks.RollbackScheduler>();
        services.AddTransient<Pipelines.Rollbacks.RollbackService>();
        services.AddTransient<Pipelines.Rollbacks.RollbackViews>();
        services.AddTransient<PipelineJobCleanupService>();
        services.AddSingleton<IRunOnStartup, RunEventRegistration>();

        // v2 scheduler: stage barriers, when/skip propagation, supersede, de-dup, reruns/continue,
        // blocked steps, draining queue + switch completion. One lock serialises it.
        services.AddSingleton<RunSchedulingLock>();
        services.AddSingleton<RunPlanCache>();
        services.AddSingleton<AttachmentStore<Pipeline, PipelineBlockedSteps>>();
        services.AddSingleton<AttachmentStore<Pipeline, PipelineSecretExpiries>>();
        services.AddSingleton<AttachmentStore<Pipeline, PipelineAvailability>>();
        services.AddTransient<PipelineAvailabilityService>();
        services.AddSingleton<PipelineEnableAtService>();
        services.AddSingleton<IPollSourceProvider>(sp => sp.GetRequiredService<PipelineEnableAtService>());
        services.AddSingleton<AttachmentStore<Pipeline, PendingRunStart>>();
        services.AddSingleton<AttachmentStore<Pipeline, PollTriggerStates>>();
        services.AddTransient<StepBlockService>();
        services.AddTransient<StageScheduler>();
        services.AddTransient<RunStartService>();
        services.AddTransient<SwitchService>();
        services.AddTransient<RunContinuationService>();
        services.AddTransient<RunCancellationService>();
        services.AddTransient<ExternalInputService>();
        services.AddSingleton<CallbackKeyStore>();
        services.AddSingleton<CallbackInputUrls>();
        services.AddTransient<AttemptLaunchService>();
        services.AddTransient<RunSchedulingHandler>();

        // Typed pipeline config: snapshots, the activation gate (pending versions).
        services.AddSingleton<EntityStore<ConfigSnapshot>>();
        services.AddSingleton<ConfigSnapshotService>();
        services.AddSingleton<AttachmentStore<Pipeline, PendingVersion>>();
        services.AddTransient<ConfigActivationService>();
        services.AddTransient<ConfigService>();
        services.AddSingleton<IRunOnStartup, ConfigEventRegistration>();

        // Failure handlers (onFailure): a failed run dispatches its pinned manifest's handlers as untracked
        // harness Jobs (the K8s launcher replaces the no-op when Kubernetes is configured).
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var linkBase = config["Links:BaseUrl"];
            if (string.IsNullOrWhiteSpace(linkBase)) linkBase = config["Webhooks:PublicBaseUrl"];
            return new FailureHandlerOptions(linkBase ?? "");
        });
        services.AddTransient<FailureHandlerService>();
        services.TryAddSingleton<IFailureHandlerLauncher, NoOpFailureHandlerLauncher>();
        services.AddSingleton<IRunOnStartup, FailureHandlerEventRegistration>();

        // Job machinery: each attempt runs as one K8s Job.
        services.AddTransient<JobLogService>();
        services.AddTransient<JobObsoletionService>();
        services.AddSingleton<NoOpJobExecutorPendingStore>();
        services.TryAddTransient<IJobExecutor, NoOpJobExecutor>();
        services.TryAddTransient<IAttemptLiveLogs, NoAttemptLiveLogs>();

        // Registry must be registered before RunPersistenceService so IHostedLifecycleService
        // reverse-order StoppingAsync drains live watchers before persistence flushes.
        services.AddSingleton<JobWatcherRegistry>();
        services.AddSingleton<IHostedLifecycleService>(sp => sp.GetRequiredService<JobWatcherRegistry>());
        services.AddSingleton<JobDispatchSignal>();
        services.AddHostedService(sp => new JobRunner(
            sp, sp.GetRequiredService<JobWatcherRegistry>(), sp.GetRequiredService<JobDispatchSignal>(), sp.GetRequiredService<ILogger<JobRunner>>())
        {
            MaxConcurrentJobs = Math.Max(1, sp.GetRequiredService<IConfiguration>().GetValue<int?>("Jobs:MaxConcurrent") ?? JobRunner.DefaultMaxConcurrentJobs),
            MaxConcurrentCiJobs = Math.Max(1, sp.GetRequiredService<IConfiguration>().GetValue<int?>("Jobs:MaxConcurrentCi") ?? JobRunner.DefaultMaxConcurrentCiJobs),
            StepRequest = sp.GetService<HarnessOptions>() is { } harness
                ? ResourceAmount.Parse(harness.StepCpuRequest, harness.StepMemoryRequest)
                : ResourceAmount.Zero,
        });
        services.AddTransient<JobQueueService>();
        services.AddTransient<MatrixParallelism>();
        services.AddSingleton<IRunOnStartup, JobEventRegistration>();
        // After every event registration: the sweep's writes must reach cleanup/obsoletion/scheduling.
        services.AddSingleton<IRunOnStartup, RunSchedulingEventRegistration>();
        services.AddTransient<RunSweep>();
        services.AddSingleton<IPollSourceProvider>(sp => sp.GetRequiredService<RunSweep>());
        services.AddSingleton<IRunOnStartup, RunSchedulingStartup>();
        services.AddSingleton<IRunOnStartup, CiStartup>();
        // /api/events and live log streams (SSE).
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<ChangeBroadcaster>();
        services.AddSingleton<IRunOnStartup, ChangeEventRegistration>();
        services.AddSingleton<PodChangeSignals>();
        services.AddTransient<AttemptLogStreamer>();
        services.AddHostedService<StartupRunner>();
        services.AddTransient<PipelineService>();
        services.AddTransient<PipelineSummaryService>();
        services.AddTransient<PipelineHealthService>();
        // PollInterval is config-bindable (Reconcile:PollIntervalSeconds) so integration tests can
        // drive reconcile fast; defaults stay generous for production (see ReconcileOptions).
        services.AddSingleton(sp =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var seconds = config.GetValue<int?>("Reconcile:PollIntervalSeconds");
            return seconds is { } s
                ? new ReconcileOptions { PollInterval = TimeSpan.FromSeconds(s) }
                : new ReconcileOptions();
        });
        services.AddSingleton<IPersistenceReadiness, PersistenceReadiness>();
        services.AddHostedService<ConfigurationPersistenceService>();
        services.AddSingleton<RunPersistenceService>();
        services.AddSingleton<IStateDurability>(sp => sp.GetRequiredService<RunPersistenceService>());
        services.AddHostedService(sp => sp.GetRequiredService<RunPersistenceService>());

        // Retention (Retention:*): expired runs, unused binaries, leftovers, orphaned URL Secrets / Jobs.
        services.AddSingleton(sp => RetentionOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddHostedService<RetentionService>();

        // pl CLI distribution (Distribution:*): /download serves the configured pipeline's latest publish-cli
        // files; retention keeps that run.
        services.AddSingleton(sp => DistributionOptions.From(sp.GetRequiredService<IConfiguration>()));
        services.AddTransient<CliReleaseQuery>();
    }
}
