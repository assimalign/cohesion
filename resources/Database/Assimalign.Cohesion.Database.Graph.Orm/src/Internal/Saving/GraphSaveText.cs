using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Graph.Orm.Internal;

/// <summary>
/// Writes the clauses of a save. In them, <c>s</c> has the values of a row.
/// </summary>
internal static class GraphSaveText
{
    /// <summary>
    /// What the clauses have in place of the parameter with the edges. No name contains it, because a name doubles each quote.
    /// </summary>
    public const string Edges = "@\"edges\"";

    public static string GetName(EntityMap map, int slot) => QueryStatement.Quote(map.Slots[slot].Property);

    public static string GetLabel(EntityMap map) => $":{QueryStatement.Quote(map.Label)}";

    /// <summary>
    /// Finds a node by its key, or creates it.
    /// </summary>
    /// <param name="name">The name for the node.</param>
    /// <param name="map">The class.</param>
    /// <param name="first">Where the row has the key.</param>
    /// <returns>The start of the clause.</returns>
    public static string Merge(string name, EntityMap map, int first = 0)
        => $"MERGE ({name}{GetLabel(map)} {{{string.Join(", ", map.Key.Select((slot, i) => $"{GetName(map, slot)}: s[{first + i}]"))}}}) ";

    /// <summary>
    /// Finds a node by its key. MERGE is the only clause that uses an index for a value from a row.
    /// </summary>
    /// <param name="name">The name for the node.</param>
    /// <param name="map">The class.</param>
    /// <param name="first">Where the row has the key.</param>
    /// <param name="missing">Why the save fails without the node.</param>
    /// <returns>The clause.</returns>
    public static string Find(string name, EntityMap map, int first = 0, OrmErrorCode missing = OrmErrorCode.NotFound)
        => $"{Merge(name, map, first)}ON CREATE SET {name}.{GetName(map, map.Key[0])} = {Fail(missing)} ";

    /// <summary>
    /// Changes a value of a node or an edge.
    /// </summary>
    /// <param name="property">The property.</param>
    /// <param name="value">The new value.</param>
    /// <param name="isCurrent">What is true when no other save came in between, or <see langword="null"/> when that does not matter.</param>
    /// <returns>An item of a SET.</returns>
    public static string Set(string property, string value, string? isCurrent = null)
        => $"{property} = {(isCurrent is null ? value : $"CASE WHEN {isCurrent} THEN {value} ELSE {Fail(OrmErrorCode.Outdated)} END")}";

    /// <summary>
    /// Describes the edge between two entities.
    /// </summary>
    /// <param name="source">The node of the entity that has the relationship.</param>
    /// <param name="link">The relationship.</param>
    /// <param name="target">The node of the other entity.</param>
    /// <param name="edge">The name for the edge.</param>
    /// <returns>The pattern.</returns>
    public static string Connect(string source, EntityLink link, string target, string edge = "")
        => $"({source}){(link.IsForward ? "-" : "<-")}[{edge}:{QueryStatement.Quote(link.EdgeType)}]{(link.IsForward ? "->" : "-")}({target})";

    /// <summary>
    /// Lets the save fail unless a condition holds.
    /// </summary>
    /// <param name="condition">The condition.</param>
    /// <param name="reason">Why the save fails.</param>
    /// <returns>The clause.</returns>
    public static string Ensure(string condition, OrmErrorCode reason) => $"FILTER CASE WHEN {condition} THEN TRUE ELSE {Fail(reason)} = 1 END";

    /// <summary>
    /// Lets the save fail. GQL has nothing for it but an expression that cannot be calculated, and the error has its position.
    /// </summary>
    /// <param name="reason">Why the save fails.</param>
    /// <returns>The expression.</returns>
    public static string Fail(OrmErrorCode reason) => $"{(int)reason}/0";

    /// <summary>
    /// Finds out why the save failed.
    /// </summary>
    /// <param name="text">The statement.</param>
    /// <param name="position">The position of the error.</param>
    /// <returns>The reason, or <see langword="null"/> when it is not one from <see cref="Fail"/>.</returns>
    public static OrmErrorCode? FindReason(string text, int position)
        => text.AsSpan(position) is [>= '1' and <= '9' and var reason, '/', '0', ..] ? (OrmErrorCode)(reason - '0') : null;

    /// <summary>
    /// Finds the new values of a stored edge in the parameter with the edges.
    /// </summary>
    /// <param name="index">Where the row has the index for its node.</param>
    /// <param name="key">What identifies the edge at the node.</param>
    /// <returns>An expression that is null for an edge that is not there.</returns>
    public static string GetEdge(int index, IEnumerable<string> key) => $"{Edges}[s[{index}]]{string.Concat(key.Select(part => $"[CAST({part} AS STRING)]"))}";

    /// <summary>
    /// Writes a value as the CAST of <see cref="GetEdge"/> does.
    /// </summary>
    /// <param name="value">The value as the client sends it.</param>
    /// <returns>The text.</returns>
    public static string GetText(object? value) => value is bool isTrue ? isTrue ? "TRUE" : "FALSE" : Convert.ToString(value, CultureInfo.InvariantCulture)!;
}
