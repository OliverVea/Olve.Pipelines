namespace Olve.Pipelines.Pipelines.Ci;

/// <summary>
/// <c>Ci:Authors</c>: the GitHub logins whose pull requests get CI. CI runs a pull request's own code, so a pull request
/// by anyone else is treated like one from a fork. Empty, no pull request gets CI; <c>*</c> gives every author CI
/// (still not forks).
/// </summary>
public sealed record CiOptions(IReadOnlyList<string> Authors)
{
    /// <summary>The entry that gives every author CI. GitHub logins can't contain it.</summary>
    public const string Everyone = "*";

    public bool Allows(string? login) =>
        login is not null && Authors.Any(a => a == Everyone || string.Equals(a, login, StringComparison.OrdinalIgnoreCase));
}
