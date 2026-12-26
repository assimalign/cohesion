using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Protocol;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents;

/// <summary>A parsed, database-scoped OQL statement and its named parameter values.</summary>
/// <remarks>
/// The document model's member of the shared <see cref="DatabaseRequest"/> family, and the request
/// root of <see cref="DocumentDatabaseSession"/> (<c>DatabaseLanguageSession&lt;DocumentQueryRequest&gt;</c>):
/// the session's typed execute member takes this type, so a request of another model does not
/// compile. The request owns its typed statement.
/// Each execution snapshots bare names ordinally, strips one optional key sigil, rejects
/// normalized collisions and unbound references before data rows are read or written,
/// and ignores unused keys. Numeric names bind their exact digits; null is a bound value.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DocumentQueryRequest")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.DocumentQueryRequest.DebugView))]
public sealed class DocumentQueryRequest : DatabaseRequest
{
    private readonly OqlQueryStatement _statement;
    private readonly IReadOnlyDictionary<string, object?>? _parameters;

    /// <summary>Creates a request from a parsed OQL statement.</summary>
    /// <param name="statement">The parsed statement.</param>
    /// <param name="parameters">Ordinal, case-sensitive parameter values, with at most one optional leading @ or $ on keys.</param>
    /// <exception cref="ArgumentNullException">The statement is null.</exception>
    public DocumentQueryRequest(OqlQueryStatement statement, IReadOnlyDictionary<string, object?>? parameters = null)
    {
        _statement = statement ?? throw new ArgumentNullException(nameof(statement));
        _parameters = parameters;
    }

    internal DocumentQueryRequest(DocumentStatement shared, IReadOnlyDictionary<string, object?>? parameters)
        : this(shared.Syntax, parameters)
    {
        Shared = shared;
    }

    /// <summary>
    /// Gets the statement that the sessions of the database share, or null when the caller brought its own syntax tree.
    /// </summary>
    internal DocumentStatement? Shared { get; }

    /// <summary>Gets the parsed OQL statement.</summary>
    public OqlQueryStatement Statement => _statement;

    /// <summary>Gets the ordinal, case-sensitive parameter map; keys may carry one leading @ or $; null when none are supplied.</summary>
    public IReadOnlyDictionary<string, object?>? Parameters => _parameters;

    /// <summary>Parses OQL text into an executable document statement request.</summary>
    /// <param name="oql">The OQL statement text.</param>
    /// <param name="parameters">Ordinal, case-sensitive parameter values, with at most one optional leading @ or $ on keys.</param>
    /// <returns>The parsed request.</returns>
    /// <exception cref="ArgumentException">The statement text is empty.</exception>
    /// <exception cref="DatabaseParseException">The statement has an error diagnostic.</exception>
    public static DocumentQueryRequest FromOql(string oql, IReadOnlyDictionary<string, object?>? parameters = null)
        => FromOql(null, oql, parameters);

    internal static DocumentQueryRequest FromOql(QueryParserOptions? options, string oql, IReadOnlyDictionary<string, object?>? parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oql);
        var statement = (OqlQueryStatement)new OqlQueryParser(allowUnregisteredFunctions: true, options).Parse(oql);
        ThrowIfInvalid(statement);
        return new DocumentQueryRequest(statement, parameters);
    }

    /// <summary>
    /// Creates the request of a text that a session runs, from the statement that the database keeps for it.
    /// </summary>
    internal static DocumentQueryRequest Read(DocumentDatabase database, string oql, IReadOnlyDictionary<string, object?>? parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(oql);
        var statement = database.ReadStatement(oql);
        ThrowIfInvalid(statement.Syntax);
        return new DocumentQueryRequest(statement, parameters);
    }

    private static void ThrowIfInvalid(OqlQueryStatement statement)
    {
        var error = statement.Diagnostics.FirstOrDefault(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        if (error is not null)
        {
            throw new DatabaseParseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.QueryRequestFromOqlDatabaseParse, error.Code, error.Message), statement.Diagnostics);
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Documents.DocumentQueryRequest _target;

        public DebugView(global::Assimalign.Cohesion.Database.Documents.DocumentQueryRequest value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Documents.Language.OqlQueryStatement Statement => _target.Statement;
    }
}
