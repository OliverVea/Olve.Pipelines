using Olve.Pipelines.Shared;
using Olve.Pipelines.Sources;

namespace Olve.Pipelines.Pipelines;

/// <summary>Why and until when a pipeline is disabled, and the trigger events it skipped meanwhile (newest first).</summary>
public sealed record PipelineDisable(
    string Reason,
    string By,
    DateTimeOffset At,
    DateTimeOffset? EnableAt,
    int SkippedCount,
    IReadOnlyList<SkippedTrigger> Skipped);

/// <summary>A trigger event a disabled pipeline skipped. <see cref="Kind"/> is a <see cref="SkippedTriggerKinds"/> value.</summary>
public sealed record SkippedTrigger(string Kind, string? Trigger, DateTimeOffset At, string? Detail);

public static class SkippedTriggerKinds
{
    public const string Push = "push";
    public const string Poll = "poll";
    public const string Webhook = "webhook";
    public const string Queued = "queued";
}

/// <summary>One disable or enable. <see cref="Disabled"/> false = enabled.</summary>
public sealed record AvailabilityEvent(
    bool Disabled,
    string By,
    DateTimeOffset At,
    string? Reason,
    DateTimeOffset? EnableAt,
    int? SkippedCount);

/// <summary>
/// A pipeline's disable state and its disable/enable history (newest first). Operational state, not config:
/// reconcile never touches it. Attached to the pipeline (absence = never disabled) and persisted in
/// <c>pipeline-state.json</c>.
/// </summary>
public sealed record PipelineAvailability(PipelineDisable? Disabled, IReadOnlyList<AvailabilityEvent> History);

