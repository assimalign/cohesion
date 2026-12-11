namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// The clause names an OQL
/// <see cref="Assimalign.Cohesion.Database.Language.QueryLanguageProfile"/> may enable.
/// </summary>
public static class OqlClauses
{
    /// <summary>Begins an explicit transaction; START is a synonym.</summary>
    public const string Begin = "BEGIN";

    /// <summary>Commits the session's explicit transaction.</summary>
    public const string Commit = "COMMIT";

    /// <summary>Rolls back the session's explicit transaction.</summary>
    public const string Rollback = "ROLLBACK";

    /// <summary>Create a named undo scope.</summary>
    public const string Savepoint = "SAVEPOINT";
    /// <summary>Release a named undo scope and descendants.</summary>
    public const string ReleaseSavepoint = "RELEASE SAVEPOINT";
    /// <summary>Undo to a named scope, retaining it.</summary>
    public const string RollbackToSavepoint = "ROLLBACK TO SAVEPOINT";

    /// <summary>A <c>CREATE COLLECTION</c> statement.</summary>
    public const string CreateCollection = "CREATE COLLECTION";

    /// <summary>A <c>DROP COLLECTION</c> statement.</summary>
    public const string DropCollection = "DROP COLLECTION";

    /// <summary>A <c>CREATE INDEX</c> statement.</summary>
    public const string CreateIndex = "CREATE INDEX";

    /// <summary>A <c>DROP INDEX</c> statement.</summary>
    public const string DropIndex = "DROP INDEX";

    /// <summary>Inserts externally keyed documents.</summary>
    public const string Insert = "INSERT";

    /// <summary>Inserts or wholly replaces externally keyed documents.</summary>
    public const string Upsert = "UPSERT";

    /// <summary>Partially updates documents using SET and UNSET.</summary>
    public const string Update = "UPDATE";

    /// <summary>Removes named properties in an UPDATE.</summary>
    public const string Unset = "UNSET";

    /// <summary>Deletes documents from one collection.</summary>
    public const string Delete = "DELETE";

    /// <summary>
    /// Merges source rows into a target collection by document key.
    /// </summary>
    public const string Merge = "MERGE";

    /// <summary>Projects each affected document, optionally as one RAW or VALUE expression.</summary>
    public const string Returning = "RETURNING";

    /// <summary>Supplies key and value pairs to INSERT or UPSERT.</summary>
    public const string Values = "VALUES";

    /// <summary>Selects values from one or more document collections.</summary>
    public const string Select = "SELECT";

    /// <summary>Combines query values, eliminating duplicates unless ALL is specified.</summary>
    public const string Union = "UNION";
    /// <summary>Retains values shared by both query operands.</summary>
    public const string Intersect = "INTERSECT";
    /// <summary>Removes right-operand values from the left query operand.</summary>
    public const string Except = "EXCEPT";

    /// <summary>Eliminates duplicate projected values.</summary>
    public const string Distinct = "DISTINCT";

    /// <summary>Projects one bare JSON value; RAW is a synonym.</summary>
    public const string SelectValue = "SELECT VALUE";

    /// <summary>Constructs a JSON object from named expressions.</summary>
    public const string ObjectConstructor = "OBJECT CONSTRUCTOR";

    /// <summary>Constructs a JSON array from expressions.</summary>
    public const string ArrayConstructor = "ARRAY CONSTRUCTOR";

    /// <summary>Maps qualifying elements into an array, omitting MISSING mappings.</summary>
    public const string ArrayComprehension = "ARRAY ... FOR";

    /// <summary>Returns the first qualifying array element's mapping.</summary>
    public const string FirstComprehension = "FIRST ... FOR";

    /// <summary>Describes a SELECT, INSERT, UPSERT, UPDATE, DELETE or MERGE statement without executing it.</summary>
    public const string Explain = "EXPLAIN";

    /// <summary>Introduces the source collections and iteration variables for a query.</summary>
    public const string From = "FROM";

