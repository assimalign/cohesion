using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Types;

using Assimalign.Cohesion.Database.Documents.Protocol;

namespace Assimalign.Cohesion.Database.Documents.Internal;

[global::System.Diagnostics.DebuggerDisplay("DocumentPlanner")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentPlanner.DebugView))]
internal sealed partial class DocumentPlanner
{
    // Fewer documents than this are read and tested directly. Looking for a better access costs more.
    internal const int FewDocuments = 16;

    // A count ends after this many entries of an index.
    private const int probeEntries = 512;

    private readonly DocumentCatalog _catalog;
    private readonly DocumentFunctionCatalog _functions;
    private readonly CancellationToken _cancellationToken;
    private readonly TransactionSnapshot _snapshot;
    private readonly IReadOnlyDictionary<string, object?>? _parameters;
    private readonly bool _estimateSinglePath;
    private readonly IReadOnlyDictionary<OqlInExpression, DocumentInList?>? _inLists;

    private readonly DocumentStatement? _shared;
    private Dictionary<OqlSelectExpression, DocumentLogicalPlan>? _selects;

    // The nested queries of the statement being planned. Null while an access is chosen again.
    private Dictionary<OqlSubqueryExpression, DocumentNestedQueryPlan>? _queries;

    // The select being planned, when it stands below EXISTS.
    private OqlQueryExpression? _existence;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentPlanner"/> class.
    /// </summary>
    /// <param name="catalog">The document catalog used to resolve collections and indexes.</param>
    /// <param name="snapshot">The transaction snapshot at which catalog metadata is read.</param>
    /// <param name="parameters">The OQL parameter values, or <see langword="null"/> when the statement supplies none.</param>
    /// <param name="cancellationToken">The statement cancellation token, including constant evaluation.</param>
    /// <param name="estimateSinglePath">Whether description planning includes uncontested estimates and ordering eligibility.</param>
    /// <param name="functions">The functions of the engine, or <see langword="null"/> for the standard functions.</param>
    /// <param name="inLists">The lists of <c>IN</c> conditions that the statement has read, or <see langword="null"/> when it has read none.</param>
    /// <param name="shared">The statement that the sessions share, or <see langword="null"/> when the caller brought its own syntax tree.</param>
    public DocumentPlanner(DocumentCatalog catalog, TransactionSnapshot snapshot, IReadOnlyDictionary<string, object?>? parameters,
        CancellationToken cancellationToken = default, bool estimateSinglePath = false, DocumentFunctionCatalog? functions = null,
        IReadOnlyDictionary<OqlInExpression, DocumentInList?>? inLists = null, DocumentStatement? shared = null)
    {
        _catalog = catalog;
        _shared = shared;
        _inLists = inLists;
        _functions = functions ?? DocumentFunctionCatalog.Standard;
        _cancellationToken = cancellationToken;
        _snapshot = snapshot;
        _parameters = parameters;
        _estimateSinglePath = estimateSinglePath;
    }

    internal DocumentStatementPlan Plan(OqlExpression expression, string? statementText = null, DocumentOperation? operation = null)
    {
        try
        {
            bool nested = expression is OqlMergeExpression or OqlInsertExpression { Select: OqlSetOperationExpression } or OqlUpsertExpression { Select: OqlSetOperationExpression } ||
                HasSubquery(expression, _cancellationToken);
            _cancellationToken.ThrowIfCancellationRequested();
            var plan = nested ? PlanNested(expression) : PlanCore(expression, operation: operation);
            if (_selects is not null) { _shared!.Keep(_selects); }
            return plan;
        }
        catch (DocumentPlanningException error) when (error.Diagnostics[0] is { Code: "CD00008", Start: int start } &&
            (statementText ?? expression.Text) is { } text && (uint)start < (uint)text.Length)
        {
            // Calls retain their canonical catalog name and full argument span in the AST.
            // Recover the written name from the statement only when catalog resolution fails.
            var lexer = new TokenLexer(text.AsSpan(start), new TokenLexerOptions { Keywords = [] });
            if (!lexer.MoveNext() || lexer.Current.Type is not (TokenType.Identifier or TokenType.QuotedIdentifier)) { throw; }
            var token = lexer.Current;
            string name = token.Type == TokenType.QuotedIdentifier
                ? token.Value[1..^1].ToString().Replace("\"\"", "\"", StringComparison.Ordinal) : token.Value.ToString();
            int line = error.Diagnostics[0].Line;
            throw UnknownFunction(name, Location.Create(line, line + TokenLexer.CountLineBreaks(token.Value), start, start + token.Value.Length));
        }
    }

