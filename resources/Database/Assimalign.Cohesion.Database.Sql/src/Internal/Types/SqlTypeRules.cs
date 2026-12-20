using System;

using Assimalign.Cohesion.Database.Sql.Language.Internal;
using Assimalign.Cohesion.Database.Sql.Schema.Internal;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// The rules a domain's name follows, and the reading of a type name as DDL and CAST write it
/// (<c>VARCHAR(100)</c>, <c>DECIMAL(18, 4)</c>, <c>email</c>), shared by the engine's type
/// catalog, the planner and provisioning.
/// </summary>
internal static class SqlTypeRules
{
    /// <summary>
    /// Checks a domain's name: an ASCII identifier (an ASCII letter or underscore, then ASCII letters,
    /// digits and underscores) that is neither a SQL keyword, a quantifier or date-time value word, a
    /// pseudo-type's name, nor a built-in type name or alias. A domain named like a built-in type
    /// would be unreachable, since built-in names resolve first. ASCII is the rule the typed schema,
    /// <c>Sdk.Database</c> and the DDL renderer apply to a type name, so every domain the engine
    /// registers can be named in <c>table.Column(selector, sqlType)</c>, and the case-insensitive
    /// matches the catalog makes agree with its upper-cased cast keys.
    /// </summary>
    /// <param name="name">The name.</param>
    /// <exception cref="ArgumentException">The name breaks a rule.</exception>
    internal static void ValidateDomainName(string name)
        => SqlMigrationLowering.ValidateDomainName(name);

    internal static void ValidateSqlDomainName(string name)
        => SqlMigrationLowering.ValidateSqlDomainName(name);

    /// <summary>
    /// Splits a type as written into its name and up to two unsigned integer arguments:
    /// <c>VARCHAR(100)</c>, <c>DECIMAL(18, 4)</c>, <c>email</c>. A name the lexer kept quoted
    /// (<c>"email"</c>) is read without its quotes.
    /// </summary>
    /// <param name="text">The type as written.</param>
    /// <param name="name">The name.</param>
    /// <param name="first">The first argument, when one was written.</param>
    /// <param name="second">The second argument, when one was written.</param>
    /// <returns><see langword="false"/> when the arguments are not one or two unsigned integers.</returns>
    internal static bool TrySplit(string text, out string name, out int? first, out int? second)
        => SqlTypeModifiers.TrySplit(text, out name, out first, out second);

    /// <summary>
    /// Whether two type names as written name the same type the way the catalog resolves them: the
    /// same name ignoring case and quotes (<c>email</c>, <c>"Email"</c>), with the same arguments. Text
    /// that does not split compares as written.
    /// </summary>
    /// <param name="left">One type as written.</param>
    /// <param name="right">The other type as written.</param>
    /// <returns><see langword="true"/> when both name the same type.</returns>
    internal static bool SameTypeName(string left, string right)
        => TrySplit(left, out string leftName, out int? leftFirst, out int? leftSecond)
            && TrySplit(right, out string rightName, out int? rightFirst, out int? rightSecond)
                ? string.Equals(leftName, rightName, StringComparison.OrdinalIgnoreCase) && leftFirst == rightFirst && leftSecond == rightSecond
                : string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
}
