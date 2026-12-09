using Olve.Pipelines.Pipelines.Ci;

namespace Olve.Pipelines.UnitTests.Ci;

public class CiOptionsTests
{
    private static readonly Dictionary<string, (string[] Authors, string? Login, bool Allowed)> Rules = new()
    {
        ["an empty list gives no one CI"] = ([], "OliverVea", false),
        ["a listed login gets CI"] = (["OliverVea"], "OliverVea", true),
        ["logins match regardless of case"] = (["OliverVea"], "olivervea", true),
        ["an unlisted login gets none"] = (["OliverVea"], "someone", false),
        ["* gives every author CI"] = (["*"], "someone", true),
        ["* next to logins still gives everyone CI"] = (["OliverVea", "*"], "renovate[bot]", true),
        ["an author GitHub doesn't name gets none, even with *"] = (["*"], null, false),
        ["* only counts as a whole entry"] = (["Oliver*"], "OliverVea", false),
    };

    public static IEnumerable<string> AllowRules() => Rules.Keys;

    [Test]
    [MethodDataSource(nameof(AllowRules))]
    public async Task Allows(string rule)
    {
        var (authors, login, allowed) = Rules[rule];

        await Assert.That(new CiOptions(authors).Allows(login)).IsEqualTo(allowed);
    }
}
