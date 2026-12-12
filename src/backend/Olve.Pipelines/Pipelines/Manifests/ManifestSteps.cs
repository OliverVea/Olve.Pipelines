namespace Olve.Pipelines.Pipelines.Manifests;

/// <summary>Walks a manifest's stages: every step in them, every case of every select included.</summary>
public static class ManifestSteps
{
    public static IEnumerable<StepDescriptor> All(IReadOnlyList<ManifestStage> stages)
    {
        foreach (var stage in stages)
        {
            switch (stage)
            {
                case StepsStage ss:
                    foreach (var s in ss.Steps) yield return s;
                    break;
                case WhenStage ws:
                    foreach (var s in All(ws.Stages)) yield return s;
                    break;
                case SelectStage sel:
                    foreach (var caseStages in sel.Cases.Values)
                        foreach (var s in All(caseStages)) yield return s;
                    break;
            }
        }
    }

    public static IReadOnlySet<string> Names(IReadOnlyList<ManifestStage> stages) =>
        All(stages).Select(s => s.Name).ToHashSet(StringComparer.Ordinal);

    /// <summary>Every step that declares an env, with that env: what the version deploys where.</summary>
    public static IReadOnlySet<(string Step, string Env)> Deploys(IReadOnlyList<ManifestStage> stages) =>
        All(stages).Where(s => s.Env is not null).Select(s => (s.Name, s.Env!)).ToHashSet();
}
