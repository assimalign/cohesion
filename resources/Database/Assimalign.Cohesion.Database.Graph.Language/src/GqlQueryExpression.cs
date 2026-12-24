using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Graph.Language;

/// <summary>A finite graph query or standalone transaction, catalog or schema statement in one database.</summary>
[global::System.Diagnostics.DebuggerDisplay("GqlQueryExpression")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Language.GqlQueryExpression.DebugView))]
public sealed class GqlQueryExpression : GqlExpression
{
    /// <summary>Initializes a new instance of the <see cref="GqlQueryExpression"/> class.</summary>
    /// <param name="matches">The patterns whose variables are bound before mutation or projection.</param>
    /// <param name="predicate">The optional scalar filter over matched bindings.</param>
    /// <param name="creates">The patterns inserted for each matching binding.</param>
    /// <param name="deleteVariables">The bound variables to delete.</param>
    /// <param name="detachDelete">Whether deleting nodes also deletes incident relationships.</param>
    /// <param name="projections">The result columns in source order.</param>
    /// <param name="location">The source span.</param>
    public GqlQueryExpression(IReadOnlyList<GqlPathPattern> matches, GqlExpression? predicate,
        IReadOnlyList<GqlPathPattern> creates, IReadOnlyList<string> deleteVariables, bool detachDelete,
        IReadOnlyList<GqlProjection> projections, Location? location = null)
        : this(matches is { Count: 0 } && predicate is null ? [] : [new GqlMatchClause(matches, predicate, false)],
            creates, deleteVariables, detachDelete, projections, location)
    {
    }

    /// <summary>Initializes a query with source-ordered matching clauses.</summary>
    /// <param name="matchClauses">The matching clauses evaluated before mutation or projection.</param>
    /// <param name="creates">The patterns inserted for each matching binding.</param>
    /// <param name="deleteVariables">The bound variables to delete.</param>
    /// <param name="detachDelete">Whether deleting nodes also deletes incident relationships.</param>
    /// <param name="projections">The result columns in source order.</param>
    /// <param name="location">The source span.</param>
    public GqlQueryExpression(IReadOnlyList<GqlMatchClause> matchClauses,
        IReadOnlyList<GqlPathPattern> creates, IReadOnlyList<string> deleteVariables, bool detachDelete,
        IReadOnlyList<GqlProjection> projections, Location? location = null) : base(location)
    {
        MatchClauses = matchClauses;
        Creates = creates;
        DeleteVariables = deleteVariables;
        DetachDelete = detachDelete;
        Projections = projections;
    }

    // Stages, composite queries, standalone DDL and savepoint names share one body reference.
    private readonly object? _body;

    // Only malformed hand-built combinations retain both bodies, so execution can refuse
    // them through its existing structured diagnostic instead of hiding a query operand.
    private object? QueryBody => _body is ValueTuple<GqlSchemaCommand, object?> mixed ? mixed.Item2 : _body;

    /// <summary>Initializes an explicitly grouped composite query.</summary>
    /// <param name="composite">The binary composition and its isolated operands.</param>
    /// <param name="location">The complete source span.</param>
    /// <exception cref="ArgumentNullException"><paramref name="composite"/> is null.</exception>
    public GqlQueryExpression(GqlCompositeQuery composite, Location? location = null) : this(Array.Empty<GqlStage>(), location)
    {
        ArgumentNullException.ThrowIfNull(composite);
        _body = composite;
    }

    /// <summary>Gets the binary query composition, or null when the query uses pipeline stages.</summary>
    public GqlCompositeQuery? Composite => QueryBody as GqlCompositeQuery;

    /// <summary>Initializes a source-ordered query pipeline.</summary>
    /// <param name="stages">The operations, including composite queries and NEXT segment boundaries.</param>
    /// <param name="location">The statement source span.</param>
    /// <exception cref="ArgumentNullException"><paramref name="stages"/> is null.</exception>
    public GqlQueryExpression(IReadOnlyList<GqlStage> stages, Location? location = null) : base(location)
    {
        ArgumentNullException.ThrowIfNull(stages);
        _body = stages;
        List<GqlMatchClause>? matches = null;
        List<GqlPathPattern>? creates = null;
        IReadOnlyList<string>? firstDelete = null;
        int variableCount = 0;
        GqlReturnStage? final = null;
        foreach (var stage in stages)
        {
            final = stage as GqlReturnStage;
            switch (stage)
            {
                case GqlMatchStage match:
                    (matches ??= []).Add(match.Clause);
                    break;
                case GqlInsertStage { Paths: { Count: > 0 } paths }:
                    (creates ??= []).AddRange(paths);
                    break;
                case GqlDeleteStage delete:
                    if (delete.Variables is { Count: > 0 } names)
                    {
                        firstDelete ??= names;
                        variableCount += names.Count;
                    }
                    DetachDelete |= delete.Detach;
                    break;
            }
        }
        MatchClauses = matches?.AsReadOnly() ?? ReadOnlyCollection<GqlMatchClause>.Empty;
        Creates = creates?.AsReadOnly() ?? ReadOnlyCollection<GqlPathPattern>.Empty;
        if (firstDelete is null) { DeleteVariables = ReadOnlyCollection<string>.Empty; }
        else if (firstDelete.Count == variableCount) { DeleteVariables = Array.AsReadOnly(firstDelete.ToArray()); }
        else
        {
            // Only multiple DELETE clauses need another pass. Adding one name after a large
            // clause can otherwise double the backing array just to hold that last name.
            var variables = new List<string>(variableCount);
            foreach (var stage in stages)
            {
                if (stage is GqlDeleteStage { Variables: { } names }) { variables.AddRange(names); }
            }
            DeleteVariables = variables.AsReadOnly();
        }
        Projections = final?.Projections ?? [];
        SetQuantifier = final?.SetQuantifier ?? GqlSetQuantifier.All;
        ReturnStar = final?.ReturnStar ?? false;
        GroupBy = final?.GroupBy;
        OrderBy = final?.OrderBy ?? [];
        Offset = final?.Offset;
        Limit = final?.Limit;
    }