    private static DocumentPlanningException UnknownFunction(string name, Location? location) =>
        new("CD00008", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.FunctionUnknown, name), location);

    private DocumentStatementPlan PlanCore(OqlExpression expression,
        IReadOnlyDictionary<OqlSubqueryExpression, DocumentNestedQueryPlan>? nested = null, IReadOnlySet<string>? outerNames = null,
        IReadOnlyDictionary<OqlQueryExpression, IReadOnlySet<string>>? queryOuterNames = null, DocumentOperation? operation = null)
    {
        var plan = PlanStatement(expression, nested, outerNames, queryOuterNames, operation);
        return nested is not null && MayContainSearch(expression) ? BindSearch(expression, plan) : plan;
    }

    private DocumentStatementPlan PlanStatement(OqlExpression expression,
        IReadOnlyDictionary<OqlSubqueryExpression, DocumentNestedQueryPlan>? nested, IReadOnlySet<string>? outerNames,
        IReadOnlyDictionary<OqlQueryExpression, IReadOnlySet<string>>? queryOuterNames, DocumentOperation? operation) => expression switch
    {
        OqlInsertExpression insert => PlanWrite(insert, insert.Collection, insert.Values, insert.Select, insert.KeyName, insert.ValueName, nested, queryOuterNames),
        OqlUpsertExpression upsert => PlanWrite(upsert, upsert.Collection, upsert.Values, upsert.Select, upsert.KeyName, upsert.ValueName, nested, queryOuterNames),
        OqlDeleteExpression delete => PlanDelete(delete),
        OqlUpdateExpression update => PlanUpdate(update),
        OqlMergeExpression merge => PlanMerge(merge, nested, queryOuterNames),
        OqlSetOperationExpression compound => PlanSetOperation(compound, nested, outerNames, queryOuterNames),
        OqlSelectExpression select when select.Bindings != select.Unnest => PlanJoins(select, nested, outerNames),
        OqlSelectExpression { Source: not null } select => PlanFrom(select, nested, outerNames),
        OqlSelectExpression select when DocumentSystemCollections.Find(select.Collection) is string name =>
            PlanSystemCollection(select, name, outerNames),
        OqlSelectExpression select => Plan(select, outerNames, operation),
        OqlCreateCollectionExpression createCollection => PlanCreateCollection(createCollection),
        OqlDropCollectionExpression dropCollection => PlanDropCollection(dropCollection),
        OqlCreateIndexExpression createIndex => PlanCreateIndex(createIndex),
        OqlDropIndexExpression dropIndex => PlanDropIndex(dropIndex),
        _ => throw new DocumentPlanningException("CD05001", ErrorMessages.DocumentPlannerPlanFailure, expression.Location),
    };

    internal DocumentPlan Plan(OqlSelectExpression query, IReadOnlySet<string>? outerNames = null, DocumentOperation? operation = null)
    {
        var logical = PlanLogical(query, outerNames);
        return PlanAccess(logical, ResolveCollection(query.Collection, query.Location), outerNames, operation);
    }

    // A repeated statement keeps the logical plans of its first planning. Only LIMIT and OFFSET can read a parameter.
    private DocumentLogicalPlan PlanSelect(OqlSelectExpression query, IReadOnlySet<string>? outerNames)
    {
        if (_shared?.Selects?.TryGetValue(query, out var known) == true)
        {
            if (query.Limit is null && query.Offset is null) { return known; }
            var evaluator = new DocumentExpressionEvaluator(DocumentSourceName.Of(query), _parameters, _cancellationToken);
            return known with { Limit = evaluator.PagingCount(query.Limit, "LIMIT"), Offset = evaluator.PagingCount(query.Offset, "OFFSET") ?? 0 };
        }
        var logical = CreateLogicalPlan(query, _cancellationToken, _parameters, _functions, outerNames);
        // The text alone decides this too: neither a parameter nor the catalog has a part in it.
        if (query.Source is null && !ReadsContent(logical.Query, outerNames)) { logical = logical with { ReadsContent = false }; }
        if (_shared is { Selects: null }) { (_selects ??= new(ReferenceEqualityComparer.Instance))[query] = logical; }
        return logical;
    }

    // One row answers EXISTS, and any row does, so the select loses its order. A group and a window need all
    // rows for the first one.
    private DocumentLogicalPlan PlanLogical(OqlSelectExpression query, IReadOnlySet<string>? outerNames)
    {
        var logical = PlanSelect(query, outerNames);
        if (!ReferenceEquals(query, _existence)) { return logical; }
        logical = logical with { Limit = Math.Min(logical.Limit ?? 1, 1), AsksForAnyRow = !logical.IsGrouped && !HasWindows(query) };
        if (!logical.AsksForAnyRow || query.OrderBy.Count == 0) { return logical; }
        query = logical.Query;
        query = new OqlSelectExpression(query.Collection, query.Alias, query.Projections, query.Predicate, [], null, [], query.IsDistinct,
            query.IsValue, query.Limit, query.Offset, query.Location, query.Unnest, source: query.Source,
            bindings: query.Bindings == query.Unnest ? null : query.Bindings, isAliasImplicit: query.IsAliasImplicit);
        return logical with
        {
            Query = query,
            OrdersByIdentity = false,
            ProjectedOrdering = [],
            ReadsContent = logical.ReadsContent && (query.Source is not null || ReadsContent(query, outerNames)),
        };
    }

    // An index has an entry for each different element of an array. One element has one entry in a document.
    private static bool HasOneEntryPerDocument(DocumentIndexPath seek)
    {
        int fixedKeys = (seek.EqualityPrefix?.Count ?? 0) + (seek.Lower is not null && seek.Lower == seek.Upper ? 1 : 0);
        for (int position = fixedKeys; position < seek.Index.Keys.Count; position++)
        { if (seek.Index.Keys[position].ArraySource is not null) { return false; } }
        return true;
    }

    // Runs again, from the same logical plan, once subqueries have supplied the lists of a deferred path.
    private DocumentPlan PlanAccess(DocumentLogicalPlan logical, DocumentCollectionMetadata collection,
        IReadOnlySet<string>? outerNames, DocumentOperation? operation)
    {
        var query = logical.Query;
        var original = logical;
        var indexes = _catalog.GetIndexes(collection.Id, _snapshot);
        var nonSourceNames = NonSourceNames(logical.UnnestVariables, outerNames);
        if (_outer is not null) { _outerScope = OuterScope(outerNames, logical.UnnestVariables); }
        var access = ChooseAccess(collection.Id, query.Predicate, DocumentSourceName.Of(query), indexes, out var accessCandidates, out var lists, nonSourceNames, query.Unnest, outerNames);
        var fallback = access as DocumentExactSpatialPath;
        access = fallback?.Input ?? access;
        if (access is DocumentIndexPath { IsPattern: true } && _outer is null) { access = WithoutBroadRange(logical, access); }
        if (access is not DocumentSpatialRangePath && !logical.OrdersByIdentity &&
            !HasWindows(logical.Query) && logical.Query.OrderBy.Count > 0 && (_estimateSinglePath || indexes.Count > 0 &&
            access is not DocumentIntersectionPath && !logical.IsGrouped && !query.IsDistinct && query.Bindings.Count == 0 &&
            logical.Query.OrderBy.All(order => order.Expression is OqlPathExpression)))
        {
            access = AnalyzeOrdering(logical, access, indexes, accessCandidates, nonSourceNames);
        }
        // The first entry of an index can be the answer, so its entries are not listed before a document is read.
        // An OFFSET counts documents, and only a list tells each of them once. With a range of ids the list ends
        // where the range costs less.
        if (logical is { AsksForAnyRow: true, Offset: 0 } && query.Bindings.Count == 0 &&
            access is DocumentIndexPath { List: null, IdentityRange: null } seek && HasOneEntryPerDocument(seek))
        { access = new DocumentOrderingPath(seek, [], new DocumentOrderedIndexCandidate(seek, new(true, "any_row"))); }
        if (fallback is not null) { access = fallback with { Input = access }; }
        for (int position = 0; position < logical.Query.OrderBy.Count; position++)
        {
            if (logical.Query.OrderBy[position].Expression is OqlCallExpression { Name: "PLANAR_DISTANCE" or "GEO_DISTANCE" } distance)
            {
                access = SpatialNearest(logical, distance, position, indexes, access, nonSourceNames, operation);
                break;
            }
            if (logical.Query.OrderBy[position].Expression is OqlCallExpression call && DocumentVectors.IsDistance(call.Name))
            {
                access = VectorAccess(logical, call, position, indexes, access);
                break;
            }
        }
        if (_estimateSinglePath && access is not (DocumentSpatialRangePath or DocumentSpatialNearestPath or DocumentExactSpatialPath))
        {
            if (logical.Query.OrderBy.Any(order => ContainsSpatial(order.Expression, true)))
            { access = new DocumentExactSpatialPath(access, "distance_order_required") { Geo = true }; }
            else if (logical.Query.Projections.Any(projection => ContainsSpatial(projection.Expression, true)))
            { access = new DocumentExactSpatialPath(access, "projection_only") { Geo = true }; }
            else if (logical.Query.OrderBy.Any(order => ContainsSpatial(order.Expression, false)))
            { access = new DocumentExactSpatialPath(access, "distance_order_required"); }
            else if (logical.Query.Projections.Any(projection => ContainsSpatial(projection.Expression, false)))
            { access = new DocumentExactSpatialPath(access, "projection_only"); }
        }
        bool hasOuterValues = _queries is not null && HasOuterValues(query, indexes, nonSourceNames, outerNames, OuterScope(outerNames, logical.UnnestVariables)) &&
            !ReadsFewDocuments(access);
        if (lists is not null || hasOuterValues) { access = new DocumentDeferredPath(access, lists ?? [], hasOuterValues, original, outerNames); }
        return new DocumentPlan(logical, collection, access);
    }

    private static DocumentCreateCollectionPlan PlanCreateCollection(OqlCreateCollectionExpression create)
    {
        ValidateCollectionName(create.Name, create);
        return new DocumentCreateCollectionPlan(create);
    }

    private static DocumentDropCollectionPlan PlanDropCollection(OqlDropCollectionExpression drop)
    {
        ValidateCollectionName(drop.Name, drop);
        return new DocumentDropCollectionPlan(drop);
    }

    private static void ValidateCollectionName(string name, OqlExpression expression)
    {
        // Match the session API's ArgumentException.ThrowIfNullOrWhiteSpace rule before either core runs.
        if (!string.IsNullOrWhiteSpace(name)) { return; }
        var location = expression.Location;
        if (expression.Text is { } text && location is not null)
        {
            // The last token is the name. Reuse the shared lexer only on this refusal path,
            // retaining the AST's statement span for other collection failures.
            foreach (var token in new TokenLexer(text, new TokenLexerOptions { Keywords = [] }))
            {
                int end = token.Position + token.Value.Length;
                if (end == location.End && token.Type == TokenType.QuotedIdentifier)
                {
                    location = Location.Create(1 + TokenLexer.CountLineBreaks(text.AsSpan(0, token.Position)),
                        location.EndLine, token.Position, end);
                    break;
                }
            }
        }
        throw new DocumentPlanningException("CD05001", ErrorMessages.CollectionNameMissing, location);
    }

    private DocumentCreateIndexPlan PlanCreateIndex(OqlCreateIndexExpression create)
    {
        DocumentSystemCollections.EnsureReadOnly(create.Collection, create.Location);
        if (string.IsNullOrWhiteSpace(create.IndexName))
        {
            throw new DocumentPlanningException("CD05001", ErrorMessages.DocumentPlannerPlanCreateIndexFailure, create.Location);
        }

        if (create.Keys.Count is < 1 or > 32)
        { throw new DocumentPlanningException("CD03022", ErrorMessages.IndexPathCount, create.Location); }
        var keys = create.Keys.Select(DocumentArrayIndexExpressions.BindKey).ToArray();
        if (keys.Count(key => key.ArraySource is not null) > 1 || create.IsUnique && keys.Any(key => key.ArraySource is not null))
        { throw new DocumentPlanningException("CD03025", ErrorMessages.ArrayIndexDefinitionInvalid, create.Location); }
        if (keys.Distinct().Count() != keys.Length)
        { throw new DocumentPlanningException("CD05001", ErrorMessages.IndexPathsDuplicate, create.Location); }
        return new DocumentCreateIndexPlan(ResolveCollection(create.Collection, create.Location), create.IndexName, keys, create.IsUnique, create.IfNotExists, create.IncludeMissing,
            create.Method == OqlIndexMethod.FullText ? DocumentTextAnalysis.AnalyzerId(create.FullTextAnalyzer) : default,
            create.Method == OqlIndexMethod.Vector ? (ushort)create.VectorDimension!.Value : default,
            create.Method == OqlIndexMethod.Vector ? DocumentVectors.Similarity(create.VectorSimilarity!) : default,
            create.Method == OqlIndexMethod.Geo ? DocumentSpatialIndexOptions.Geo : create.Method == OqlIndexMethod.Planar
                ? new DocumentSpatialIndexOptions(new DocumentPlanarOptions(create.PlanarMin!.Value, create.PlanarMax!.Value, create.PlanarBits!.Value)) : null);
    }

    private DocumentDropIndexPlan PlanDropIndex(OqlDropIndexExpression drop)
    {
        DocumentSystemCollections.EnsureReadOnly(drop.Collection, drop.Location);
        if (string.IsNullOrWhiteSpace(drop.IndexName))
        {
            throw new DocumentPlanningException("CD05001", ErrorMessages.DocumentPlannerPlanDropIndexFailure, drop.Location);
        }

        return new DocumentDropIndexPlan(ResolveCollection(drop.Collection, drop.Location), drop.IndexName, drop.IfExists);
    }

    private DocumentCollectionMetadata ResolveCollection(string name, Assimalign.Cohesion.Database.Language.Location? location)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new DocumentPlanningException("CD05001", ErrorMessages.PlannerResolveCollectionFailure, location);
        }

        return _catalog.FindCollection(name, _snapshot)
            ?? throw new DocumentPlanningException("CD01002", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.CollectionDoesNotExist, name), location);
    }

    internal static DocumentLogicalPlan CreateLogicalPlan(OqlSelectExpression query, CancellationToken cancellationToken = default,
        IReadOnlyDictionary<string, object?>? parameters = null, DocumentFunctionCatalog? functions = null, IReadOnlySet<string>? outerNames = null)
    {
        functions ??= DocumentFunctionCatalog.Standard;
        if (query.Alias is { Length: 0 })
        { throw new DocumentPlanningException("CD01023", ErrorMessages.BindingNameMissing, query.Location); }
        string sourceName = DocumentSourceName.Of(query);
        var evaluator = new DocumentExpressionEvaluator(sourceName, parameters, cancellationToken);
        long? limit = evaluator.PagingCount(query.Limit, "LIMIT");
        long offset = evaluator.PagingCount(query.Offset, "OFFSET") ?? 0;
        var variables = query.Bindings.Count == 0 ? null : new HashSet<string>(StringComparer.Ordinal) { sourceName };
        foreach (var binding in query.Bindings)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(binding.Variable))
            { throw new DocumentPlanningException("CD01023", ErrorMessages.BindingNameMissing, binding.Location); }
            if (!variables!.Add(binding.Variable))
            { throw new DocumentPlanningException("CD01023", ErrorMessages.BindingNameDuplicate, binding.Location); }
            Validate(binding.Expression, allowAggregate: false, functions: functions);
            ValidateQueryMetadata(binding.Expression, query, outerNames, binding);
        }
        foreach (var expression in query.Projections.Select(p => p.Expression).Concat(query.GroupBy)
            .Concat(query.OrderBy.Select(o => o.Expression)).Concat(new[] { query.Predicate, query.Having }).OfType<OqlExpression>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            ValidateQueryMetadata(expression, query, outerNames);
        }
        if (query.Projections.Count == 0) { throw new DocumentPlanningException("CD05001", ErrorMessages.PlannerCreateLogicalPlanFailure, query.Location); }
        if (query.IsValue && (query.Projections.Count != 1 || query.Projections[0].Alias is not null ||
            query.Projections[0].Expression is OqlStarExpression))
        {
            throw new DocumentPlanningException("CD05001", ErrorMessages.ValueProjectionInvalid, query.Location);
        }
        // An explicit projection alias is visible to ORDER BY. Other paths
        // continue to address source documents, including unprojected fields.
        var ordering = query.OrderBy.Select(order => order.Expression is OqlPathExpression { Segments.Count: 1 } path &&
            query.Projections.FirstOrDefault(projection => projection.Alias is not null && projection.Alias == path.Segments[0].Name) is { } projection
                ? new OqlOrdering(projection.Expression, order.Descending, order.NullPlacement) : order).ToArray();
        // Resolve once into the plan's existing query copy, preserving declaration provenance.
        // Group wrappers and expression equivalence then reuse the name without substrings.
        query = new OqlSelectExpression(query.Collection, sourceName, query.Projections, query.Predicate,
            query.GroupBy, query.Having, ordering, query.IsDistinct, query.IsValue, query.Limit, query.Offset, query.Location, query.Unnest, source: query.Source,
            bindings: query.Bindings == query.Unnest ? null : query.Bindings, isAliasImplicit: query.IsAliasImplicit);
        if (query.Windows.Count > 0 || HasWindows(query))
        {
            // Placement owns its refusal before grouped key validation, including
            // engine-registered aggregates unknown to the standalone grammar.
            foreach (var projection in query.Projections)
            {
                if (query.Bindings != query.Unnest && projection.Expression is OqlUnaryExpression { Operator: ".*" } qualified)
                { Validate(qualified.Operand, false, functions: functions); }
                else { Validate(projection.Expression, true, allowStar: true, functions: functions, allowWindow: true); }
            }
            foreach (var order in query.OrderBy) { Validate(order.Expression, true, functions: functions, allowWindow: true); }
            if (query.Predicate is not null) { Validate(query.Predicate, false, functions: functions); }
            foreach (var key in query.GroupBy) { Validate(key, false, functions: functions); }
            if (query.Having is not null) { Validate(query.Having, true, functions: functions); }
            ValidateWindows(query, functions, outerNames);
        }
        bool grouped = query.GroupBy.Count > 0 || query.Projections.Any(projection => ContainsAggregate(projection.Expression, functions)) ||
            (query.Having is not null && ContainsAggregate(query.Having, functions)) || query.OrderBy.Any(order => ContainsAggregate(order.Expression, functions)) ||
            ContainsWindowKeyAggregate(query, functions);
        variables?.Remove(DocumentSourceName.Of(query));
        var unnestVariables = variables;
        var groupScope = query.GroupAliases.Count > 0 || query.GroupAs is not null ? GroupScope(query, unnestVariables) : null;
        var scopes = grouped || query.IsDistinct || query.IsValue && query.OrderBy.Count > 0 ? new DocumentBindingScopes() : null;
        if (groupScope is not null) { scopes!.RegisterGroup(query, groupScope); }
        if (grouped) { scopes!.Grouping = new DocumentGrouping(query.GroupBy.Count); }
        if (grouped && (query.Windows.Count > 0 || HasWindows(query)))
        {
            var definitions = WindowDefinitions(query);
            foreach (var specification in definitions.Values.Concat(Windows(query).Select(w => ResolveWindow(w, definitions))))
            {
                foreach (var key in specification.PartitionBy.Concat(specification.OrderBy.Select(o => o.Expression)))
                {
                    ValidateGrouped(key, query, unnestVariables, scopes!, functions, groupScope, outerNames);
                    if (query.GroupAs is not null) { ValidateGroupArrayInput(key, query, scopes!, functions); }
                }
            }
        }
        if (query.Predicate is not null)
        {
            Validate(query.Predicate, allowAggregate: false, functions: functions);
        }
        foreach (var key in query.GroupBy) { Validate(key, allowAggregate: false, functions: functions); }
        if (query.Having is not null && !grouped) { throw new DocumentPlanningException("CD05001", ErrorMessages.PlannerCreateLogicalPlanFailure2, query.Having.Location); }
        var projections = new List<DocumentProjection>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var projection in query.Projections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!grouped && query.Bindings != query.Unnest && projection.Expression is OqlUnaryExpression { Operator: ".*" } qualified)
            { Validate(qualified.Operand, allowAggregate: false, functions: functions); }
            else { Validate(projection.Expression, allowAggregate: true, allowStar: !grouped, functions: functions, allowWindow: true); }
            if (grouped) { ValidateGrouped(projection.Expression, query, unnestVariables, scopes!, functions, groupScope, outerNames); }
            if (query.GroupAs is not null) { ValidateGroupArrayInput(projection.Expression, query, scopes!, functions); }
            string name = query.IsValue ? "value" : projection.Alias ?? projection.Expression switch
            {
                OqlStarExpression or OqlUnaryExpression { Operator: ".*" } => "document",
                OqlPathExpression path => path.Segments.LastOrDefault().Name ?? $"column{projections.Count + 1}",
                OqlNavigationExpression { Member: { } member } => member,
                OqlWindowExpression window => window.Call.Name.ToLowerInvariant(),
                OqlCallExpression call => call.Name.ToLowerInvariant(),
                OqlMetaExpression meta => meta.Member!,
                _ => $"column{projections.Count + 1}",
            };
            if (!names.Add(name))
            {
                throw new DocumentPlanningException("CD01003", string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.PlannerCreateLogicalPlanFailure3, name), projection.Expression.Location);
            }
            projections.Add(new DocumentProjection(name, projection.Expression,
                groupScope is null ? StaticType(projection.Expression, functions) : GroupProjectionType(projection.Expression, query, functions)));
        }
        if (query.Having is not null)
        {
            Validate(query.Having, allowAggregate: true, functions: functions);
            ValidateGrouped(query.Having, query, unnestVariables, scopes!, functions, groupScope, outerNames);
            if (query.GroupAs is not null) { ValidateGroupArrayInput(query.Having, query, scopes!, functions); }
        }
        foreach (var order in query.OrderBy)
        {
            if (order.NullPlacement is not (OqlNullPlacement.Default or OqlNullPlacement.First or OqlNullPlacement.Last))
            { throw new DocumentPlanningException("CD01032", ErrorMessages.NullPlacementInvalid, order.Expression.Location); }
            if (query.IsDistinct && !query.Projections.Any(projection =>
                EquivalentGroupedExpression(projection.Expression, order.Expression, query, unnestVariables, scopes!)))
            {
                throw new DocumentPlanningException("CD01014", ErrorMessages.DistinctOrderNotProjected, order.Expression.Location);
            }
            Validate(order.Expression, allowAggregate: true, functions: functions, allowWindow: true);
            if (grouped) { ValidateGrouped(order.Expression, query, unnestVariables, scopes!, functions, groupScope, outerNames); }
            if (query.GroupAs is not null) { ValidateGroupArrayInput(order.Expression, query, scopes!, functions); }
        }
        bool ordersByIdentity = !HasWindows(query) && !grouped && !query.IsDistinct &&
            query.OrderBy is [{ Expression: OqlMetaExpression { Member: "id" } identity }] &&
            IsLocalMetadata(identity, DocumentSourceName.Of(query));
        var projectedOrdering = query.IsValue ? query.OrderBy.Select(order =>
            EquivalentGroupedExpression(query.Projections[0].Expression, order.Expression, query, unnestVariables, scopes!)).ToArray() : [];
        return new DocumentLogicalPlan(query, projections, scopes?.Grouping, limit, offset, unnestVariables, ordersByIdentity, projectedOrdering);
    }

    private DocumentAccessPath ChooseAccess(Guid collectionId, OqlExpression? predicate, string? alias, IReadOnlyList<DocumentIndexMetadata> indexes,
        out List<(DocumentIndexPath Path, int Prefix, bool Range)> analyzed, out List<OqlInExpression>? lists,
        IReadOnlySet<string>? variables = null, IReadOnlyList<OqlUnnestExpression>? unnest = null, IReadOnlySet<string>? outerNames = null)
    {
        string? reason = null;
        var ids = IdentityRange(predicate, alias);
        var spatial = unnest is { Count: > 0 } ? null : SpatialRange(predicate, alias, indexes, variables, ref reason);
        var input = ChooseScalarAccess(collectionId, predicate, alias, ids, indexes, out analyzed, out lists, variables, unnest, outerNames);
        if (spatial is not null)
        {
            // Nothing counts the documents of a spatial range before they are read. A range of ids limits them.
            if (input is DocumentScanPath || !IsFew(ref input, collectionId, rows: 1, out _))
            {
                analyzed = [];
                return ids is null ? spatial : spatial with { IdentityRange = ids };
            }
            reason = "few_documents";
        }
        if (ids is not null) { input = input with { IdentityRange = ids }; }
        // Reading a few known documents costs less than choosing again.
        if (Expected(input) < FewDocuments) { lists = null; }
        if (!_estimateSinglePath) { return input; }
        bool geo = ContainsSpatial(predicate, true);
        return geo || ContainsSpatial(predicate, false)
            ? new DocumentExactSpatialPath(input, reason ?? "mandatory_conjunct_required") { Geo = geo } : input;
    }

    private DocumentAccessPath ChooseScalarAccess(Guid collectionId, OqlExpression? predicate, string? alias, RecordNameRange? ids,
        IReadOnlyList<DocumentIndexMetadata> indexes,
        out List<(DocumentIndexPath Path, int Prefix, bool Range)> analyzed, out List<OqlInExpression>? lists,
        IReadOnlySet<string>? variables, IReadOnlyList<OqlUnnestExpression>? unnest, IReadOnlySet<string>? outerNames)
    {
        var candidates = new List<(DocumentIndexPath Path, int Prefix, bool Range)>();
        analyzed = candidates;
        lists = null;
        // A range leaves out the named documents outside it. No index reads less than one named document.
        var identities = Identities(predicate, alias);
        if (ids is not null) { identities = identities?.Where(ids.Contains).ToArray(); }
        if (identities is { Count: < 2 }) { return new DocumentIdentityPath(identities); }
        var limited = identities is null && ids is not null
            ? new DocumentScanPath { Estimate = _catalog.CountDocuments(collectionId, ids) } : null;
        // The value of an IN term is the array of the list's scalars, and that of a LIKE term is its range.
        var predicates = new List<(string Path, string Operator, object Value)>();
        List<(OqlInExpression Expression, string Path)>? outerLists = null;
        if (predicate is not null)
        {
            Collect(predicate);
            if (outerLists is not null) { AddOuterLists(predicates, null, null); }
            if (_outer is not null && HasConflict(predicates)) { return new DocumentIdentityPath([]); }
        }
        bool isImpossible = false;
        DocumentIndexPath? best = null;
        int bestPrefix = -1;
        bool bestRange = false;
        long bestCost = long.MaxValue;
        var scopes = unnest is { Count: > 0 } || HasArrayPredicate(predicate)
            ? ArrayScopes(predicate, alias, variables, unnest, outerNames).ToArray() : null;
        foreach (var index in indexes.OrderBy(index => index.Name, StringComparer.Ordinal))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (index.AnalyzerId != 0 || index.Dimension != 0 || index.Spatial is not null) { continue; }
            // Paths is empty for array indexes. Scalar-only queries never allocate
            // array scope state or enumerate keys merely to detect an array key.
            if (index.Paths.Count > 0) { AddCandidate(index, null); continue; }
            if (scopes is null) { continue; }
            AddArrayCandidates(index);
            if (isImpossible) { return new DocumentIdentityPath([]); }
        }

        // Keep captured array-key detection state off the scalar iteration path.
        void AddArrayCandidates(DocumentIndexMetadata index)
        {
            var array = index.Keys.FirstOrDefault(key => key.ArraySource is not null);
            if (array is null) { return; }
            foreach (var scope in scopes)
            {
                if (IndexPath(scope.Source, alias) != array.ArraySource ||
                    !WhenImplied(array.When, scope.Predicate, scope.Variable)) { continue; }
                // Each ANY is a separate witness. Combining terms from separate scopes
                // would lose documents whose two predicates match different elements.
                var elementTerms = new List<(string Path, string Operator, object Value)>();
                Collect(scope.Predicate, scope.Variable, elementTerms);
                if (outerLists is not null) { AddOuterLists(elementTerms, index, scope.Variable); }
                if (_outer is not null && HasConflict(elementTerms)) { isImpossible = true; return; }
                if (!elementTerms.Any(term => term.Path == array.Path)) { continue; }
                AddCandidate(index, elementTerms);
            }
        }

        // A list of an outer document costs a table in each run. It has to seek an index for that.
        void AddOuterLists(List<(string Path, string Operator, object Value)> terms, DocumentIndexMetadata? arrayIndex, string? elementVariable)
        {
            foreach (var (expression, path) in outerLists!)
            {
                if (arrayIndex is { } array ? Reaches(array, path, predicates, terms) : ReachesAny(indexes, path, predicates))
                { AddList(terms, path, List(expression, elementVariable)); }
            }
            outerLists = null;
        }

        void AddCandidate(DocumentIndexMetadata index, List<(string Path, string Operator, object Value)>? elementTerms)
        {
            var prefix = new List<object>();
            DocumentIndexList? list = null;
            DocumentSeekBound? lower = null;
            DocumentSeekBound? upper = null;
            bool isPattern = false;
            foreach (var key in index.Keys)
            {
                var terms = key.ArraySource is null ? predicates : elementTerms!;
                var usable = terms.Where(term => term.Path == key.Path).ToArray();
                var equality = usable.FirstOrDefault(term => term.Operator == "=");
                if (equality.Value is not null) { prefix.Add(equality.Value); continue; }
                if (list is null)
                {
                    foreach (var term in usable)
                    {
                        if (term.Value is object[] values && (list is null || values.Length < list.Values.Count))
                        { list = new DocumentIndexList(prefix.Count, values); }
                    }
                    if (list is not null) { continue; }
                }
                isPattern = prefix.Count == 0 && list is null && usable.All(term => term.Value is DocumentTextRange);
                foreach (var term in usable)
                {
                    if (term.Value is DocumentTextRange texts)
                    {
                        lower = Tighter(lower, texts.Lower, isLower: true);
                        if (texts.Upper is { } end) { upper = Tighter(upper, end, isLower: false); }
                    }
                    if (term.Operator is ">" or ">=")
                    { lower = Tighter(lower, new DocumentSeekBound(term.Value, term.Operator == ">="), isLower: true); }
                    if (term.Operator is "<" or "<=")
                    { upper = Tighter(upper, new DocumentSeekBound(term.Value, term.Operator == "<="), isLower: false); }
                }
                break;
            }
            bool range = lower is not null || upper is not null;
            if (prefix.Count == 0 && !range && list is null) { return; }
            // Keep the single-key plan's bound shape for callers inspecting it.
            DocumentIndexPath candidate;
            if (index.Keys.Count == 1 && prefix.Count == 1)
            { candidate = new DocumentIndexPath(index, new DocumentSeekBound(prefix[0], true), new DocumentSeekBound(prefix[0], true)); }
            else { candidate = new DocumentIndexPath(index, lower, upper, prefix.AsReadOnly()) { List = list, IsPattern = isPattern }; }
            candidates.Add((candidate, list is null ? prefix.Count : prefix.Count + 1, range));
        }
        if (_queries is not null) { lists = DeferredLists(predicate, alias, indexes, variables, predicates); }
        if (candidates.Count == 0) { return identities is null ? limited ?? new DocumentScanPath() : new DocumentIdentityPath(identities); }
        if (candidates.Count == 1 && !_estimateSinglePath && identities is null && limited is null && lists is null && _outer is null) { return candidates[0].Path; }
        var probed = new List<DocumentIndexPath>(candidates.Count);
        for (int i = 0; i < candidates.Count; i++)
        {
            var (path, prefix, range) = candidates[i];
            var index = path.Index;
            var candidate = Estimated(path);
            candidates[i] = (candidate, prefix, range);
            probed.Add(candidate);
            long cost = Cost(candidate);
            bool better = best is null || cost < bestCost || cost == bestCost &&
                (prefix > bestPrefix || prefix == bestPrefix &&
                    (range && !bestRange || range == bestRange && index.IsUnique && !best.Index.IsUnique));
            if (!better) { continue; }
            best = candidate;
            bestCost = cost;
            bestPrefix = prefix;
            bestRange = range;
        }
        // A named document costs what the document of one index entry costs.
        if (identities is not null && identities.Count <= bestCost) { return new DocumentIdentityPath(identities); }
        if (limited is not null && Expected(limited) <= bestCost) { return limited; }
        // Exact, comparable inputs bound the extra index work. Tiny selective inputs
        // are cheaper to filter directly; incomplete probes retain a single driver.
        var selected = best!;
        if (selected.Estimate is not { IsComplete: true, Count: >= FewDocuments }) { return selected; }
        var inputs = new List<DocumentIndexPath> { selected };
        var covered = new HashSet<string>(ConstrainedPaths(selected), StringComparer.Ordinal);
        foreach (var candidate in probed.OrderBy(path => path.Estimate!.Value.Count)
            .ThenBy(path => path.Index.Name, StringComparer.Ordinal))
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (ReferenceEquals(candidate, selected) || candidate.Estimate is not { IsComplete: true } count ||
                count.Count > bestCost * 2) { continue; }
            var paths = ConstrainedPaths(candidate).ToArray();
            if (paths.All(covered.Contains)) { continue; }
            inputs.Add(candidate);
            covered.UnionWith(paths);
            if (inputs.Count == 4) { break; }
        }
        return inputs.Count == 1 ? selected : new DocumentIntersectionPath(inputs.AsReadOnly());

        void Collect(OqlExpression expression, string? elementVariable = null,
            List<(string Path, string Operator, object Value)>? destination = null)
        {
            destination ??= predicates;
            if (expression is OqlBetweenExpression { Negated: false, Operand: OqlPathExpression rangePath } between &&
                IsKnown(between.Lower, elementVariable) && IsKnown(between.Upper, elementVariable))
            {
                if (!TryEvaluateBound(between.Lower, alias, out var lower) || !TryEvaluateBound(between.Upper, alias, out var upper)) { return; }
                string? name = TermPath(rangePath, alias, variables, elementVariable);
                if (name is not null && lower is bool or decimal or string && upper is bool or decimal or string)
                {
                    destination.Add((name, ">=", lower));
                    destination.Add((name, "<=", upper));
                }
                return;
            }
            if (expression is OqlInExpression { Negated: false, Operand: OqlPathExpression listPath } membership)
            {
                if (TermPath(listPath, alias, variables, elementVariable) is not { } listName) { return; }
                if (IsOuterList(membership)) { (outerLists ??= []).Add((membership, listName)); }
                else { AddList(destination, listName, List(membership)); }
                return;
            }
            if (expression is OqlLikeExpression { Operand: OqlPathExpression textPath } like)
            {
                if (TermPath(textPath, alias, variables, elementVariable) is not { } textName || LikeRange(like, alias, elementVariable) is not { } range) { return; }
                destination.Add(range.Upper is { Inclusive: true } ? (textName, "=", range.Lower.Value) : (textName, "LIKE", range));
                return;
            }
            if (expression is not OqlBinaryExpression binary) { return; }
            if (binary.Operator == "AND") { Collect(binary.Left, elementVariable, destination); Collect(binary.Right, elementVariable, destination); return; }
            if (binary.Operator is not ("=" or ">" or ">=" or "<" or "<=")) { return; }
            OqlPathExpression? path = binary.Left as OqlPathExpression;
            OqlExpression constant = binary.Right;
            string operation = binary.Operator;
            if ((path is null || IsKnown(path, elementVariable)) && binary.Right is OqlPathExpression rightPath)
            {
                path = rightPath;
                constant = binary.Left;
                operation = operation switch { ">" => "<", ">=" => "<=", "<" => ">", "<=" => ">=", _ => operation };
            }
            if (path is null || !IsKnown(constant, elementVariable)) { return; }
            if (!TryEvaluateBound(constant, alias, out var value)) { return; }
            string? pathName = TermPath(path, alias, variables, elementVariable);
            if (pathName is not null && value is bool or decimal or string)
            {
                destination.Add((pathName, operation, value));
            }
        }
    }

    // An array or object has no complete index key, so a list that holds one stays with the predicate.
    private static void AddList(List<(string Path, string Operator, object Value)> terms, string path, DocumentInList? list)
    {
        if (list is not { Composites.Count: 0, Scalars: { Length: > 0 } scalars }) { return; }
        terms.Add(scalars.Length == 1 ? (path, "=", scalars[0]) : (path, "IN", scalars));
    }

    // The key of an index that a path stands for: a path in the document, or one in the element of ANY and
    // UNNEST. An empty path is the element itself. Null for a path that belongs to neither.
    private static string? TermPath(OqlPathExpression path, string? alias, IReadOnlySet<string>? variables, string? elementVariable)
    {
        if (elementVariable is null) { return IsVariablePath(path, variables) ? null : IndexPath(path, alias); }
        return path.Segments.Count == 0 || path.Segments[0].Name != elementVariable ? null : IndexPath(path, elementVariable) ?? string.Empty;
    }

    private bool TryEvaluateBound(OqlExpression expression, string? alias, out object? value)
    {
        try
        {
            value = (_outer ?? new DocumentExpressionEvaluator(alias, _parameters, _cancellationToken)).Evaluate(expression, default);
            return true;
        }
        catch (DocumentPlanningException)
        {
            // Bounds are speculative: a skipped branch or empty candidate set may never
            // evaluate this expression. Leave its error to the full residual predicate.
            // Cancellation and infrastructure failures still propagate.
            value = null;
            return false;
        }
    }

    private DocumentIndexPath Estimated(DocumentIndexPath path) => path.Estimate is null
        ? Counted(path, (int)Math.Clamp(_most + 1, FewDocuments + 1, probeEntries)) : path;

    // A long list is sampled, except where its exact number is asked for.
    private DocumentIndexPath Counted(DocumentIndexPath path, int entries, bool isSample = true)
    {
        if (path.List is not { } list)
        {
            return path with
            {
                Estimate = _catalog.CountIndexRange(path.Index, path.EqualityPrefix ?? [], path.Lower?.Value,
                    path.Lower?.Inclusive ?? false, path.Upper?.Value, path.Upper?.Inclusive ?? false,
                    _snapshot, _cancellationToken, entries),
            };
        }
        var estimate = _catalog.CountIndexSeeks(path.Index, path.EqualityPrefix ?? [], list, path.Lower?.Value,
            path.Lower?.Inclusive ?? false, path.Upper?.Value, path.Upper?.Inclusive ?? false,
            _snapshot, out bool sampled, _cancellationToken, entries, isSample);
        return path with { Estimate = estimate, IsSampled = sampled };
    }

    // The number of documents an access reads. Null when no probe has found an end.
    internal static long? Expected(DocumentAccessPath access) => access switch
    {
        DocumentIdentityPath identity => identity.Ids.Count,
        DocumentScanPath { Estimate: { } range } => range.Count,
        DocumentIndexPath { Estimate: { } estimate } path when estimate.IsComplete || path.IsSampled => estimate.Count,
        DocumentIntersectionPath both => both.Inputs.Min(Expected),
        _ => null,
    };

    private static long Cost(DocumentIndexPath path)
    {
        // A pattern can match the whole collection. Any other limit goes first while its end is not known.
        long entries = Expected(path) ?? (path.IsPattern ? int.MaxValue : Math.Max(1024, path.Estimate!.Value.Count * 2));
        // Each value of a list costs one descent, whether or not it finds an entry.
        return path.List is { } list ? entries + list.Values.Count : entries;
    }

    private static IEnumerable<string> ConstrainedPaths(DocumentIndexPath path)
    {
        int count = path.EqualityPrefix?.Count ?? 0;
        if (path.List is not null) { count++; }
        if (path.Lower is not null || path.Upper is not null) { count++; }
        for (int i = 0; i < count; i++)
        {
            var key = path.Index.Keys[i];
            yield return key.ArraySource is null ? key.Path : $"DISTINCT ARRAY {key.Path} IN {key.ArraySource}";
        }
    }

    private static DocumentSeekBound Tighter(DocumentSeekBound? current, DocumentSeekBound candidate, bool isLower)
    {
        if (current is null) { return candidate; }
        int comparison = DocumentExpressionEvaluator.Compare(candidate.Value, current.Value.Value);
        return comparison == 0 ? new DocumentSeekBound(candidate.Value, current.Value.Inclusive && candidate.Inclusive) :
            (isLower ? comparison > 0 : comparison < 0) ? candidate : current.Value;
    }

    internal static string? IndexPath(OqlPathExpression path, string? alias)
    {
        int start = alias is not null && path.Segments.Count > 0 && path.Segments[0].Name == alias ? 1 : 0;
        var builder = new StringBuilder();
        for (int i = start; i < path.Segments.Count; i++)
        {
            var segment = path.Segments[i];
            if (segment.Name is string name)
            {
                if (CanUseDottedSegment(name))
                {
                    if (builder.Length > 0) { builder.Append('.'); }
                    builder.Append(name);
                }
                else
                {
                    builder.Append("['").Append(name.Replace("'", "''", StringComparison.Ordinal)).Append("']");
                }
            }
            else { builder.Append('[').Append(segment.Index).Append(']'); }
        }
        return builder.Length == 0 ? null : builder.ToString();
    }

    private static bool CanUseDottedSegment(string name)
    {
        if (name.Length == 0 || !(char.IsLetter(name[0]) || name[0] == '_')) { return false; }
        for (int i = 1; i < name.Length; i++)
        {
            if (!(char.IsLetterOrDigit(name[i]) || name[i] == '_')) { return false; }
        }
        return true;
    }

    internal static bool IsConstant(OqlExpression expression) => IsConstant(expression, null);

    private static bool IsConstant(OqlExpression expression, DocumentBindingScope? bound)
    {
        // Keep scalar/index planning independent of closure escape decisions after
        // mixed correlated workloads. Capturing bound in All allocates a frame even
        // on literal branches when the JIT cannot eliminate that shared frame.
        switch (expression)
        {
            case OqlComprehensionExpression comprehension:
                return IsConstant(comprehension.Collection, bound) &&
                    IsConstant(comprehension.Projection, new DocumentBindingScope(comprehension.Variable, bound)) &&
                    (comprehension.Predicate is null || IsConstant(comprehension.Predicate, new DocumentBindingScope(comprehension.Variable, bound)));
            case OqlQuantifiedExpression quantified:
                return IsConstant(quantified.Collection, bound) &&
                    IsConstant(quantified.Predicate, new DocumentBindingScope(quantified.Variable, bound));
            case OqlPathExpression { Segments.Count: > 0 } path:
                return DocumentBindingScope.Resolve(bound, path.Segments[0].Name, out _) is not null;
            case OqlInExpression or OqlBetweenExpression or OqlLikeExpression or OqlCaseExpression or OqlNavigationExpression:
                foreach (var child in PredicateChildren(expression)) { if (!IsConstant(child, bound)) { return false; } }
                return true;
            case OqlMetaExpression { Arguments: [OqlPathExpression { Segments: [{ Name: { } source }] }] }:
                return DocumentBindingScope.Resolve(bound, source, out _) is not null;
            case OqlLiteralExpression or OqlMissingExpression or OqlParameterExpression:
                return true;
            case OqlArrayExpression array:
                for (int index = 0; index < array.Elements.Count; index++) { if (!IsConstant(array.Elements[index], bound)) { return false; } }
                return true;
            case OqlObjectExpression obj:
                for (int index = 0; index < obj.Members.Count; index++) { if (!IsConstant(obj.Members[index].Value, bound)) { return false; } }
                return true;
            case OqlUnaryExpression unary:
                return IsConstant(unary.Operand, bound);
            case OqlBinaryExpression binary:
                return IsConstant(binary.Left, bound) && IsConstant(binary.Right, bound);
            default:
                return false;
        }
    }

    internal static bool ContainsAggregate(OqlExpression expression, DocumentFunctionCatalog? functions = null)
    {
        functions ??= DocumentFunctionCatalog.Standard;
        return expression switch
        {
            OqlComprehensionExpression or OqlQuantifiedExpression or OqlInExpression or OqlBetweenExpression or OqlLikeExpression or OqlCaseExpression or
                OqlNavigationExpression => PredicateChildren(expression).Any(child => ContainsAggregate(child, functions)),
            OqlArrayExpression array => array.Elements.Any(child => ContainsAggregate(child, functions)),
            OqlObjectExpression obj => obj.Members.Any(member => ContainsAggregate(member.Value, functions)),
            OqlWindowExpression window => WindowChildren(window).Any(child => ContainsAggregate(child, functions)),
            OqlCallExpression call => functions.IsAggregate(call.Name) || call.Arguments.Any(child => ContainsAggregate(child, functions)),
            OqlBinaryExpression binary => ContainsAggregate(binary.Left, functions) || ContainsAggregate(binary.Right, functions),
            OqlUnaryExpression unary => ContainsAggregate(unary.Operand, functions),
            _ => false,
        };
    }

    private static void Validate(OqlExpression expression, bool allowAggregate, bool allowStar = false, DocumentFunctionCatalog? functions = null, bool allowWindow = false)
    {
        functions ??= DocumentFunctionCatalog.Standard;
        switch (expression)
        {
            case OqlWindowExpression window:
                if (!allowWindow) { throw new DocumentPlanningException("CD01044", ErrorMessages.WindowPlacementInvalid, window.Location); }
                ValidateWindowCall(window, functions);
                foreach (var child in WindowChildren(window))
                {
                    ValidateNoNestedWindow(child);
                    Validate(child, true, allowStar: child is OqlStarExpression && functions.IsAggregate(window.Call.Name) &&
                        window.Call.Arguments.Count == 1 && ReferenceEquals(window.Call.Arguments[0], child), functions: functions);
                }
                return;
            case OqlComprehensionExpression comprehension:
                if (comprehension.Variable.Length == 0)
                { throw new DocumentPlanningException("CD01027", ErrorMessages.ComprehensionBindingInvalid, comprehension.Location); }
                foreach (var child in PredicateChildren(comprehension)) { Validate(child, allowAggregate, functions: functions); }
                return;
            case OqlQuantifiedExpression quantified:
                Validate(quantified.Collection, allowAggregate, functions: functions);
                Validate(quantified.Predicate, allowAggregate, functions: functions);
                return;
            case OqlInExpression or OqlBetweenExpression or OqlLikeExpression or OqlCaseExpression or OqlNavigationExpression:
                foreach (var child in PredicateChildren(expression)) { Validate(child, allowAggregate, functions: functions, allowWindow: allowWindow); }
                return;
            case OqlSubqueryExpression:
            case OqlLiteralExpression or OqlMissingExpression or OqlParameterExpression or OqlPathExpression or OqlMetaExpression:
                return;
            case OqlArrayExpression array:
                foreach (var element in array.Elements) { Validate(element, allowAggregate, functions: functions, allowWindow: allowWindow); }
                return;
            case OqlObjectExpression obj:
                foreach (var member in obj.Members) { Validate(member.Value, allowAggregate, functions: functions, allowWindow: allowWindow); }
                return;
            case OqlStarExpression when allowStar:
                return;
            case OqlBinaryExpression binary when binary.Operator is "IS DISTINCT FROM" or "IS NOT DISTINCT FROM" or "AND" or "OR" or "=" or "!=" or "<>" or "<" or "<=" or ">" or ">=" or "+" or "-" or "*" or "/" or "%":
                Validate(binary.Left, allowAggregate, functions: functions, allowWindow: allowWindow);
                Validate(binary.Right, allowAggregate, functions: functions, allowWindow: allowWindow);
                return;
            case OqlUnaryExpression { Operator: ".*" }:
                throw new DocumentPlanningException("CK00001", ErrorMessages.QualifiedStarDeferred, expression.Location);
            case OqlUnaryExpression unary when unary.Operator is "+" or "-" or "NOT" or "EXISTS" or "IS NULL" or "IS NOT NULL" or "IS MISSING" or "IS NOT MISSING" or "IS VALUED" or "IS NOT VALUED":
                Validate(unary.Operand, allowAggregate, functions: functions, allowWindow: allowWindow);
                return;
            case OqlCallExpression call:
                if (OqlFunctions.Find(call.Name)?.WindowKind is not (null or OqlWindowFunctionKind.None))
                { throw new DocumentPlanningException("CD01044", ErrorMessages.WindowPlacementInvalid, call.Location); }
                if (call.Quantifier != OqlAggregateQuantifier.None &&
                    (call.Quantifier is not (OqlAggregateQuantifier.All or OqlAggregateQuantifier.Distinct) ||
                     call.Arguments.Count != 1 || call.Arguments[0] is OqlStarExpression ||
                     DocumentFunctionCatalog.IsSpecial(call.Name) || functions.HasName(call.Name) && !functions.IsAggregate(call.Name)))
                { throw new DocumentPlanningException("CD01029", ErrorMessages.AggregateQuantifierInvalid, call.Location); }
                if (DocumentFunctionCatalog.IsSpecial(call.Name))
                {
                    var form = OqlFunctions.Find(call.Name);
                    if (call.Name == "META" || form is null || !form.AcceptsArity(call.Arguments.Count))
                    { throw new DocumentPlanningException("CD05001", ErrorMessages.FunctionArgumentsInvalid, call.Location); }
                    foreach (var argument in call.Arguments) { Validate(argument, allowAggregate, functions: functions, allowWindow: allowWindow); }
                    return;
                }
                bool star = call.Arguments.Count == 1 && call.Arguments[0] is OqlStarExpression;
                var function = functions.Find(call.Name, star ? 0 : call.Arguments.Count);
                if (function is null)
                {
                    if (OqlFunctions.Find(call.Name) is not null)
                    { throw new DocumentPlanningException("CD05001", ErrorMessages.FunctionArgumentsInvalid, call.Location); }
                    if (!functions.HasName(call.Name)) { throw UnknownFunction(call.Name, call.Location); }
                    throw new DocumentPlanningException("CD00006",
                        string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.FunctionArityInvalid, call.Name), call.Location);
                }
                bool aggregate = function.Kind == DocumentFunctionKind.Aggregate;
                if (aggregate && (!allowAggregate || function.MinimumArguments == 0 && !star) || star && (!aggregate || function.MinimumArguments != 0))
                { throw new DocumentPlanningException("CD05001", ErrorMessages.DocumentPlannerValidateFailure, call.Location); }
                for (int index = 0; index < call.Arguments.Count; index++)
                {
                    Validate(call.Arguments[index], !aggregate && allowAggregate, allowStar: star, functions: functions, allowWindow: !aggregate && allowWindow);
                    if (!star) { ValidateFunctionKind(function, index, call.Arguments[index]); }
                }
                return;
            default:
                throw new DocumentPlanningException("CD05001", ErrorMessages.DocumentPlannerValidateFailure, expression.Location);
        }
    }

    // Refuses what a group has no value for, and records in the grouping where each value comes from.
    private static void ValidateGrouped(OqlExpression expression, OqlSelectExpression query, IReadOnlySet<string>? variables,
        DocumentBindingScopes scopes, DocumentFunctionCatalog functions, DocumentBindingScope? bound = null, IReadOnlySet<string>? outerNames = null)
    {
        if (expression is OqlSubqueryExpression subquery)
        {
            if (IsGroupKey(expression, query, variables, scopes, bound)) { return; }
            ValidateGroupedCaptures(subquery.Query, query, variables, scopes, functions, bound, outerNames);
            return;
        }
        if (expression is OqlMetaExpression { Arguments.Count: 1 } meta &&
            meta.Arguments[0] is OqlPathExpression { Segments.Count: 1 } metadataSource &&
            metadataSource.Segments[0].Name is string metadataName && metadataName != (DocumentSourceName.Of(query)) &&
            variables?.Contains(metadataName) != true && outerNames?.Contains(metadataName) == true) { return; }
        if (expression is OqlPathExpression { Segments.Count: > 0 } path &&
            (DocumentBindingScope.Resolve(bound, path.Segments[0].Name, out _) is not null ||
             path.Segments[0].Name is string outerName && outerName != (DocumentSourceName.Of(query)) &&
                variables?.Contains(outerName) != true && outerNames?.Contains(outerName) == true)) { return; }
        // PostgreSQL parse_agg.c:1439-1452 adjusts grouping expressions to the current
        // scope before matching. An inner t must never stand in for an outer field t.
        if (IsGroupKey(expression, query, variables, scopes, bound)) { return; }
        if (expression is OqlComprehensionExpression comprehension)
        {
            ValidateGrouped(comprehension.Collection, query, variables, scopes, functions, bound, outerNames);
            var inner = scopes.Enter(comprehension, comprehension.Variable, bound);
            ValidateGrouped(comprehension.Projection, query, variables, scopes, functions, inner, outerNames);
            if (comprehension.Predicate is not null) { ValidateGrouped(comprehension.Predicate, query, variables, scopes, functions, inner, outerNames); }
            return;
        }
        if (expression is OqlQuantifiedExpression quantified)
        {
            ValidateGrouped(quantified.Collection, query, variables, scopes, functions, bound, outerNames);
            ValidateGrouped(quantified.Predicate, query, variables, scopes, functions, scopes.Enter(quantified, quantified.Variable, bound), outerNames);
            return;
        }
        if (expression is OqlInExpression or OqlBetweenExpression or OqlLikeExpression or OqlCaseExpression or OqlNavigationExpression)
        {
            foreach (var child in PredicateChildren(expression)) { ValidateGrouped(child, query, variables, scopes, functions, bound, outerNames); }
            return;
        }
        if (expression is OqlArrayExpression array)
        {
            foreach (var element in array.Elements) { ValidateGrouped(element, query, variables, scopes, functions, bound, outerNames); }
            return;
        }
        if (expression is OqlObjectExpression obj)
        {
            foreach (var member in obj.Members) { ValidateGrouped(member.Value, query, variables, scopes, functions, bound, outerNames); }
            return;
        }
        if (expression is OqlWindowExpression window)
        {
            foreach (var child in WindowChildren(window))
            { if (child is not OqlStarExpression) { ValidateGrouped(child, query, variables, scopes, functions, bound, outerNames); } }
            return;
        }
        if (expression is OqlCallExpression call)
        {
            if (functions.IsAggregate(call.Name)) { AddAggregate(call, query, variables, scopes, functions, bound); return; }
            // The score of a search belongs to a document.
            if (call.Name == "SEARCH_SCORE") { scopes.Grouping!.ReadsRow = true; }
            foreach (var argument in call.Arguments) { ValidateGrouped(argument, query, variables, scopes, functions, bound, outerNames); }
            return;
        }
        if (expression is OqlLiteralExpression or OqlMissingExpression or OqlParameterExpression) { return; }
        if (expression is OqlBinaryExpression binary)
        {
            ValidateGrouped(binary.Left, query, variables, scopes, functions, bound, outerNames);
            ValidateGrouped(binary.Right, query, variables, scopes, functions, bound, outerNames);
            return;
        }
        if (expression is OqlUnaryExpression unary) { ValidateGrouped(unary.Operand, query, variables, scopes, functions, bound, outerNames); return; }
        throw new DocumentPlanningException("CD05001", ErrorMessages.DocumentPlannerValidateGroupedFailure, expression.Location);
    }

    private static bool IsVariablePath(OqlPathExpression path, IReadOnlySet<string>? variables)
        => path.Segments.Count > 0 && path.Segments[0].Name is string name && variables?.Contains(name) == true;

    private static IEnumerable<OqlPathSegment> PathSegments(OqlPathExpression path, string? alias)
        => path.Segments.Skip(alias is not null && path.Segments.Count > 0 && path.Segments[0].Name == alias ? 1 : 0);

    private static bool EquivalentExpression(OqlExpression left, OqlExpression right, OqlSelectExpression query, IReadOnlySet<string>? variables,
        DocumentBindingScopes scopes, DocumentBindingScope? leftScope = null, DocumentBindingScope? rightScope = null, int localDepth = 0) => (left, right) switch
    {
        (OqlSubqueryExpression a, OqlSubqueryExpression b) => EquivalentNestedQuery(a.Query, b.Query) &&
            EquivalentNestedBindings(a.Query, leftScope, rightScope, localDepth) &&
            EquivalentNestedBindings(b.Query, leftScope, rightScope, localDepth),
        (OqlComprehensionExpression a, OqlComprehensionExpression b) => a.IsFirst == b.IsFirst && a.Variable == b.Variable &&
            (a.Predicate is null) == (b.Predicate is null) &&
            EquivalentExpression(a.Collection, b.Collection, query, variables, scopes, leftScope, rightScope, localDepth) &&
            EquivalentExpression(a.Projection, b.Projection, query, variables, scopes,
                scopes.Enter(a, a.Variable, leftScope), scopes.Enter(b, b.Variable, rightScope), localDepth + 1) &&
            (a.Predicate is null || EquivalentExpression(a.Predicate, b.Predicate!, query, variables, scopes,
                scopes.Enter(a, a.Variable, leftScope), scopes.Enter(b, b.Variable, rightScope), localDepth + 1)),
        (OqlQuantifiedExpression a, OqlQuantifiedExpression b) => a.IsEvery == b.IsEvery && a.Variable == b.Variable &&
            EquivalentExpression(a.Collection, b.Collection, query, variables, scopes, leftScope, rightScope, localDepth) &&
            EquivalentExpression(a.Predicate, b.Predicate, query, variables, scopes,
                scopes.Enter(a, a.Variable, leftScope), scopes.Enter(b, b.Variable, rightScope), localDepth + 1),
        (OqlInExpression a, OqlInExpression b) => (a.Array is null) == (b.Array is null) && a.Negated == b.Negated && EquivalentChildren(a, b, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlBetweenExpression a, OqlBetweenExpression b) => a.Negated == b.Negated && EquivalentChildren(a, b, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlLikeExpression a, OqlLikeExpression b) => a.Negated == b.Negated && EquivalentChildren(a, b, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlCaseExpression a, OqlCaseExpression b) => (a.Operand is null) == (b.Operand is null) &&
            (a.Otherwise is null) == (b.Otherwise is null) && a.Branches.Count == b.Branches.Count && EquivalentChildren(a, b, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlNavigationExpression a, OqlNavigationExpression b) => HaveSameShape(a, b) && EquivalentChildren(a, b, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlPathExpression a, OqlPathExpression b) => EquivalentPath(a, b, query, variables, leftScope, rightScope, localDepth),
        (OqlLiteralExpression a, OqlLiteralExpression b) => DocumentExpressionEvaluator.Compare(a.Value, b.Value) == 0,
        (OqlWindowDefinition a, OqlWindowDefinition b) => a.Name == b.Name && EquivalentExpression(a.Specification, b.Specification, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlWindowSpecification a, OqlWindowSpecification b) => a.Reference == b.Reference && (a.Frame is null) == (b.Frame is null) && EquivalentFrames(a.Frame, b.Frame, a.OrderBy.Count != 0) && EquivalentWindowSpecifications(a, b, query),
        (OqlWindowExpression a, OqlWindowExpression b) => EquivalentWindows(a, b, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlCallExpression a, OqlCallExpression b) => a.Name == b.Name && (a.Quantifier == OqlAggregateQuantifier.Distinct) == (b.Quantifier == OqlAggregateQuantifier.Distinct) && a.Arguments.Count == b.Arguments.Count &&
            a.Arguments.Zip(b.Arguments).All(pair => EquivalentExpression(pair.First, pair.Second, query, variables, scopes, leftScope, rightScope, localDepth)),
        (OqlStarExpression, OqlStarExpression) => true,
        (OqlArrayExpression a, OqlArrayExpression b) => a.Elements.Count == b.Elements.Count &&
            a.Elements.Zip(b.Elements).All(pair => EquivalentExpression(pair.First, pair.Second, query, variables, scopes, leftScope, rightScope, localDepth)),
        (OqlMetaExpression a, OqlMetaExpression b) => a.Member == b.Member &&
            EquivalentMetadataSource(a, b, query, variables, leftScope, rightScope, localDepth),
        (OqlObjectExpression a, OqlObjectExpression b) => a.Members.Count == b.Members.Count &&
            a.Members.Zip(b.Members).All(pair => pair.First.Key == pair.Second.Key &&
                EquivalentExpression(pair.First.Value, pair.Second.Value, query, variables, scopes, leftScope, rightScope, localDepth)),
        (OqlMissingExpression, OqlMissingExpression) => true,
        (OqlParameterExpression a, OqlParameterExpression b) => a.Name == b.Name,
        (OqlBinaryExpression a, OqlBinaryExpression b) => a.Operator == b.Operator &&
            EquivalentExpression(a.Left, b.Left, query, variables, scopes, leftScope, rightScope, localDepth) &&
            EquivalentExpression(a.Right, b.Right, query, variables, scopes, leftScope, rightScope, localDepth),
        (OqlUnaryExpression a, OqlUnaryExpression b) => a.Operator == b.Operator && EquivalentExpression(a.Operand, b.Operand, query, variables, scopes, leftScope, rightScope, localDepth),
        _ => false,
    };

    // Whether two steps read the same kind of part, so that their operands and positions decide the rest.
    private static bool HaveSameShape(OqlNavigationExpression left, OqlNavigationExpression right)
        => left.Member == right.Member && left.IsSlice == right.IsSlice &&
            (left.Start is null) == (right.Start is null) && (left.End is null) == (right.End is null);

    private static bool EquivalentPath(OqlPathExpression left, OqlPathExpression right, OqlSelectExpression query, IReadOnlySet<string>? variables,
        DocumentBindingScope? leftScope, DocumentBindingScope? rightScope, int localDepth)
    {
        string? leftName = left.Segments.Count > 0 ? left.Segments[0].Name : null;
        string? rightName = right.Segments.Count > 0 ? right.Segments[0].Name : null;
        var leftBinding = DocumentBindingScope.Resolve(leftScope, leftName, out int leftDistance);
        var rightBinding = DocumentBindingScope.Resolve(rightScope, rightName, out int rightDistance);
        if (leftBinding is not null || rightBinding is not null)
        {
            // Corresponding quantifiers inside the expressions introduce equivalent local
            // bindings. Bindings enclosing only one expression retain their own identity.
            return leftBinding is not null && rightBinding is not null &&
                (ReferenceEquals(leftBinding, rightBinding) || leftDistance < localDepth && leftDistance == rightDistance) &&
                left.Segments.SequenceEqual(right.Segments);
        }
        if (IsVariablePath(left, variables) != IsVariablePath(right, variables)) { return false; }
        string source = DocumentSourceName.Of(query);
        int leftStart = !IsVariablePath(left, variables) && leftName == source ? 1 : 0;
        int rightStart = !IsVariablePath(right, variables) && rightName == source ? 1 : 0;
        return left.Segments.Skip(leftStart).SequenceEqual(right.Segments.Skip(rightStart));
    }

    private static bool EquivalentChildren(OqlExpression left, OqlExpression right, OqlSelectExpression query, IReadOnlySet<string>? variables,
        DocumentBindingScopes scopes, DocumentBindingScope? leftScope, DocumentBindingScope? rightScope, int localDepth)
    {
        var a = PredicateChildren(left).ToArray();
        var b = PredicateChildren(right).ToArray();
        return a.Length == b.Length && a.Zip(b).All(pair => EquivalentExpression(pair.First, pair.Second, query, variables, scopes, leftScope, rightScope, localDepth));
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Documents.Internal.DocumentPlanner value)
        {
            _ = value;
        }
    }
}
