using Xunit;

// Deviates from RootNamespace because the SDK and all five model test assemblies share these cases.
namespace Assimalign.Cohesion.Database.Tests;

internal static class DatabaseNameCases
{
    // An independent specification. Null is acceptance, otherwise the exact reason follows the rule.
    internal const string Rule = "A database name must be 1 to 128 ASCII letters, digits, underscores, hyphens and dots, " +
        "must not start or end with a dot or hold two dots in a row, and must not be a Windows device name " +
        "(CON, PRN, AUX, NUL, COM0 to COM9, LPT0 to LPT9) on its own or before a dot.";

    public static TheoryData<string, string?> Names => new()
    {
        { "X", null },
        { "SaLeS_1.us-west", null },
        { "com10.nul", null },
        { new string('A', 128), null },
        { "", "The name is empty." },
        { " ", "The name holds U+0020 at position 0." },
        { " app", "The name holds U+0020 at position 0." },
        { "app ", "The name holds U+0020 at position 3." },
        { "a b", "The name holds U+0020 at position 1." },
        { "salés", "The name holds U+00E9 at position 3." },
        { "a/b", "The name holds '/' at position 1." },
        { "CON", "'CON' is a Windows device name." },
        { "nul.txt", "'nul' is a Windows device name." },
        { "CoM0", "'CoM0' is a Windows device name." },
        { "lpt9.archive.db", "'lpt9' is a Windows device name." },
        { ".sales", "The name starts with a dot." },
        { "sales.", "The name ends with a dot." },
        { "a..b", "The name holds two dots in a row." },
        { new string('A', 129), "The name is 129 characters long." },
    };
}
