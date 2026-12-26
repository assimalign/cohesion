using System;
using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph;

/// <summary>A parsed, database-scoped GQL statement whose result is rows.</summary>
/// <remarks>
/// Node and relationship property maps bind scalar parameters; WHERE and RETURN also accept lists and maps. The
/// statement and the parameters live on <see cref="GraphRequest"/>, which a graph session's typed
/// execute member takes.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("GraphQueryRequest")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.GraphQueryRequest.DebugView))]
public sealed class GraphQueryRequest : GraphRequest
{
    /// <summary>Creates a request from a parsed GQL statement.</summary>
    /// <param name="statement">The parsed statement.</param>
    /// <param name="parameters">Named scalar, list or map bindings for $name and @name; see <see cref="GraphRequest.Parameters"/>.</param>
    /// <exception cref="ArgumentNullException">The statement is null.</exception>
    public GraphQueryRequest(GqlQueryStatement statement, IReadOnlyDictionary<string, object?>? parameters = null)
        : base(statement, parameters)
    {
    }

    /// <summary>Creates a parsed row request with explicit lower execution limits.</summary>
    /// <param name="statement">The parsed statement.</param>
    /// <param name="parameters">Optional named bindings.</param>
    /// <param name="limits">The requested limits.</param>
    /// <exception cref="ArgumentNullException">The statement or limits are null.</exception>
    public GraphQueryRequest(GqlQueryStatement statement, IReadOnlyDictionary<string, object?>? parameters, GraphQueryLimits limits)
        : base(statement, parameters, limits: limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
    }

    /// <summary>Parses a row request with explicit lower execution limits.</summary>
    /// <param name="gql">The statement text.</param>
    /// <param name="parameters">Optional named bindings.</param>
    /// <param name="limits">The requested limits.</param>
    /// <returns>The parsed request.</returns>
    /// <exception cref="ArgumentNullException">The limits are null.</exception>
    /// <exception cref="ArgumentException">The statement is empty.</exception>
    /// <exception cref="DatabaseParseException">The statement cannot be parsed.</exception>
    public static GraphQueryRequest FromGql(string gql, IReadOnlyDictionary<string, object?>? parameters, GraphQueryLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        return new(FromGql(gql, parameters).Statement, parameters, limits);
    }

    /// <summary>Parses GQL text into an executable graph statement request.</summary>
    /// <param name="gql">The GQL statement text.</param>
    /// <param name="parameters">Named scalar, list or map bindings for $name and @name; see <see cref="GraphRequest.Parameters"/>.</param>
    /// <returns>The parsed request.</returns>
    /// <exception cref="ArgumentException">The statement text is empty.</exception>
    /// <exception cref="DatabaseParseException">The statement has an error diagnostic.</exception>
    /// <exception cref="DatabaseException">
    /// The text nests deeper than the calling thread's stack lets the parser follow:
    /// <c>CG05008</c>, statement too complex. No length or nesting limit applies to label
    /// expressions or predicates, so the same text parses on a thread with more stack.
    /// </exception>
    public static GraphQueryRequest FromGql(string gql, IReadOnlyDictionary<string, object?>? parameters = null)
        => FromGql(null, gql, parameters);

    internal static GraphQueryRequest FromGql(QueryParserOptions? options, string gql, IReadOnlyDictionary<string, object?>? parameters)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(gql);
        var statement = (GqlQueryStatement)new GqlQueryParser(allowCustomFunctions: true, options).Parse(gql);
        ThrowIfInvalid(statement);
        return new GraphQueryRequest(statement, parameters);
    }

    internal static void ThrowIfInvalid(GqlQueryStatement statement)
    {
        var error = statement.FirstError;
        if (error is not null)
        {
            // The text is within the language; the thread is too small for it. That is the
            // statement-too-complex failure a planner or evaluator walk out of stack reports.
            if (error.Code == GraphStatementTooComplex.ParserCode) { throw GraphStatementTooComplex.FromParse(error); }
            throw new DatabaseParseException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.GraphQueryRequestFromGqlDatabaseParse, error.Code, error.Message), statement.Diagnostics);
        }
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.GraphQueryRequest _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.GraphQueryRequest value)
        {
            _target = value;
        }

        public global::Assimalign.Cohesion.Database.Graph.Language.GqlQueryStatement Statement => _target.Statement;
        public global::Assimalign.Cohesion.Database.Graph.Protocol.GraphQueryLimits? Limits => _target.Limits;
    }
}
