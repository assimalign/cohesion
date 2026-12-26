using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// A statement as its text alone describes it: the syntax tree, and what planning finds in the tree.
/// </summary>
/// <remarks>
/// Nothing in it comes from the catalog, from a snapshot or from a parameter value, so no change of the
/// database makes it wrong. Several sessions run it at the same time, and none of them changes it.
/// </remarks>
[DebuggerDisplay("{Text,nq}")]
[DebuggerTypeProxy(typeof(DocumentStatement.DebugView))]
internal sealed record DocumentStatement : DatabaseStatementEntry
{
    private IReadOnlyDictionary<OqlSelectExpression, DocumentLogicalPlan>? _selects;

    private DocumentStatement(string text, int weight, OqlQueryStatement syntax) : base(text, weight)
    {
        Syntax = syntax;
    }

    public OqlQueryStatement Syntax { get; }

    /// <summary>
    /// Gets the logical plans of the statement's selects, or null before its first planning.
    /// </summary>
    public IReadOnlyDictionary<OqlSelectExpression, DocumentLogicalPlan>? Selects => Volatile.Read(ref _selects);

    /// <summary>
    /// Parses a text. The tree and the logical plans together keep less than the parser allocates.
    /// </summary>
    public static DocumentStatement Parse(string text, QueryParserOptions? options)
    {
        long start = GC.GetAllocatedBytesForCurrentThread();
        var syntax = (OqlQueryStatement)new OqlQueryParser(allowUnregisteredFunctions: true, options).Parse(text);
        long weight = GC.GetAllocatedBytesForCurrentThread() - start + sizeof(char) * (long)text.Length;
        return new DocumentStatement(text, (int)Math.Min(weight, int.MaxValue), syntax);
    }

    public bool HasErrors() => Syntax.Diagnostics.Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

    /// <summary>
    /// Keeps the logical plans of the first planning that succeeds.
    /// </summary>
    public void Keep(IReadOnlyDictionary<OqlSelectExpression, DocumentLogicalPlan> selects)
        => Interlocked.CompareExchange(ref _selects, selects, null);

    private sealed class DebugView
    {
        private readonly DocumentStatement _target;

        public DebugView(DocumentStatement value)
        {
            _target = value;
        }

        public string Text => _target.Text;
        public OqlQueryStatement Syntax => _target.Syntax;
    }
}