/// <summary>
/// Disables and enables pipelines. A disabled pipeline starts no new runs (<see cref="Scheduling.RunStartService"/>,
/// <see cref="Scheduling.RunContinuationService"/> refuse; <see cref="Triggers.TriggerMappingService"/> skips automatic
/// trigger events without replaying them); runs in progress finish. It is disabled while
/// <c>now &lt; EnableAt</c>, so a late <see cref="PipelineEnableAtService"/> never changes behaviour, only the record.
/// Transient; the store is the state.
/// </summary>
public class PipelineAvailabilityService(
    AttachmentStore<Pipeline, PipelineAvailability> store,
    EntityStore<Pipeline> pipelines,
    TimeProvider time)
{
    public const int MaxReasonLength = 500;
    public const int KeptSkips = 20;
    public const int KeptHistory = 200;

    /// <summary>Who an automatic enable at the enable-at time is recorded as.</summary>
    public const string EnableAtActor = "enable-at";

    /// <summary>The pipeline's disable, while it is in force; null when enabled (or its enable-at time passed).</summary>
    public PipelineDisable? Current(Id<Pipeline> pipelineId)
        => store.TryGet(pipelineId, out var a) && a.Disabled is { } d && InForce(d) ? d : null;

    public IReadOnlyList<AvailabilityEvent> History(Id<Pipeline> pipelineId)
        => store.TryGet(pipelineId, out var a) ? a.History : [];

    /// <summary>A conflict naming the reason while the pipeline is disabled; success otherwise.</summary>
    public Result EnsureEnabled(Id<Pipeline> pipelineId)
    {
        if (Current(pipelineId) is not { } d)
            return Result.Success();
        var name = pipelines.TryGet(pipelineId, out var p) ? p.Name : pipelineId.ToString();
        return new ConflictProblem("Pipeline '{0}' is disabled: {1}", name, d.Reason);
    }

    /// <summary>Disables the pipeline, or replaces the reason and enable-at time of its disable (keeping what it skipped).</summary>
    public Result<PipelineDisable> Disable(Id<Pipeline> pipelineId, string? reason, DateTimeOffset? enableAt, string by)
    {
        var trimmed = reason?.Trim() ?? "";
        if (trimmed.Length == 0)
            return ValidationProblem.ForField("reason", "A reason is required.");
        if (trimmed.Length > MaxReasonLength)
            return ValidationProblem.ForField("reason", "The reason is longer than {0} characters.", MaxReasonLength);
        var now = time.GetUtcNow();
        if (enableAt is { } at && at <= now)
            return ValidationProblem.ForField("enableAt", "The enable-at time {0:u} is not in the future.", at.ToUniversalTime());

        lock (store)
        {
            if (!pipelines.Contains(pipelineId))
                return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
            if (store.TryGet(pipelineId, out var a) && a.Disabled is { } expired && !InForce(expired)
                && Enable(pipelineId, EnableAtActor).TryPickProblems(out var problems)) // the timer hasn't recorded it yet
                return problems;
            var previous = Current(pipelineId);
            var disable = new PipelineDisable(trimmed, by, now, enableAt, previous?.SkippedCount ?? 0, previous?.Skipped ?? []);
            Save(pipelineId, disable, new AvailabilityEvent(true, by, now, trimmed, enableAt, null));
            return disable;
        }
    }

    /// <summary>Enables the pipeline; false when it wasn't disabled (nothing is recorded).</summary>
    public Result<bool> Enable(Id<Pipeline> pipelineId, string by)
    {
        lock (store)
        {
            if (!pipelines.Contains(pipelineId))
                return new NotFoundProblem("Pipeline '{0}' not found.", pipelineId);
            if (!store.TryGet(pipelineId, out var a) || a.Disabled is not { } d)
                return false;
            var automatic = !InForce(d);
            Save(pipelineId, null, new AvailabilityEvent(false, automatic ? EnableAtActor : by,
                automatic ? d.EnableAt!.Value : time.GetUtcNow(), null, null, d.SkippedCount));
            return true;
        }
    }

    /// <summary>Records the enable of every pipeline whose enable-at time has passed; answers those pipelines.</summary>
    public IReadOnlyList<Id<Pipeline>> EnableDue()
    {
        var due = store.GetAll().Where(kv => kv.Value.Disabled is { } d && !InForce(d)).Select(kv => kv.Key).ToList();
        return [.. due.Where(id => !Enable(id, EnableAtActor).TryPickProblems(out _, out var changed) && changed)];
    }

    /// <summary>Records a skipped trigger event while the pipeline is disabled; false (nothing recorded) when it isn't.</summary>
    public bool RecordSkip(Id<Pipeline> pipelineId, string kind, string? trigger, string? detail)
    {
        lock (store)
        {
            if (Current(pipelineId) is not { } d || !store.TryGet(pipelineId, out var a))
                return false;
            var skip = new SkippedTrigger(kind, trigger, time.GetUtcNow(), detail);
            store.Set(pipelineId, a with
            {
                Disabled = d with { SkippedCount = d.SkippedCount + 1, Skipped = [skip, .. d.Skipped.Take(KeptSkips - 1)] },
            });
            return true;
        }
    }

    private bool InForce(PipelineDisable d) => d.EnableAt is not { } at || time.GetUtcNow() < at;

    private void Save(Id<Pipeline> pipelineId, PipelineDisable? disable, AvailabilityEvent entry)
    {
        var history = store.TryGet(pipelineId, out var a) ? a.History : [];
        store.Set(pipelineId, new PipelineAvailability(disable, [entry, .. history.Take(KeptHistory - 1)]));
    }
}

/// <summary>Records the automatic enable of pipelines whose enable-at time passed (the audit entry and the change notice).</summary>
public class PipelineEnableAtService(IServiceProvider sp, ILogger<PipelineEnableAtService> logger) : IPollSourceProvider
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(30);

    public IEnumerable<PollSource> Sources() => [new PollSource("enable-at", Interval, _ =>
    {
        EnableDue();
        return Task.CompletedTask;
    })];

    public IReadOnlyList<Id<Pipeline>> EnableDue()
    {
        using var scope = sp.CreateScope();
        var enabled = scope.ServiceProvider.GetRequiredService<PipelineAvailabilityService>().EnableDue();
        var pipelines = scope.ServiceProvider.GetRequiredService<PipelineService>();
        foreach (var id in enabled)
            logger.LogInformation("Pipeline '{PipelineName}' ({PipelineId}) enabled at its enable-at time",
                pipelines.TryGet(id, out var p) ? p.Name : null, id);
        return enabled;
    }
}