    /// <summary>Gets the pipeline operations, including composite and NEXT stages, or an empty list for a standalone composite. Original constructors provide a single-segment facade.</summary>
    public IReadOnlyList<GqlStage> Stages
    {
        get
        {
            if (QueryBody is IReadOnlyList<GqlStage> body) { return body; }
            if (QueryBody is GqlCompositeQuery or GqlSchemaCommand or string) { return Array.Empty<GqlStage>(); }
            var stages = new List<GqlStage>();
            if (MatchClauses is not null)
            { foreach (var clause in MatchClauses) { stages.Add(new GqlMatchStage(clause)); } }
            if (Creates.Count != 0) { stages.Add(new GqlInsertStage(Creates)); }
            if (DeleteVariables.Count != 0 || DetachDelete) { stages.Add(new GqlDeleteStage(DeleteVariables, DetachDelete)); }
            if (Projections.Count != 0 || ReturnStar || SetQuantifier != GqlSetQuantifier.All || GroupBy is not null || OrderBy is null || OrderBy.Count != 0 || Offset is not null || Limit is not null)
            {
                stages.Add(new GqlReturnStage(Projections) { SetQuantifier = SetQuantifier, ReturnStar = ReturnStar,
                    GroupBy = GroupBy, OrderBy = OrderBy!, Offset = Offset, Limit = Limit });
            }
            return stages.AsReadOnly();
        }
    }

    /// <summary>Renders the semantic query tree with explicit composite grouping.</summary>
    /// <returns>The normalized GQL query, including NEXT precedence.</returns>
    public override string ToString() => SavepointName is { } name ? (TransactionCommand switch
    {
        GqlTransactionCommand.Savepoint => "SAVEPOINT",
        GqlTransactionCommand.ReleaseSavepoint => "RELEASE SAVEPOINT",
        _ => "ROLLBACK TO SAVEPOINT",
    }) + " \"" + name.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : SchemaCommand is { } schema ? schema.ToString() : CatalogSurface == GqlCatalogSurface.CurrentGraphType ? "SHOW CURRENT GRAPH TYPE" : CatalogSurface is not null || TransactionCommand != GqlTransactionCommand.None
        ? Text ?? base.ToString()! : Internal.GqlPathRenderer.RenderExpression(this);

    /// <summary>Gets SET items across all stages in source order.</summary>
    public IReadOnlyList<GqlSetItem> SetItems =>
        Array.AsReadOnly(Stages.OfType<GqlSetStage>().SelectMany(stage => stage.Items).ToArray());
    /// <summary>Gets REMOVE items across all stages in source order.</summary>
    public IReadOnlyList<GqlRemoveItem> RemoveItems =>
        Array.AsReadOnly(Stages.OfType<GqlRemoveStage>().SelectMany(stage => stage.Items).ToArray());

    /// <summary>Gets the query segments separated by explicit NEXT boundaries.</summary>
    public IReadOnlyList<GqlQuerySegment> Segments
    {
        get
        {
            var segments = new List<GqlQuerySegment>();
            var current = new List<GqlStage>();
            foreach (var stage in Stages)
            {
                if (stage is GqlNextStage) { segments.Add(new GqlQuerySegment(current.AsReadOnly())); current = []; }
                else { current.Add(stage); }
            }
            segments.Add(new GqlQuerySegment(current.AsReadOnly()));
            return segments.AsReadOnly();
        }
    }

