using System;
using System.ComponentModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Provides compiler diagnostics for the forms accepted by declaration members.
/// </summary>
/// <remarks>For use by provider, fabric or platform packages.</remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
// Deviates from the repo interface-first rule per design decision: compiler diagnostics for unsupported getters use shared static constants.
public static class Written
{
    private const string once = " A declaration is written once and is not read back or changed on a later line.";

    /// <summary>
    /// Describes the accepted syntax for a map.
    /// </summary>
    public const string Map = "After the = of a map write new() { [\"key\"] = value }." + once;
    /// <summary>
    /// Describes the accepted syntax for a list.
    /// </summary>
    public const string List = "After the = of a list write [first, second], or [.. kept] to copy a kept "
        + "collection." + once;
    /// <summary>
    /// Describes the accepted syntax for a block.
    /// </summary>
    public const string Block = "After the = of a block write new() { ... }." + once;
    /// <summary>
    /// Describes the accepted syntax for a map entry.
    /// </summary>
    public const string Entry = "After the = of an entry write its value: [\"key\"] = value, or [\"key\"] = "
        + "new() { ... }." + once;
    /// <summary>
    /// Explains why the object initializer form is refused for a list.
    /// </summary>
    public const string ListNew = "A list is written in brackets: [first, second]. new() is for a block or a map.";
    /// <summary>
    /// Explains how to copy a collection into a declaration.
    /// </summary>
    public const string ListKept = "A kept collection is copied when the declaration is written, so a later "
        + "change to it would be ignored: write [.. kept] to make the copy visible.";
    /// <summary>
    /// Explains why brackets are refused for a map.
    /// </summary>
    public const string MapBrackets = "A map is written new() { [\"key\"] = value }. Brackets are for a list.";

    /// <summary>
    /// Creates the exception for attempts to read a write-only declaration member.
    /// </summary>
    /// <returns>An exception indicating that the value is write-only.</returns>
    public static Exception Never() => new NotSupportedException(ErrorMessages.DeclarationReadUnsupported);
}