    /// <summary>Reads a parenthesized SELECT as a source with a required alias.</summary>
    public const string DerivedFrom = "DERIVED FROM";

    /// <summary>Iterates an uncorrelated expression as a source.</summary>
    public const string ExpressionFrom = "EXPRESSION FROM";

    /// <summary>Looks up a right-hand document by scalar key.</summary>
    public const string Join = "JOIN";

    /// <summary>Looks up a document, preserving unmatched inputs.</summary>
    public const string LeftJoin = "LEFT JOIN";

    /// <summary>Looks up a document into an array.</summary>
    public const string Nest = "NEST";

    /// <summary>Looks up a document array, preserving unmatched inputs.</summary>
    public const string LeftNest = "LEFT NEST";

    /// <summary>Expands an array into inner rows.</summary>
    public const string Unnest = "UNNEST";

    /// <summary>Expands an array while preserving empty or non-array inputs.</summary>
    public const string LeftUnnest = "LEFT UNNEST";

    /// <summary>Evaluates window functions over partitions and frames.</summary>
    public const string Over = "OVER";
    /// <summary>Declares query-local windows.</summary>
    public const string Window = "WINDOW";

    /// <summary>
    /// A physical-row window frame.
    /// </summary>
    public const string WindowRows = "ROWS window frame";

    /// <summary>
    /// A window frame delimited by ordering key values.
    /// </summary>
    public const string WindowRange = "RANGE window frame";

    /// <summary>
    /// A value-distance window frame with a numeric offset.
    /// </summary>
    public const string WindowRangeOffset = "RANGE offset window frame";

    /// <summary>
    /// A window frame counting peer groups.
    /// </summary>
    public const string WindowGroups = "GROUPS window frame";

    /// <summary>
    /// Explicit member exclusion from a window frame.
    /// </summary>
    public const string WindowExclude = "EXCLUDE window frame";

    /// <summary>
    /// Explicit NULL and MISSING treatment in a window call.
    /// </summary>
    public const string WindowNullTreatment = "window NULL treatment";

    /// <summary>
    /// Explicit frame traversal direction for NTH_VALUE.
    /// </summary>
    public const string WindowFrom = "window FROM FIRST/LAST";

    /// <summary>Restricts values by a predicate.</summary>
    public const string Where = "WHERE";

    /// <summary>Tests whether any array element satisfies a predicate; SOME is a synonym.</summary>
    public const string Any = "ANY ... SATISFIES";

    /// <summary>Tests whether every array element satisfies a predicate.</summary>
    public const string Every = "EVERY ... SATISFIES";

    /// <summary>Tests whether an array is nonempty, preserving MISSING.</summary>
    public const string Exists = "EXISTS";

    /// <summary>Tests structural membership in an explicit value list or array value.</summary>
    public const string In = "IN";

    /// <summary>Tests an inclusive scalar range.</summary>
    public const string Between = "BETWEEN";

    /// <summary>Matches a string pattern with optional ESCAPE.</summary>
    public const string Like = "LIKE";

    /// <summary>Evaluates searched or simple conditional branches.</summary>
    public const string Case = "CASE";

    /// <summary>Groups values by one or more expressions.</summary>
    public const string GroupBy = "GROUP BY";

    /// <summary>Retains each group's input binding wrappers as an array.</summary>
    public const string GroupAs = "GROUP AS";

    /// <summary>Restricts grouped values by a predicate.</summary>
    public const string Having = "HAVING";

    /// <summary>Orders values by one or more expressions.</summary>
    public const string OrderBy = "ORDER BY";

    /// <summary>Limits the number of query result rows.</summary>
    public const string Limit = "LIMIT";

    /// <summary>Skips query result rows before applying LIMIT.</summary>
    public const string Offset = "OFFSET";

    /// <summary>Evaluates a query nested within another OQL expression.</summary>
    public const string Subquery = "SUBQUERY";
}
