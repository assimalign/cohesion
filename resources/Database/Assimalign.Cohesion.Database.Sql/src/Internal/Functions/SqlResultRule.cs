namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Determines whether a polymorphic result follows its arguments or a built-in result rule.
/// </summary>
internal enum SqlResultRule : byte
{
    /// <summary>The declared result type, an <see cref="SqlType.AnyElement"/> result taking its arguments' type.</summary>
    Declared,

    /// <summary>A scalar built-in supplies its polymorphic result rule.</summary>
    Builtin,
}
