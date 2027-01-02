using System;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

/// <summary>
/// Identifies a numbered change log script. An apply ID can itself contain dots.
/// </summary>
internal readonly record struct SqlChangeScriptName(long Run, string Kind, string Argument)
{
    internal string Name => FormattableString.Invariant($"{SqlChangeLogHistory.Prefix}{Run}.{Kind}.{Argument}");
    internal int RowCount => Kind == "adopt" ? int.Parse(Argument, CultureInfo.InvariantCulture) : 1;

    internal static string Apply(long run, string id) => new SqlChangeScriptName(run, "apply", id).Name;
    internal static string Check(long run, string digest) => new SqlChangeScriptName(run, "check", digest).Name;
    internal static string Adopt(long run, int count)
        => new SqlChangeScriptName(run, "adopt", count.ToString(CultureInfo.InvariantCulture)).Name;

    internal static SqlChangeScriptName Parse(string name)
    {
        string[] parts = name.Split('.', 4);
        if (parts.Length == 4 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out long run) &&
            run > 0)
        {
            var step = new SqlChangeScriptName(run, parts[2], parts[3]);
            if (step.Name == name && step.Kind switch
            {
                "apply" => SqlChangeLogBuilder.IsValidId(step.Argument),
                "adopt" => int.TryParse(step.Argument, NumberStyles.None, CultureInfo.InvariantCulture, out int count)
                    && count > 0 && count.ToString(CultureInfo.InvariantCulture) == step.Argument,
                "check" => step.Argument.Length == 64 && step.Argument.All(char.IsAsciiHexDigitLower),
                _ => false,
            }) { return step; }
        }
        throw SqlChangeLogHistory.Invalid(name);
    }
}
