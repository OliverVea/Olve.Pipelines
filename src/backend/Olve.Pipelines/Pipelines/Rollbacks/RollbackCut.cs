using Olve.Pipelines.Pipelines.Scheduling;

namespace Olve.Pipelines.Pipelines.Rollbacks;

/// <summary>Finds a cut in a run's effective plan.</summary>
public static class RollbackCut
{
    /// <summary>
    /// The index in <paramref name="plan"/> of the stage <paramref name="cut"/> names: the same stage id (same version and
    /// place), else the same systemName, else the first stage that has one of the cut stage's steps; -1 when none matches.
    /// </summary>
    public static int IndexIn(RunPlan plan, StageRef cut)
    {
        foreach (var stage in plan.Stages)
            if (stage.Stage.Id == cut.StageId)
                return stage.Index;
        if (cut.SystemName is { } name)
            foreach (var stage in plan.Stages)
                if (stage.Stage.SystemName == name)
                    return stage.Index;
        foreach (var stage in plan.Stages)
            if (stage.Steps.Any(s => cut.Steps.Contains(s.Name, StringComparer.Ordinal)))
                return stage.Index;
        return -1;
    }

    /// <summary>
    /// Where a blocked <paramref name="cut"/> holds a run of <paramref name="plan"/>: the cut's stage, or the run's first
    /// stage when its version has no such stage (the stage was removed or reshaped): a block is never bypassed by a version
    /// change, it holds until <c>pl unblock</c>.
    /// </summary>
    public static int HoldFrom(RunPlan plan, StageRef cut) => IndexIn(plan, cut) is var index and >= 0 ? index : 0;

    /// <summary>
    /// The stage of <paramref name="plan"/> that <paramref name="name"/> names: a systemName (it wins when a value matches
    /// both) or an <c>Id&lt;Stage&gt;</c>.
    /// </summary>
    public static PlanStage? Resolve(RunPlan plan, string name)
    {
        if (plan.Stages.FirstOrDefault(s => s.Stage.SystemName == name) is { } named)
            return named;
        return Guid.TryParse(name, out var id)
            ? plan.Stages.FirstOrDefault(s => s.Stage.Id.Value.Value == id)
            : null;
    }
}
