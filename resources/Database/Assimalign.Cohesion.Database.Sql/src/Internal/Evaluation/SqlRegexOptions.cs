using System.Globalization;
using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>The effective external flags for a scalar regular-expression function.</summary>
internal readonly record struct SqlRegexOptions
{
    internal bool IgnoreCase { get; private init; }
    internal bool LineAnchors { get; private init; }
    internal bool ExcludeNewline { get; private init; }
    internal bool Expanded { get; private init; }
    internal bool Quoted { get; private init; }
    internal bool Global { get; init; }
    internal bool JsonPath { get; private init; }

    internal int CompilationKey => 1 | (IgnoreCase ? 2 : 0) | (LineAnchors ? 4 : 0) |
        (ExcludeNewline ? 8 : 0) | (Expanded ? 16 : 0) | (Quoted ? 32 : 0) | (JsonPath ? 128 : 0);

    internal static SqlRegexOptions ForJsonPath(string flags)
    {
        bool quote = flags.Contains('q');
        return new SqlRegexOptions
        {
            IgnoreCase = flags.Contains('i'),
            Quoted = quote,
            LineAnchors = !quote && flags.Contains('m'),
            ExcludeNewline = !quote && !flags.Contains('s'),
            JsonPath = true,
        };
    }

    internal static SqlRegexOptions Parse(string flags, string functionName)
    {
        SqlRegexOptions options = default;
        char grammar = 'a';
        foreach (var flag in flags.EnumerateRunes())
        {
            switch (flag.Value)
            {
                case 'g': options = options with { Global = true }; break;
                case 'b' or 'e' or 'q': grammar = (char)flag.Value; break;
                case 'c': options = options with { IgnoreCase = false }; break;
                case 'i': options = options with { IgnoreCase = true }; break;
                case 'm' or 'n': options = options with { LineAnchors = true, ExcludeNewline = true }; break;
                case 'p': options = options with { LineAnchors = false, ExcludeNewline = true }; break;
                case 's': options = options with { LineAnchors = false, ExcludeNewline = false }; break;
                case 'w': options = options with { LineAnchors = true, ExcludeNewline = false }; break;
                case 't': options = options with { Expanded = false }; break;
                case 'x': options = options with { Expanded = true }; break;
                default: throw new SqlPlanningException("CS02089",
                    string.Format(CultureInfo.CurrentCulture, ErrorMessages.RegexFlag, flag.ToString()));
            }
        }
        if (options.Global && functionName is not ("REGEXP_REPLACE" or "REGEXP_MATCHES"))
        {
            throw new SqlPlanningException("CS02089",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.RegexGlobalFlag, functionName));
        }
        if (grammar is 'b' or 'e')
        {
            throw new SqlPlanningException("CS02089",
                string.Format(CultureInfo.CurrentCulture, ErrorMessages.RegexUnsupportedFlag, grammar));
        }
        if (grammar == 'q' && (options.Expanded || options.LineAnchors || options.ExcludeNewline))
        {
            throw SqlRegexPattern.Invalid();
        }
        return options with { Quoted = grammar == 'q' };
    }
}
