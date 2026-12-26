using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Documents.Language;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Transactions.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    internal static string DescribeOperator(object plan) => plan switch
    {
        DocumentSetOperationPlan compound => compound.Query.Operation.ToString() + (compound.Query.IsAll ? "All" : ""),
        DocumentNestedPlan => "SelectWithSubqueries",
        DocumentNestedQueryPlan => "Subquery",
        DocumentJoinPlan => "Select",
        DocumentPlan => "Select",
        DocumentFromPlan => "Select",
        DocumentLogicalPlan { Query.IsValue: true, IsGrouped: false } => "ProjectValue",
        DocumentLogicalPlan { IsGrouped: true } => "Group",
        DocumentLogicalPlan => "Project",
        DocumentSystemCollectionPlan => "SystemCollection",
        DocumentInsertPlan => "Insert",
        DocumentUpsertPlan { Source: not null } => "UpsertSelect",
        DocumentUpsertPlan => "Upsert",
        DocumentDeletePlan => "Delete",
        DocumentUpdatePlan => "Update",
        DocumentMergePlan => "Merge",
        DocumentInsertSelectPlan => "InsertSelect",
        DocumentCreateCollectionPlan => "CreateCollection",
        DocumentDropCollectionPlan => "DropCollection",
        DocumentCreateIndexPlan => "CreateIndex",
        DocumentDropIndexPlan => "DropIndex",
        _ => throw new UnreachableException(),
    };

    private static string WindowDetail(OqlSelectExpression query)
    {
        var definitions = WindowDefinitions(query);
        var groups = new List<(OqlWindowSpecification Specification, List<string> Functions)>();
        foreach (var window in Windows(query).Distinct())
        {
            var specification = ResolveWindow(window, definitions);
            string function = window.Call.Name;
            if (window.From is { } from) { function += from.Last ? " FROM LAST" : " FROM FIRST"; }
            if (window.Nulls is { } nulls) { function += nulls.Ignore ? " IGNORE NULLS" : " RESPECT NULLS"; }
            if (AcceptsWindowFrame(window))
            {
                string frame = specification.Frame?.ToString() ??
                    (specification.OrderBy.Count == 0 || OqlFunctions.Find(window.Call.Name)?.WindowKind == OqlWindowFunctionKind.RatioToReport
                        ? "RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING"
                        : "RANGE BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW");
                function += " [frame=" + frame + "]";
            }
            int group = groups.FindIndex(g => EquivalentWindowSpecifications(g.Specification, specification, query));
            if (group < 0) { groups.Add((specification, [function])); }
            else { groups[group].Functions.Add(function); }
        }
        return "functions=" + string.Join(",", Windows(query).Select(w => w.Call.Name).Distinct()) +
            "; partitions=complete; spill=False; sort_groups=" + groups.Count + "; " +
            string.Join("; ", groups.Select((group, index) => "group" + (index + 1) + "={partition=[" +
                string.Join(", ", group.Specification.PartitionBy.Select(WindowKeyDetail)) + "]; order=[" +
                string.Join(", ", group.Specification.OrderBy.Select(order => WindowKeyDetail(order.Expression) +
                    (order.Descending ? " DESC" : " ASC") + (order.NullPlacement == OqlNullPlacement.First ||
                        order.NullPlacement == OqlNullPlacement.Default && !order.Descending ? " NULLS FIRST" : " NULLS LAST"))) +
                "]; functions=" + string.Join(",", group.Functions) + "}"));
    }

    private static string WindowKeyDetail(OqlExpression expression)
    {
        // Reuse the public canonical expression renderer without adding a language/engine seam.
        const string prefix = "MERGE INTO \"_\" USING \"_\" ON KEY ";
        const string suffix = " WHEN MATCHED THEN DELETE";
        var wrapper = new OqlMergeExpression("_", null, new OqlMergeSource("_", null), expression, true,
            delete: new OqlMergeDeleteAction());
        try
        {
            string text = wrapper.ToString();
            return text.Substring(prefix.Length, text.Length - prefix.Length - suffix.Length);
        }
        // Wrapping a key already at the statement depth bound adds one rendering level.
        catch (InvalidOperationException) { return "expression"; }
    }

    internal static DatabasePlanDescription Describe(DocumentStatementPlan plan, IEnumerable<Diagnostic>? diagnostics = null)
    {
        if (plan is DocumentNestedPlan nested) { return DescribeNested(nested, diagnostics); }
        return DatabasePlanDescription.Create(DescribeNodes(plan), diagnostics);
    }

    private static IReadOnlyList<DatabasePlanNode> DescribeNodes(DocumentStatementPlan plan)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (plan is DocumentMergePlan merge)
        {
            var mergeNodes = new List<DatabasePlanNode>
            {
                new() { NodeId = 0, Operator = "Merge", Target = merge.Collection.Name,
                    Detail = "source=" + merge.SourceName + "; target=" + merge.TargetName },
                new() { NodeId = 1, ParentId = 0, Operator = merge.Statement.IsLookup ? "KeyLookup" : "KeyJoin", Target = merge.Collection.Name,
                    Detail = "key_scope=" + (merge.Statement.IsLookup ? "source" : "source,target") },
            };
            if (merge.Statement.Update is { } mergeUpdate)
            { Action("MergeUpdate", mergeUpdate.Predicate, "set=" + mergeUpdate.Assignments.Count + "; unset=" + mergeUpdate.Unset.Count + "; scope=source,target"); }
            if (merge.Statement.Delete is { } mergeDelete) { Action("MergeDelete", mergeDelete.Predicate, "scope=source,target"); }
            if (merge.Statement.Insert is { } insert) { Action("MergeInsert", insert.Predicate, "scope=source; target=MISSING"); }
            if (merge.Returning is { } mergeReturning)
            { mergeNodes.Add(new DatabasePlanNode { NodeId = mergeNodes.Count, ParentId = 0, Operator = mergeReturning.Query.IsValue ? "ReturningValue" : "Returning",
                Target = merge.Collection.Name, Detail = "columns=" + mergeReturning.Projections.Count }); }
            return mergeNodes;

            void Action(string name, OqlExpression? predicate, string detail)
                => mergeNodes.Add(new DatabasePlanNode { NodeId = mergeNodes.Count, ParentId = 0, Operator = name, Target = merge.Collection.Name,
                    Detail = "filter=" + (predicate is not null) + "; " + detail });
        }
        if (plan is DocumentSetOperationPlan compound)
        {
            var compoundNodes = new List<DatabasePlanNode>
            {
                new() { NodeId = 0, Operator = DescribeOperator(compound), Detail =
                    $"shape={compound.Shape}; order_keys={compound.Query.OrderBy.Count}; limit={compound.Limit?.ToString(CultureInfo.InvariantCulture) ?? "none"}; offset={compound.Offset}" },
            };
            Append(compound.Left);
            Append(compound.Right);
            return compoundNodes;
            void Append(DocumentStatementPlan operand)
            {
                int offset = compoundNodes.Count;
                foreach (var node in DescribeNodes(operand))
                { compoundNodes.Add(new DatabasePlanNode { NodeId = offset + node.NodeId, ParentId = node.ParentId is int parent ? offset + parent : 0,
                    Operator = node.Operator, Target = node.Target, Index = node.Index, Detail = node.Detail, EstimatedRows = node.EstimatedRows }); }
            }
        }
        if (plan is DocumentJoinPlan join) { plan = join.Input; }
        var nodes = new List<DatabasePlanNode>();
        string? target = plan switch
        {
            DocumentPlan p => p.Collection.Name,
            DocumentSystemCollectionPlan p => p.Name,
            DocumentInsertPlan p => p.Collection.Name,
            DocumentUpsertPlan p => p.Collection.Name,
            DocumentDeletePlan p => p.Collection.Name,
            DocumentUpdatePlan p => p.Collection.Name,
            DocumentInsertSelectPlan p => p.Collection.Name,
            DocumentCreateCollectionPlan p => p.Statement.Name,
            DocumentDropCollectionPlan p => p.Statement.Name,
            DocumentCreateIndexPlan p => p.Collection.Name,
            DocumentDropIndexPlan p => p.Collection.Name,
            _ => null,
        };
        var logical = plan switch
        {
            DocumentPlan p => p.Logical,
            DocumentFromPlan p => p.Logical,
            DocumentSystemCollectionPlan p => p.Logical,
            _ => null,
        };
        string? indexName = plan switch
        {
            DocumentCreateIndexPlan p => p.IndexName,
            DocumentDropIndexPlan p => p.IndexName,
            _ => null,
        };
        string? detail = plan is DocumentDeletePlan delete
            ? $"filter={delete.Statement.Predicate is not null}; access={AccessName(delete.Access)}"
            : plan is DocumentUpdatePlan update
            ? $"filter={update.Statement.Predicate is not null}; access={AccessName(update.Access)}"
            : logical is null ? null : SelectDetail(logical, (plan as DocumentPlan)?.Access);
        if (plan is DocumentSystemCollectionPlan && logical is { Query.Unnest.Count: 0 } &&
            AggregateDetail(logical) is { } aggregates)
        { detail += "; " + aggregates; }
        if (plan is DocumentSystemCollectionPlan virtualSource)
        { detail = DescribeCollectionFilter(virtualSource, detail); }
        if (plan is DocumentCreateIndexPlan creation)
        { detail = "include_missing=" + creation.IncludeMissing; }
        Add(DescribeOperator(plan), null, indexName, detail);
        if (plan is DocumentFromPlan from)
        {
            int projection = nodes.Count;
            projection = AddLogical(from.Logical, 0);
            Add(from.Input is null ? "ExpressionSource" : "DerivedSource", AddBindings(from.Logical, projection),
                detail: "alias=" + from.Logical.Query.Alias + "; " + (from.Input is null ? "evaluate_once" : "streamed") + "; sort=outer");
        }
        var returning = plan switch
        {
            DocumentInsertPlan p => p.Returning,
            DocumentInsertSelectPlan p => p.Returning,
            DocumentUpsertPlan p => p.Returning,
            DocumentUpdatePlan p => p.Returning,
            DocumentDeletePlan p => p.Returning,
            _ => null,
        };
        if (returning is not null)
        {
            Add(returning.Query.IsValue ? "ReturningValue" : "Returning", 0,
                detail: $"columns={returning.Projections.Count}");
        }
        if (plan is DocumentDeletePlan deletion) { AddQueryAccess(deletion.Access, deletion.Statement, 0); }
        if (plan is DocumentUpdatePlan mutation) { AddQueryAccess(mutation.Access, mutation.Statement, 0); }
        var select = plan as DocumentPlan;
        var systemSelect = plan as DocumentSystemCollectionPlan;
        int sourceParent = 0;
        var writeSource = plan switch
        {
            DocumentInsertSelectPlan insert => insert.Source,
            DocumentUpsertPlan upsert => upsert.Source,
            _ => null,
        };
        if (writeSource is not null)
        {
            sourceParent = nodes.Count;
            if (writeSource is DocumentPlan source)
            {
                select = source;
                target = source.Collection.Name;
                Add("Select", 0, detail: SelectDetail(source.Logical, source.Access));
            }
            else if (writeSource is DocumentSystemCollectionPlan system)
            {
                systemSelect = system;
                target = system.Name;
                Add("SystemCollection", 0, detail: DescribeCollectionFilter(system, SelectDetail(system.Logical)));
            }
        }
        if (select is not null)
        {
            if (select.Logical.Query.IsDistinct)
            {
                int distinctId = nodes.Count;
                Add("Distinct", sourceParent);
                sourceParent = distinctId;
            }
            int projectionId = nodes.Count;
            projectionId = AddLogical(select.Logical, sourceParent);
            projectionId = AddBindings(select.Logical, projectionId);
            int access = nodes.Count;
            AddQueryAccess(select.Access, select.Logical.Query, projectionId);
            if (!select.Logical.ReadsContent) { AnswersFromCatalog(access); }
        }
        if (systemSelect is not null && systemSelect.Logical.Query.Unnest.Count > 0)
        {
            int parent = sourceParent;
            if (systemSelect.Logical.Query.IsDistinct)
            {
                parent = nodes.Count;
                Add("Distinct", sourceParent);
            }
            int projectionId = nodes.Count;
            projectionId = AddLogical(systemSelect.Logical, parent);
            Add("SystemCollectionScan", AddBindings(systemSelect.Logical, projectionId));
        }
        if (systemSelect is not null && systemSelect.Logical.Query.Unnest.Count == 0 && HasWindows(systemSelect.Logical.Query))
        { AddLogical(systemSelect.Logical, 0); }
        return nodes;

        int AddLogical(DocumentLogicalPlan sourceLogical, int parent)
        {
            if (!HasWindows(sourceLogical.Query))
            {
                int id = nodes.Count;
                Add(DescribeOperator(sourceLogical), parent, detail: AggregateDetail(sourceLogical));
                return id;
            }
            int projection = nodes.Count;
            Add(sourceLogical.Query.IsValue ? "ProjectValue" : "Project", parent);
            int window = nodes.Count;
            Add("WindowAggregate", projection, detail: WindowDetail(sourceLogical.Query));
            if (!sourceLogical.IsGrouped) { return window; }
            int group = nodes.Count;
            Add("Group", window, detail: AggregateDetail(sourceLogical));
            return group;
        }

        int AddBindings(DocumentLogicalPlan sourceLogical, int parent)
        {
            // Execution reads this chain from access upwards, preserving binding order.
            for (int i = sourceLogical.Query.Bindings.Count - 1; i >= 0; i--)
            {
                var binding = sourceLogical.Query.Bindings[i];
                int bindingId = nodes.Count;
                Add(binding is OqlJoinExpression joinBinding ? joinBinding.IsNest ? joinBinding.IsLeft ? "LeftKeyNest" : "KeyNest" : joinBinding.IsLeft ? "LeftKeyJoin" : "KeyJoin" :
                    binding.IsLeft ? "LeftUnnest" : "Unnest", parent, detail: binding is OqlJoinExpression lookup ?
                        "collection=" + lookup.Collection + "; alias=" + binding.Variable + "; cache=statement; lookup=snapshot_key" : binding.Variable);
                parent = bindingId;
            }
            return parent;
        }

        // Such a select looks its documents up by their ids or passes over all of them, so one node reads.
        void AnswersFromCatalog(int first)
        {
            int read = nodes.FindIndex(first, node => node.Operator is "KeyLookup" or "KeyRangeScan" or "CollectionScan");
            var node = nodes[read];
            nodes[read] = new DatabasePlanNode { NodeId = node.NodeId, ParentId = node.ParentId, Operator = node.Operator, Target = node.Target,
                Index = node.Index, Detail = node.Detail is null ? "content=not_read" : node.Detail + "; content=not_read", EstimatedRows = node.EstimatedRows };
        }

        // A different mandatory access path can replace spatial access after
        // predicate planning, for example when binding a full-text search.
        void AddQueryAccess(DocumentAccessPath access, OqlExpression statement, int parent)
        {
            if (GeoReason(access) is string reason && ContainsSpatial(statement, true))
            { Add("ExactGeo", parent, detail: "reason=" + reason); }
            AddAccess(access, parent);

            static string? GeoReason(DocumentAccessPath path) => path switch
            {
                DocumentSpatialRangePath { Index.IsGeo: true } or DocumentSpatialNearestPath { Index.IsGeo: true }
                    or DocumentExactSpatialPath { Geo: true } => null,
                DocumentExactSpatialPath exact => GeoReason(exact.Input),
                DocumentExactDistancePath exact => GeoReason(exact.Input),
                DocumentDeferredPath deferred => GeoReason(deferred.Input),
                DocumentSearchPath search => search.Inputs.Any(input => input.Mandatory) || GeoReason(search.Input) is not null
                    ? "full_text_access" : null,
                DocumentSpatialRangePath or DocumentSpatialNearestPath => "planar_access",
                DocumentVectorPath => "vector_access",
                _ => "mandatory_conjunct_or_distance_order_required"
            };
        }

        void AddAccess(DocumentAccessPath access, int parent, DocumentOrderingPath? analysis = null)
        {
            switch (access)
            {
                case DocumentOrderingPath { Candidates.Count: 0, Consumed: not null } any:
                    AddAccess(any.Input, parent);
                    break;
                case DocumentOrderingPath ordering:
                    AddAccess(ordering.Consumed?.Path ?? ordering.Input, parent, ordering);
                    foreach (var candidate in ordering.Candidates)
                    {
                        bool consumed = ReferenceEquals(candidate, ordering.Consumed);
                        Add("IndexOrderCandidate", parent, candidate.Path.Index.Name,
                            "include_missing=" + candidate.Path.Index.IncludeMissing + "; " + OrderDetail(candidate.Ordering) +
                            (consumed ? "; consumed=True; sort=elided" : "; consumed=False; sort=retained" +
                                (candidate.Ordering.Eligible ? "; consumption_reason=" + (ordering.Input is DocumentIntersectionPath
                                    ? "intersection_erases_order" : ordering.Consumed is null ? "few_documents" : "not_selected") : "")));
                    }
                    break;
                case DocumentSpatialRangePath geo when geo.Index.IsGeo:
                    Add("GeoRangeScan", parent, geo.Index.Name,
                        $"predicate={geo.Predicate.Name}; deduplicate=True; recheck=exact" + LimitDetail(geo));
                    break;
                case DocumentSpatialRangePath planar:
                    Add("PlanarRangeScan", parent, planar.Index.Name,
                        $"predicate={planar.Predicate.Name}; bits={planar.Index.Planar!.Value.Bits}; recheck=exact" + LimitDetail(planar));
                    break;
                case DocumentSpatialNearestPath nearest:
                    Add(nearest.Index.IsGeo ? "GeoNearest" : "PlanarNearest", parent, nearest.Index.Name,
                        $"top_k={nearest.Count}; filter=inside_scan; ties=ordinal_id; candidate_limit=exact_fallback" + LimitDetail(nearest));
                    break;
                case DocumentExactSpatialPath fallback:
                    Add(fallback.Geo ? "ExactGeo" : "ExactPlanar", parent, detail: "reason=" + fallback.Reason);
                    AddAccess(fallback.Input, parent);
                    break;
                case DocumentVectorPath vector:
                    Add("HnswScan", parent, vector.Index.Name,
                        $"metric={DocumentVectorValue.Name(vector.Index.Similarity)}; dimension={vector.Index.Dimension}; top_k={vector.Count}; " +
                        $"ef_search={vector.Breadth}; max_visits={DocumentVectorPath.MaxVisits}; filter=inside_scan; short_scan=exact" + LimitDetail(vector));
                    break;
                case DocumentExactDistancePath exact:
                    Add("ExactVectorDistance", parent, detail: "reason=" + exact.Reason);
                    AddAccess(exact.Input, parent);
                    break;
                case DocumentSearchPath search:
                    bool reads = search.Inputs.All(input => !input.Mandatory);
                    string? narrowing = search.Input switch
                    {
                        DocumentIdentityPath => "ids",
                        DocumentIndexPath or DocumentIntersectionPath when Expected(search.Input) is not null => "index_with_fewer_entries",
                        _ => null,
                    };
                    foreach (var input in search.Inputs)
                    {
                        Add("FullTextSearch", parent, input.Index.Name,
                            $"alias={input.Alias}; analyzer={DocumentTextAnalysis.Analyzer(input.Index.AnalyzerId).Descriptor.Name}; " +
                            $"candidates={input.Mandatory}; top_k={search.TopK?.ToString() ?? "all"}" + (input.Mandatory ? LimitDetail(search) : "") +
                            (reads || narrowing is null ? "" : "; narrowed_by=" + narrowing));
                    }
                    if (reads || narrowing is not null) { AddAccess(search.Input, parent); }
                    break;
                case DocumentIdentityPath identity:
                    Add("KeyLookup", parent, detail: "ids=" + identity.Ids.Count.ToString(CultureInfo.InvariantCulture) +
                        (analysis is null ? "" : "; " + OrderDetail(new(false, "key_lookup"))), estimated: identity.Ids.Count);
                    break;
                case DocumentDeferredPath deferred:
                    int deferredId = nodes.Count;
                    Add("DeferredAccess", parent, detail: "subquery_lists=" + deferred.Lists.Count.ToString(CultureInfo.InvariantCulture) +
                        "; chosen=" + (deferred.HasOuterValues ? "for_each_outer_document" : "when_lists_are_read"));
                    AddAccess(deferred.Input, deferredId);
                    break;
                case DocumentScanPath { Estimate: { } counted } limited:
                    Add("KeyRangeScan", parent, detail: Limits(limited.IdentityRange!) + "; estimate_kind=" + (counted.IsExact ? "exact_ids" : "approximate_ids") +
                        (analysis is null ? "" : "; " + OrderDetail(new(false, "key_range_scan"))), estimated: counted.Count);
                    break;
                case DocumentScanPath:
                    Add("CollectionScan", parent, detail: analysis is null ? null : OrderDetail(new(false, "collection_scan")));
                    break;
                case DocumentIndexPath seek:
                    var bounds = new List<string>();
                    var prefix = seek.EqualityPrefix ?? [];
                    int position = 0;
                    for (int i = 0; i <= prefix.Count; i++)
                    {
                        if (seek.List is { } list && list.Position == i)
                        { bounds.Add($"{DocumentIndexRendering.Key(seek.Index.Keys[position++])} IN ({list.Values.Count.ToString(CultureInfo.InvariantCulture)} values)"); }
                        if (i < prefix.Count) { bounds.Add($"{DocumentIndexRendering.Key(seek.Index.Keys[position++])} = {Value(prefix[i])}"); }
                    }
                    string rangePath = DocumentIndexRendering.Key(seek.Index.Keys[Math.Min(position, seek.Index.Keys.Count - 1)]);
                    if (seek.Lower is { } lower) { bounds.Add($"{rangePath} {(lower.Inclusive ? ">=" : ">")} {Value(lower.Value)}"); }
                    if (seek.Upper is { } upper) { bounds.Add($"{rangePath} {(upper.Inclusive ? "<=" : "<")} {Value(upper.Value)}"); }
                    string description = string.Join(" AND ", bounds);
                    if (System.Linq.Enumerable.Any(seek.Index.Keys, key => key.ArraySource is not null))
                    { description += "; distinct_documents=True; array_residual=True"; }
                    if (seek.Estimate is { } estimate)
                    {
                        description += $"; estimate_kind={(estimate.IsComplete ? "exact_index_entries" : seek.IsSampled ? "sampled" : "lower_bound")}; probe_entries={estimate.EntriesExamined}; probe_pages={estimate.PagesVisited}";
                    }
                    if (analysis is not null)
                    {
                        var eligibility = analysis.Candidates.First(candidate => candidate.Path.Index.ObjectId == seek.Index.ObjectId).Ordering;
                        bool consumed = analysis.Consumed?.Path.Index.ObjectId == seek.Index.ObjectId;
                        description += "; include_missing=" + seek.Index.IncludeMissing + "; " + OrderDetail(eligibility) +
                            (consumed ? "; consumed=True; sort=elided" : "; consumed=False; sort=retained");
                    }
                    description += LimitDetail(seek);
                    Add("IndexSeek", parent, seek.Index.Name, description, seek.Estimate?.Count);
                    break;
                case DocumentIntersectionPath intersection:
                    int id = nodes.Count;
                    Add("IndexIntersection", parent, detail: $"inputs={intersection.Inputs.Count}; estimate_kind=upper_bound" + LimitDetail(intersection) +
                        (analysis is null ? "" : "; " + OrderDetail(new(false, "intersection_erases_order"))),
                        estimated: System.Linq.Enumerable.Min(intersection.Inputs, path => path.Estimate!.Value.Count));
                    foreach (var input in intersection.Inputs) { AddAccess(input, id, analysis); }
                    break;
                default:
                    throw new UnreachableException();
            }
        }

        void Add(string name, int? parent, string? index = null, string? detail = null, long? estimated = null)
            => nodes.Add(new DatabasePlanNode { NodeId = nodes.Count, ParentId = parent, Operator = name, Target = target,
                Index = index, Detail = detail, EstimatedRows = estimated });
    }

    private static string? AggregateDetail(DocumentLogicalPlan logical)
    {
        var calls = new List<string>();
        foreach (var projection in logical.Projections) { Visit(projection.Expression); }
        if (logical.Query.Having is { } having) { Visit(having); }
        foreach (var order in logical.Query.OrderBy) { Visit(order.Expression); }
        string? detail = calls.Count == 0 ? null : "aggregates=" + string.Join(", ", calls);
        if (logical.Query.GroupAs is string groupAs) { detail = Append(detail, "group_as=" + groupAs); }
        if (logical.Query.GroupAliases.Any(name => name is not null))
        { detail = Append(detail, "group_aliases=" + string.Join(", ", logical.Query.GroupAliases.Select(name => name ?? "<unnamed>"))); }
        return detail;

        static string Append(string? detail, string value) => detail is null ? value : detail + "; " + value;

        void Visit(OqlExpression expression)
        {
            if (expression is OqlCallExpression call)
            {
                if (call.Quantifier != OqlAggregateQuantifier.None || OqlFunctions.Find(call.Name)?.IsAggregate == true)
                {
                    calls.Add(call.Name + "(" + (call.Quantifier == OqlAggregateQuantifier.Distinct ? "DISTINCT" :
                        call.Arguments.Count == 1 && call.Arguments[0] is OqlStarExpression ? "*" : "ALL") + ")");
                }
                foreach (var argument in call.Arguments) { Visit(argument); }
            }
            else if (expression is OqlBinaryExpression binary) { Visit(binary.Left); Visit(binary.Right); }
            else if (expression is OqlUnaryExpression unary) { Visit(unary.Operand); }
            else if (expression is OqlArrayExpression array) { foreach (var element in array.Elements) { Visit(element); } }
            else if (expression is OqlObjectExpression obj) { foreach (var member in obj.Members) { Visit(member.Value); } }
            else { foreach (var child in PredicateChildren(expression)) { Visit(child); } }
        }
    }

    private static string LimitDetail(DocumentAccessPath access)
        => access.IdentityRange is { } ids ? "; id_range=" + Limits(ids) : "";

    private static string Limits(RecordNameRange ids)
    {
        string? lower = ids.Lower is null ? null : "META().id " + (ids.IncludesLower ? ">= " : "> ") + Value(ids.Lower);
        string? upper = ids.Upper is null ? null : "META().id " + (ids.IncludesUpper ? "<= " : "< ") + Value(ids.Upper);
        return lower is null || upper is null ? lower ?? upper! : lower + " AND " + upper;
    }

    private static string OrderDetail(DocumentOrderEligibility ordering) =>
        $"order_eligible={ordering.Eligible}; order_reason={ordering.Reason}" +
        (ordering.Eligible ? $"; order_direction={(ordering.Reverse ? "reverse" : "forward")}; equality_keys={ordering.EqualityKeys}; order_prefix_keys={ordering.OrderPrefixKeys}; tie_break=document_identity; equal_key_buckets=complete" : "");

    // Render written placement separately from scan eligibility and consumption.
    private static string OrderingDetail(DocumentLogicalPlan logical) => string.Join(", ", logical.Query.OrderBy.Select(order =>
        (order.Expression is OqlPathExpression path ? IndexPath(path, DocumentSourceName.Of(logical.Query)) ?? DocumentSourceName.Of(logical.Query) : order.Expression is OqlMetaExpression meta ? "META()." + meta.Member : "expression") +
        (order.Descending ? " DESC" : " ASC") + (order.NullPlacement switch
        { OqlNullPlacement.First => " NULLS FIRST", OqlNullPlacement.Last => " NULLS LAST", _ => "" })));

    private static string AccessName(DocumentAccessPath access) => access switch
    {
        DocumentSpatialRangePath range => range.Index.IsGeo ? "GeoRangeScan" : "PlanarRangeScan",
        DocumentSearchPath => "FullTextSearch",
        DocumentIndexPath => "IndexSeek",
        DocumentIdentityPath => "KeyLookup",
        DocumentScanPath { Estimate: not null } => "KeyRangeScan",
        DocumentDeferredPath => "DeferredAccess",
        DocumentIntersectionPath => "IndexIntersection",
        _ => "CollectionScan",
    };

    private static string SelectDetail(DocumentLogicalPlan logical, DocumentAccessPath? access = null)
        => access is DocumentDeferredPath deferred ? SelectDetail(logical, deferred.Input) :
            $"filter={logical.Query.Predicate is not null}; grouped={logical.IsGrouped}; order_keys={logical.Query.OrderBy.Count}; limit={logical.Limit?.ToString(CultureInfo.InvariantCulture) ?? "none"}; offset={logical.Offset.ToString(CultureInfo.InvariantCulture)}" +
            (logical.AsksForAnyRow ? "; row=any" : "") +
            (logical.Query.OrderBy.Count == 0 ? "" : "; ordering=" + OrderingDetail(logical) +
                (logical.OrdersByIdentity ? "; sort=elided"
                    : access is DocumentOrderingPath { Consumed: not null } ? "; consumed=True; sort=elided"
                    : access is DocumentSpatialNearestPath { Index.IsGeo: true } ? "; sort=retained; order_reason=geo_candidates"
                    : access is DocumentSpatialNearestPath ? "; sort=retained; order_reason=planar_candidates"
                    : access is DocumentVectorPath ? "; sort=retained; order_reason=vector_candidates"
                    : "; sort=retained; order_reason=" + (access is DocumentOrderingPath analysis
                        ? analysis.Input is DocumentIntersectionPath ? "intersection_erases_order" :
                            analysis.Candidates.Any(candidate => candidate.Ordering.Eligible) ? "few_documents" :
                            analysis.Candidates.FirstOrDefault()?.Ordering.Reason ?? "no_index"
                        : "no_ordered_access")));

    private static string Value(object value) => value is string text
        ? "'" + text.Replace("'", "''", StringComparison.Ordinal) + "'"
        : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL";
}
