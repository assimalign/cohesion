using System;
using System.Diagnostics;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>
/// A statement that the sessions of a database share: the syntax tree of its text and, once a planning
/// succeeded, a plan.
/// </summary>
/// <remarks>
/// The tree comes from the text alone. The plan has a key of its own, so one text can have several entries.
/// Several sessions read an entry at the same time, and none of them changes it.
/// </remarks>
[DebuggerDisplay("{Text,nq}")]
[DebuggerTypeProxy(typeof(GraphStatement.DebugView))]
internal sealed record GraphStatement : DatabaseStatementEntry
{
    private readonly int _syntaxWeight;

    private GraphStatement(string text, int weight, GqlQueryStatement syntax) : base(text, weight)
    {
        _syntaxWeight = weight;
        Syntax = syntax;
    }

    public GqlQueryStatement Syntax { get; }

    /// <summary>
    /// Gets the kept plan, or null when the entry holds the syntax tree only.
    /// </summary>
    public GraphPlannedStatement? Plan { get; private init; }

    /// <summary>
    /// Parses a text. The tree keeps less than the parser allocates.
    /// </summary>
    public static GraphStatement Parse(string text, QueryParserOptions? options)
    {
        long start = GC.GetAllocatedBytesForCurrentThread();
        var syntax = (GqlQueryStatement)new GqlQueryParser(allowCustomFunctions: true, options).Parse(text);
        long weight = GC.GetAllocatedBytesForCurrentThread() - start + sizeof(char) * (long)text.Length;
        return new GraphStatement(text, (int)Math.Min(weight, int.MaxValue), syntax);
    }

    /// <summary>
    /// Creates the entry of the same tree with a plan. The plan keeps less than the planning allocates, and
    /// the names of the parameters, which the caller allocated.
    /// </summary>
    public GraphStatement With(GraphPlannedStatement plan, long planningBytes)
    {
        long names = plan.Parameters.Sum(parameter => sizeof(char) * (long)parameter.Name.Length);
        return this with { Plan = plan, Weight = (int)Math.Min(_syntaxWeight + planningBytes + names, int.MaxValue) };
    }

    /// <summary>
    /// A plan takes the place of the entry without one, and of an older plan with the same key.
    /// </summary>
    internal override bool IsFor(DatabaseStatementEntry other)
        => base.IsFor(other) && (Plan is null || other is GraphStatement { Plan: { } plan } && Plan.HasKeyOf(plan));

    private sealed class DebugView
    {
        private readonly GraphStatement _target;

        public DebugView(GraphStatement value)
        {
            _target = value;
        }

        public string Text => _target.Text;
        public GqlQueryStatement Syntax => _target.Syntax;
        public GraphPlannedStatement? Plan => _target.Plan;
    }
}