    /// <summary>Gets the matching clauses in source order.</summary>
    public IReadOnlyList<GqlMatchClause> MatchClauses { get; }
    /// <summary>Gets the paths when there is exactly one mandatory clause; empty otherwise.</summary>
    public IReadOnlyList<GqlPathPattern> Matches => MatchClauses is [{ Optional: false } clause] ? clause.Paths : [];
    /// <summary>Gets the predicate when there is exactly one mandatory clause; null otherwise.</summary>
    public GqlExpression? Predicate => MatchClauses is [{ Optional: false } clause] ? clause.Predicate : null;
    /// <summary>Gets the patterns to insert.</summary>
    public IReadOnlyList<GqlPathPattern> Creates { get; }
    /// <summary>Gets the bound node or relationship variables to delete.</summary>
    public IReadOnlyList<string> DeleteVariables { get; }
    /// <summary>Gets whether deletion cascades to incident relationships.</summary>
    public bool DetachDelete { get; }
    /// <summary>Gets whether EXPLAIN requests a description instead of execution.</summary>
    public bool IsExplain { get; private set; }

    internal void Explain() => IsExplain = true;
    /// <summary>Gets the result projections.</summary>
    public IReadOnlyList<GqlProjection> Projections { get; }
    /// <summary>Gets the RETURN set quantifier; omitted quantifiers mean ALL.</summary>
    public GqlSetQuantifier SetQuantifier { get; init; }
    /// <summary>Gets whether RETURN * projects every named binding in declaration order.</summary>
    public bool ReturnStar { get; init; }
    /// <summary>Gets the explicit GROUP BY names or expressions; empty for (), or null for implicit grouping.</summary>
    public IReadOnlyList<GqlExpression>? GroupBy { get; init; }
    /// <summary>Gets the ORDER BY keys in priority order.</summary>
    public IReadOnlyList<GqlSortItem> OrderBy { get; init; } = [];
    /// <summary>Gets the non-negative integer literal or parameter for OFFSET (also spelled SKIP).</summary>
    public GqlExpression? Offset { get; init; }
    /// <summary>Gets the non-negative integer literal or parameter for LIMIT.</summary>
    public GqlExpression? Limit { get; init; }
    /// <summary>Gets the optional read-only catalog subject; graph clauses cannot accompany it.</summary>
    public GqlCatalogSurface? CatalogSurface { get; init; }

    /// <summary>Gets standalone schema DDL, or null for a query.</summary>
    public GqlSchemaCommand? SchemaCommand
    {
        get => _body is ValueTuple<GqlSchemaCommand, object?> mixed ? mixed.Item1 : _body as GqlSchemaCommand;
        init
        {
            if (value is null) { return; }
            var stages = Stages;
            _body = Composite is { } composite ? (value, (object)composite)
                : stages.Count != 0 ? (value, (object)stages) : value;
        }
    }

    /// <summary>Gets the transaction command, or None for an ordinary statement.</summary>
    public GqlTransactionCommand TransactionCommand { get; internal init; }

    /// <summary>Gets the decoded name for a savepoint control, or null.</summary>
    public string? SavepointName { get => _body as string; internal init { if (value is not null) { _body = value; } } }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Graph.Language.GqlQueryExpression _target;

        public DebugView(global::Assimalign.Cohesion.Database.Graph.Language.GqlQueryExpression value)
        {
            _target = value;
        }

        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Graph.Language.GqlMatchClause> MatchClauses => _target.MatchClauses;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Graph.Language.GqlPathPattern> Creates => _target.Creates;
        public global::System.Collections.Generic.IReadOnlyList<string> DeleteVariables => _target.DeleteVariables;
        public bool DetachDelete => _target.DetachDelete;
        public bool IsExplain => _target.IsExplain;
        public GqlCompositeQuery? Composite => _target.Composite;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Graph.Language.GqlProjection> Projections => _target.Projections;
        public global::Assimalign.Cohesion.Database.Graph.Language.GqlSetQuantifier SetQuantifier => _target.SetQuantifier;
        public bool ReturnStar => _target.ReturnStar;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Graph.Language.GqlExpression>? GroupBy => _target.GroupBy;
        public global::System.Collections.Generic.IReadOnlyList<global::Assimalign.Cohesion.Database.Graph.Language.GqlSortItem> OrderBy => _target.OrderBy;
        public global::Assimalign.Cohesion.Database.Graph.Language.GqlExpression? Offset => _target.Offset;
        public global::Assimalign.Cohesion.Database.Graph.Language.GqlExpression? Limit => _target.Limit;
        public global::Assimalign.Cohesion.Database.Graph.Language.GqlCatalogSurface? CatalogSurface => _target.CatalogSurface;
        public global::Assimalign.Cohesion.Database.Graph.Language.GqlTransactionCommand TransactionCommand => _target.TransactionCommand;
        public GqlSchemaCommand? SchemaCommand => _target.SchemaCommand;
        public string? Text => _target.Text;
        public global::Assimalign.Cohesion.Database.Language.Location? Location => _target.Location;
    }
}
