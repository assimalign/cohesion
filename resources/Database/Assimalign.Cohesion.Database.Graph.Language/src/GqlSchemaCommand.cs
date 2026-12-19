using System.Linq;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>A standalone schema mutation; names use ordinal, case-sensitive comparison.</summary>
public sealed record GqlSchemaCommand
{
    /// <summary>Gets a current graph-type alteration, or null for ordinary schema DDL.</summary>
    public GqlGraphTypeCommand? GraphType { get; init; }
    /// <summary>
    /// Gets the full-text target, or null for other commands.
    /// </summary>
    public GqlFullTextIndex? FullText { get; init; }
    /// <summary>
    /// Gets the required vector index dimension, or null for other commands.
    /// </summary>
    public int? Dimension { get; init; }
    /// <summary>
    /// Gets the normalized explicit vector similarity name, or null when omitted.
    /// </summary>
    public string? Similarity { get; init; }
    /// <summary>Gets whether this command drops its target.</summary>
    public bool Drop { get; init; }
    /// <summary>Gets the schema object kind.</summary>
    public GqlSchemaObjectKind Kind { get; init; }
    /// <summary>
    /// Gets the method for every <c>CREATE ... INDEX</c> command. The parser leaves it null
    /// for <c>DROP INDEX</c>, which identifies the index by name alone, and for constraints,
    /// labels, relationship types and graph-type commands.
    /// </summary>
    public GqlIndexMethod? Method { get; init; }
    /// <summary>
    /// Gets the explicit lower corner of the Cartesian extent, or null when omitted.
    /// </summary>
    public (double X, double Y)? CartesianMin { get; init; }
    /// <summary>
    /// Gets the explicit upper corner of the Cartesian extent, or null when omitted.
    /// </summary>
    public (double X, double Y)? CartesianMax { get; init; }
    /// <summary>Gets the explicit name, or null to generate a rule name deterministically.</summary>
    public string? Name { get; init; }
    /// <summary>Gets whether IF EXISTS or IF NOT EXISTS suppresses an absent drop or existing create.</summary>
    public bool IfExists { get; init; }
    /// <summary>Gets the owning label or relationship type for a rule.</summary>
    public string? Definition { get; init; }
    /// <summary>Gets whether a constraint belongs to a relationship type.</summary>
    public bool Relationship { get; init; }
    /// <summary>Gets the schema-pattern variable.</summary>
    public string? Variable { get; init; }
    /// <summary>Gets the single property key.</summary>
    public string? Property { get; init; }
    /// <summary>Gets the type target, or null for an existence constraint.</summary>
    public GqlSchemaPropertyType? Type { get; init; }

    /// <summary>Renders normalized, reparsable schema DDL.</summary>
    /// <returns>The statement with quoted schema identifiers.</returns>
    public override string ToString()
    {
        if (GraphType is { } graphType) { return graphType.ToString(); }
        string kind = Kind switch { GqlSchemaObjectKind.RelationshipType => "RELATIONSHIP TYPE", _ => Kind.ToString().ToUpperInvariant() };
        string modifier = Method switch
        {
            GqlIndexMethod.Text when !Drop => "TEXT ",
            GqlIndexMethod.FullText => "FULLTEXT ",
            GqlIndexMethod.Vector => "VECTOR ",
            GqlIndexMethod.Point => "POINT ",
            _ => ""
        };
        string prefix = (Drop ? "DROP " : "CREATE ") + modifier + kind + (Name is null ? "" : " " + Quote(Name)) +
            (IfExists ? Drop ? " IF EXISTS" : " IF NOT EXISTS" : "");
        if (Drop || Kind is GqlSchemaObjectKind.Label or GqlSchemaObjectKind.RelationshipType) { return prefix; }
        string variable = Quote(Variable ?? "n");
        if (Method == GqlIndexMethod.FullText && FullText is { } index)
        {
            string target = variable + ":" + string.Join("|", index.LabelsOrTypes.Select(Quote));
            string keys = string.Join(", ", index.Properties.Select(key => variable + "." + Quote(key)));
            return prefix + " FOR " + (Relationship ? "()-[" + target + "]-()" : "(" + target + ")") +
                " ON EACH [" + keys + "]" + (index.Analyzer is null ? "" :
                    " OPTIONS {analyzer: '" + index.Analyzer.Replace("'", "''", System.StringComparison.Ordinal) + "'}");
        }
        string pattern = variable + ":" + Quote(Definition ?? "");
        string property = variable + "." + Quote(Property ?? "");
        if (Method == GqlIndexMethod.Point)
        {
            string options = CartesianMin is { } min && CartesianMax is { } max
                ? System.FormattableString.Invariant($" OPTIONS {{cartesianMin: [{min.X:R}, {min.Y:R}], cartesianMax: [{max.X:R}, {max.Y:R}]}}")
                : "";
            return prefix + " FOR " + (Relationship ? "()-[" + pattern + "]-()" : "(" + pattern + ")") +
                " ON (" + property + ")" + options;
        }
        if (Method == GqlIndexMethod.Vector && Dimension is { } dimension)
        {
            return prefix + " FOR " + (Relationship ? "()-[" + pattern + "]-()" : "(" + pattern + ")") +
                " ON (" + property + ") OPTIONS {dimension: " + dimension.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                (Similarity is null ? "" : ", similarity: '" + Similarity + "'") + "}";
        }
        return prefix + " FOR " + (Relationship ? "()-[" + pattern + "]-()" : "(" + pattern + ")") +
            (Kind == GqlSchemaObjectKind.Index ? " ON (" + property + ")" : " REQUIRE " + property +
                (Type is null ? " IS NOT NULL" : " IS :: " + Type.Value.ToString().ToUpperInvariant()));
    }

    private static string Quote(string name) => "\"" + name.Replace("\"", "\"\"", System.StringComparison.Ordinal) + "\"";
}
