using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentPlanner
{
    // Keep window-only nested delegates off CreateLogicalPlan's pinned closure layout.
    private static bool ContainsWindowKeyAggregate(OqlSelectExpression query, DocumentFunctionCatalog functions)
    {
        foreach (var definition in query.Windows)
        {
            foreach (var key in definition.Specification.PartitionBy) { if (ContainsAggregate(key, functions)) { return true; } }
            foreach (var order in definition.Specification.OrderBy) { if (ContainsAggregate(order.Expression, functions)) { return true; } }
        }
        return false;
    }

    internal static bool HasWindows(OqlSelectExpression query)
    {
        for (int i = 0; i < query.Projections.Count; i++) { if (ContainsWindow(query.Projections[i].Expression)) { return true; } }
        for (int i = 0; i < query.OrderBy.Count; i++) { if (ContainsWindow(query.OrderBy[i].Expression)) { return true; } }
        return false;
    }

    private static bool ContainsWindow(OqlExpression expression)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (expression)
        {
            case OqlWindowExpression: return true;
            case OqlCallExpression call:
                for (int i = 0; i < call.Arguments.Count; i++) { if (ContainsWindow(call.Arguments[i])) { return true; } }
                break;
            case OqlArrayExpression array:
                for (int i = 0; i < array.Elements.Count; i++) { if (ContainsWindow(array.Elements[i])) { return true; } }
                break;
            case OqlObjectExpression obj:
                for (int i = 0; i < obj.Members.Count; i++) { if (ContainsWindow(obj.Members[i].Value)) { return true; } }
                break;
            case OqlBinaryExpression binary: return ContainsWindow(binary.Left) || ContainsWindow(binary.Right);
            case OqlUnaryExpression unary: return ContainsWindow(unary.Operand);
            case OqlComprehensionExpression c: return ContainsWindow(c.Collection) || ContainsWindow(c.Projection) || c.Predicate is not null && ContainsWindow(c.Predicate);
            case OqlQuantifiedExpression q: return ContainsWindow(q.Collection) || ContainsWindow(q.Predicate);
            case OqlInExpression m:
                if (ContainsWindow(m.Operand) || m.Array is not null && ContainsWindow(m.Array)) { return true; }
                for (int i = 0; i < m.Values.Count; i++) { if (ContainsWindow(m.Values[i])) { return true; } }
                break;
            case OqlNavigationExpression n:
                return ContainsWindow(n.Operand) || n.Index is not null && ContainsWindow(n.Index) ||
                    n.Start is not null && ContainsWindow(n.Start) || n.End is not null && ContainsWindow(n.End);
            case OqlBetweenExpression b: return ContainsWindow(b.Operand) || ContainsWindow(b.Lower) || ContainsWindow(b.Upper);
            case OqlLikeExpression l: return ContainsWindow(l.Operand) || ContainsWindow(l.Pattern) || l.Escape is not null && ContainsWindow(l.Escape);
            case OqlCaseExpression c:
                if (c.Operand is not null && ContainsWindow(c.Operand) || c.Otherwise is not null && ContainsWindow(c.Otherwise)) { return true; }
                for (int i = 0; i < c.Branches.Count; i++) { if (ContainsWindow(c.Branches[i].Key) || ContainsWindow(c.Branches[i].Value)) { return true; } }
                break;
        }
        return false;
    }

    internal static IEnumerable<OqlWindowExpression> Windows(OqlSelectExpression query)
    {
        foreach (var projection in query.Projections)
        { foreach (var window in Visit(projection.Expression)) { yield return window; } }
        foreach (var order in query.OrderBy)
        { foreach (var window in Visit(order.Expression)) { yield return window; } }

        static IEnumerable<OqlWindowExpression> Visit(OqlExpression expression)
        {
            if (expression is OqlWindowExpression window) { yield return window; yield break; }
            if (expression is OqlSubqueryExpression) { yield break; }
            foreach (var child in NestedChildren(expression))
            { foreach (var nested in Visit(child)) { yield return nested; } }
        }
    }

    internal static IEnumerable<OqlExpression> WindowChildren(OqlWindowExpression window)
    {
        foreach (var argument in window.Call.Arguments) { yield return argument; }
        if (window.Specification is { } specification)
        {
            foreach (var key in specification.PartitionBy) { yield return key; }
            foreach (var order in specification.OrderBy) { yield return order.Expression; }
        }
    }

    internal static Dictionary<string, OqlWindowSpecification> WindowDefinitions(OqlSelectExpression query)
    {
        var definitions = new Dictionary<string, OqlWindowSpecification>(StringComparer.Ordinal);
        foreach (var definition in query.Windows)
        {
            if (string.IsNullOrEmpty(definition.Name) || definitions.ContainsKey(definition.Name))
            { throw new DocumentPlanningException("CD01041", ErrorMessages.WindowNameDuplicate, definition.Location); }
            definitions.Add(definition.Name, ResolveWindow(definition.Specification, definitions));
        }
        return definitions;
    }

    internal static OqlWindowSpecification ResolveWindow(OqlWindowExpression window, IReadOnlyDictionary<string, OqlWindowSpecification> definitions)
    {
        if (window.Name is not null && window.Specification is null)
        {
            if (definitions.TryGetValue(window.Name, out var named)) { return named; }
            throw new DocumentPlanningException("CD01042", ErrorMessages.WindowReferenceUnknown, window.Location);
        }
        if (window.Name is not null || window.Specification is null)
        { throw new DocumentPlanningException("CD01043", ErrorMessages.WindowSpecificationInvalid, window.Location); }
        return ResolveWindow(window.Specification, definitions);
    }

    private static OqlWindowSpecification ResolveWindow(OqlWindowSpecification specification, IReadOnlyDictionary<string, OqlWindowSpecification> definitions)
    {
        if (specification.Reference is null) { return specification; }
        if (!definitions.TryGetValue(specification.Reference, out var source))
        { throw new DocumentPlanningException("CD01042", ErrorMessages.WindowReferenceUnknown, specification.Location); }
        if (source.Frame is not null)
        { throw new DocumentPlanningException("CD01053", ErrorMessages.WindowFrameCopyInvalid, specification.Location); }
        if (specification.PartitionBy.Count > 0 || source.OrderBy.Count > 0 && specification.OrderBy.Count > 0)
        { throw new DocumentPlanningException("CD01043", ErrorMessages.WindowSpecificationInvalid, specification.Location); }
        return new OqlWindowSpecification(source.PartitionBy, specification.OrderBy.Count > 0 ? specification.OrderBy : source.OrderBy,
            null, specification.Location, specification.Frame);
    }

    private static void ValidateWindows(OqlSelectExpression query, DocumentFunctionCatalog functions, IReadOnlySet<string>? outerNames)
    {
        var definitions = WindowDefinitions(query);
        foreach (var specification in definitions.Values) { ValidateKeys(specification); }
        foreach (var window in Windows(query))
        {
            var specification = ResolveWindow(window, definitions);
            ValidateKeys(specification);
            if (specification.Frame is { } frame && !AcceptsWindowFrame(window))
            { throw new DocumentPlanningException("CD01049", ErrorMessages.WindowFrameFunctionInvalid, frame.Location); }
        }

        void ValidateKeys(OqlWindowSpecification specification)
        {
            if (specification.Frame is { } frame && specification.OrderBy.Count == 0)
            { throw new DocumentPlanningException("CD01048", ErrorMessages.WindowFrameOrderRequired, frame.Location); }
            if (specification.OrderBy.Count > 1 && specification.Frame is { Unit: OqlWindowFrameUnit.Range, HasOffset: true } range)
            { throw new DocumentPlanningException("CD01054", ErrorMessages.WindowRangeOrderArity, range.Location); }
            foreach (var key in specification.PartitionBy) { ValidateNoNestedWindow(key); Validate(key, true, functions: functions); ValidateQueryMetadata(key, query, outerNames); }
            foreach (var order in specification.OrderBy)
            {
                if (order.NullPlacement is not (OqlNullPlacement.Default or OqlNullPlacement.First or OqlNullPlacement.Last))
                { throw new DocumentPlanningException("CD01032", ErrorMessages.NullPlacementInvalid, order.Expression.Location); }
                ValidateNoNestedWindow(order.Expression);
                Validate(order.Expression, true, functions: functions);
                ValidateQueryMetadata(order.Expression, query, outerNames);
            }
        }
    }

    private static void ValidateNoNestedWindow(OqlExpression expression)
    {
        System.Runtime.CompilerServices.RuntimeHelpers.EnsureSufficientExecutionStack();
        if (expression is OqlSubqueryExpression) { return; }
        if (expression is OqlWindowExpression window)
        { throw new DocumentPlanningException("CD01045", ErrorMessages.WindowNestingInvalid, window.Location); }
        foreach (var child in NestedChildren(expression)) { ValidateNoNestedWindow(child); }
    }

    // Ordinary aggregates and value functions can frame; the eight original ranking and navigation functions cannot.
    private static bool AcceptsWindowFrame(OqlWindowExpression window) => OqlFunctions.Find(window.Call.Name)?.WindowKind
        is null or OqlWindowFunctionKind.None or OqlWindowFunctionKind.FirstValue or OqlWindowFunctionKind.LastValue
            or OqlWindowFunctionKind.NthValue or OqlWindowFunctionKind.RatioToReport;

    private static void ValidateWindowCall(OqlWindowExpression window, DocumentFunctionCatalog functions)
    {
        var call = window.Call;
        var metadata = OqlFunctions.Find(call.Name);
        var kind = metadata?.WindowKind ?? OqlWindowFunctionKind.None;
        if (kind == OqlWindowFunctionKind.None && !functions.IsAggregate(call.Name))
        {
            if (metadata is null && !functions.HasName(call.Name))
            {
                throw UnknownFunction(call.Name, call.Location ?? window.Location);
            }
            throw new DocumentPlanningException("CD01052", ErrorMessages.WindowFunctionRequired, call.Location ?? window.Location);
        }
        if (window.From is { } from && kind != OqlWindowFunctionKind.NthValue)
        { throw new DocumentPlanningException("CD01050", ErrorMessages.WindowFromInvalid, from.Location); }
        if (window.Nulls is { } nulls && kind is not (OqlWindowFunctionKind.Lag or OqlWindowFunctionKind.Lead
            or OqlWindowFunctionKind.FirstValue or OqlWindowFunctionKind.LastValue or OqlWindowFunctionKind.NthValue))
        { throw new DocumentPlanningException("CD01051", ErrorMessages.WindowNullsInvalid, nulls.Location); }
        if (kind == OqlWindowFunctionKind.None)
        {
            bool star = call.Arguments.Count == 1 && call.Arguments[0] is OqlStarExpression;
            if (call.Quantifier != OqlAggregateQuantifier.None && (call.Arguments.Count != 1 || star ||
                call.Quantifier is not (OqlAggregateQuantifier.All or OqlAggregateQuantifier.Distinct)))
            { throw new DocumentPlanningException("CD01029", ErrorMessages.AggregateQuantifierInvalid, call.Location); }
            var function = functions.Find(call.Name, star ? 0 : call.Arguments.Count);
            if (function is null)
            { throw new DocumentPlanningException("CD00006", ErrorMessages.FunctionArgumentsInvalid, call.Location); }
            if ((function.MinimumArguments == 0) != star)
            { throw new DocumentPlanningException("CD05001", ErrorMessages.DocumentPlannerValidateFailure, call.Location); }
            if (!star)
            {
                for (int index = 0; index < call.Arguments.Count; index++)
                { ValidateFunctionKind(function, index, call.Arguments[index]); }
            }
            return;
        }
        if (call.Quantifier != OqlAggregateQuantifier.None)
        { throw new DocumentPlanningException("CK00001", ErrorMessages.WindowFunctionDeferred, window.Location); }
        if (!metadata!.AcceptsArity(call.Arguments.Count))
        { throw new DocumentPlanningException("CD00006", ErrorMessages.FunctionArgumentsInvalid, window.Location); }
        if (kind == OqlWindowFunctionKind.Ntile)
        { WindowInteger(window.Call.Arguments[0], positive: true); }
        if (kind == OqlWindowFunctionKind.NthValue)
        { WindowInteger(call.Arguments[1], positive: true, nth: true); }
        if (kind is OqlWindowFunctionKind.Lag or OqlWindowFunctionKind.Lead && window.Call.Arguments.Count > 1)
        { WindowInteger(window.Call.Arguments[1], positive: false); }
    }

    internal static long WindowInteger(OqlExpression expression, bool positive, bool nth = false)
    {
        var value = expression;
        if (value is OqlUnaryExpression { Operator: "+" } sign) { value = sign.Operand; }
        long? number = value is OqlLiteralExpression literal ? literal.Value switch
        {
            long n => n,
            int n => n,
            JsonElement { ValueKind: JsonValueKind.Number } json when json.TryGetInt64(out long n) => n,
            _ => null,
        } : null;
        if (number is long result && result >= (positive ? 1 : 0)) { return result; }
        throw new DocumentPlanningException("CK00001", nth ? ErrorMessages.WindowIndexDeferred : ErrorMessages.WindowIntegerDeferred, expression.Location);
    }

    internal static bool EquivalentWindowSpecifications(OqlWindowSpecification left, OqlWindowSpecification right, OqlSelectExpression query)
    {
        var scopes = new DocumentBindingScopes();
        var variables = query.Bindings.Count == 0 ? null : query.Bindings.Select(b => b.Variable).ToHashSet(StringComparer.Ordinal);
        var groupScope = query.GroupAliases.Count > 0 || query.GroupAs is not null ? GroupScope(query, variables) : null;
        return left.PartitionBy.Count == right.PartitionBy.Count && left.OrderBy.Count == right.OrderBy.Count &&
            left.PartitionBy.Zip(right.PartitionBy).All(p => EquivalentExpression(p.First, p.Second, query, variables, scopes, groupScope, groupScope)) &&
            left.OrderBy.Zip(right.OrderBy).All(p => p.First.Descending == p.Second.Descending && p.First.NullPlacement == p.Second.NullPlacement &&
                EquivalentExpression(p.First.Expression, p.Second.Expression, query, variables, scopes, groupScope, groupScope));
    }

    private static bool EquivalentWindows(OqlWindowExpression left, OqlWindowExpression right, OqlSelectExpression query,
        IReadOnlySet<string>? variables, DocumentBindingScopes scopes, DocumentBindingScope? leftScope, DocumentBindingScope? rightScope, int localDepth)
    {
        var definitions = WindowDefinitions(query);
        var leftSpec = ResolveWindow(left, definitions);
        var rightSpec = ResolveWindow(right, definitions);
        return (left.From?.Last == true) == (right.From?.Last == true) &&
            (left.Nulls?.Ignore == true) == (right.Nulls?.Ignore == true) &&
            EquivalentFrames(leftSpec.Frame, rightSpec.Frame, leftSpec.OrderBy.Count != 0 &&
                OqlFunctions.Find(left.Call.Name)?.WindowKind != OqlWindowFunctionKind.RatioToReport) &&
            EquivalentExpression(left.Call, right.Call, query, variables, scopes, leftScope, rightScope, localDepth) &&
            EquivalentWindowSpecifications(leftSpec, rightSpec, query);
    }

    private static bool EquivalentFrames(OqlWindowFrame? left, OqlWindowFrame? right, bool orderedDefault)
    {
        if (ReferenceEquals(left, right)) { return true; }
        var defaultEnd = orderedDefault ? OqlWindowBoundKind.CurrentRow : OqlWindowBoundKind.UnboundedFollowing;
        return (left?.Unit ?? OqlWindowFrameUnit.Range) == (right?.Unit ?? OqlWindowFrameUnit.Range) &&
            (left?.Start.Kind ?? OqlWindowBoundKind.UnboundedPreceding) == (right?.Start.Kind ?? OqlWindowBoundKind.UnboundedPreceding) &&
            (left?.Exclusion ?? OqlWindowExclusion.NoOthers) == (right?.Exclusion ?? OqlWindowExclusion.NoOthers) &&
            (left?.Start.RangeOffset ?? 0) == (right?.Start.RangeOffset ?? 0) &&
            (left?.End.Kind ?? defaultEnd) == (right?.End.Kind ?? defaultEnd) &&
            (left?.End.RangeOffset ?? 0) == (right?.End.RangeOffset ?? 0);
    }
}
