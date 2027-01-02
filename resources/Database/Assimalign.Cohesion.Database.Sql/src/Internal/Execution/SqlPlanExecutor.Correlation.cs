using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlPlanExecutor
{
    private IEnumerable<object?[]> ReadCorrelatedSystemRelation(SqlSystemViewDefinition view, SqlStatementContext statement,
        CancellationToken cancellationToken)
    {
        statement.Metrics.AccessPath = "system-view";
        foreach (var row in ReadSystemRelation(view, statement, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            statement.Metrics.RecordsExamined++;
            yield return row;
        }
    }

    private ValueTask PrepareSubqueriesAsync(SqlBoundExpression? expression, object?[] row,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (_subqueryValues is not { HasCorrelatedQueries: true } frame) { return ValueTask.CompletedTask; }
        frame.BeginRow(row, RecursiveState?.Memory);
        return expression is null ? ValueTask.CompletedTask : PrepareExpressionAsync(expression, row, statement, cancellationToken);
    }

    private ValueTask PrepareDmlValueAsync(SqlBoundExpression expression, object?[] row,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        _subqueryValues!.BeginRow(row, RecursiveState?.Memory);
        return PrepareValueInOrderAsync(expression, row, statement, cancellationToken);
    }

    private async ValueTask PrepareValueInOrderAsync(SqlBoundExpression expression, object?[] row,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (!HasRetentionSubquery(expression)) { return; }
        var frame = _subqueryValues!;
        frame.PreparingOperandsInOrder = true;
        try { await PrepareExpressionAsync(expression, row, statement, cancellationToken).ConfigureAwait(false); }
        finally { frame.PreparingOperandsInOrder = false; }
    }

    /// <summary>Awaits child operators before synchronous scalar evaluation, preserving lazy branches.</summary>
    private async ValueTask PrepareExpressionAsync(SqlBoundExpression expression, object?[] row,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        cancellationToken.ThrowIfCancellationRequested();
        var frame = _subqueryValues!;
        if (frame.Evaluated!.ContainsKey(expression)) { return; }
        var evaluator = ExecutionEvaluator(frame, cancellationToken);
        int? slot = expression switch { SqlBoundSubquery query => query.Slot, SqlBoundInSubquery member => member.Slot, SqlBoundQuantifiedComparison quantified => quantified.Slot, _ => null };
        if (RecursiveState is not null && slot is int streamed && frame.Queries.TryGetValue(streamed, out var correlated) &&
            correlated.IsCorrelated && expression is SqlBoundInSubquery or SqlBoundQuantifiedComparison)
        {
            frame.Evaluated.Add(expression, await EvaluateRecursiveSetAsync(expression, correlated, row, statement, cancellationToken).ConfigureAwait(false));
            return;
        }
        if (slot is int id && frame.Queries.TryGetValue(id, out var binding) && !frame.TryGet(id, out _))
        {
            if (binding.IsCorrelated || binding.IsRowCount || !frame.StatementValues.TryGetValue(id, out var values))
            {
                values = await MaterializeSubqueryAsync(binding, statement, cancellationToken).ConfigureAwait(false);
                values = AdmitSubqueryValues(frame, binding, values, statement, cancellationToken);
                if (!binding.IsCorrelated && !binding.IsRowCount) { frame.StatementValues[id] = values; }
            }
            frame.Set(id, values);
        }
        // An empty quantified set decides the predicate without visiting its scalar operand.
        if (expression is SqlBoundQuantifiedComparison comparison &&
            SqlSubqueryValues.Get(frame, comparison.Slot).Length == 0) { return; }
        // Branch predicates are cached by the frame so volatile functions still run once.
        if (expression is SqlBoundJsonFunction json)
        {
            // DEFAULT disallows subqueries. Preparing its CASE/COALESCE branches
            // could run volatile predicates even when no behavior is selected.
            await PrepareExpressionAsync(json.Context, row, statement, cancellationToken).ConfigureAwait(false);
            if (json.Path is not null && Array.Exists(json.Passing, static argument => HasRetentionSubquery(argument.Value)) &&
                EvaluatePrepared(json.Context, evaluator, row) is { } input)
            {
                SqlExpressionEvaluator.ValidateJsonPassingContext(input, json, cancellationToken);
                foreach (var argument in json.Passing)
                {
                    await PrepareExpressionAsync(argument.Value, row, statement, cancellationToken).ConfigureAwait(false);
                    EvaluatePrepared(argument.Value, evaluator, row);
                }
            }
            return;
        }
        if (expression is SqlBoundLogical logical)
        {
            foreach (var operand in logical.Operands)
            {
                await PrepareExpressionAsync(operand, row, statement, cancellationToken).ConfigureAwait(false);
                var value = SqlExpressionEvaluator.BooleanValue(EvaluatePrepared(operand, evaluator, row), logical.IsOr ? "OR" : "AND");
                if (logical.IsOr ? value is true : value is false) { break; }
            }
            return;
        }
        if (expression is SqlBoundCoalesce coalesce)
        {
            foreach (var argument in coalesce.Arguments)
            {
                await PrepareExpressionAsync(argument, row, statement, cancellationToken).ConfigureAwait(false);
                if (EvaluatePrepared(argument, evaluator, row) is not null) { break; }
            }
            return;
        }
        if (expression is SqlBoundCase choice)
        {
            object? input = null;
            if (choice.Input is not null)
            {
                await PrepareExpressionAsync(choice.Input, row, statement, cancellationToken).ConfigureAwait(false);
                input = EvaluatePrepared(choice.Input, evaluator, row);
            }
            foreach (var when in choice.Whens)
            {
                await PrepareExpressionAsync(when.Condition, row, statement, cancellationToken).ConfigureAwait(false);
                var condition = EvaluatePrepared(when.Condition, evaluator, row);
                bool matches = choice.Input is null ? SqlExpressionEvaluator.BooleanValue(condition, "CASE WHEN") is true : input is not null && condition is not null &&
                    SqlExpressionEvaluator.Compare(input, condition, when.Collation.Resolve(frame)) == 0;
                if (matches)
                {
                    await PrepareExpressionAsync(when.Result, row, statement, cancellationToken).ConfigureAwait(false);
                    return;
                }
            }
            if (choice.ElseResult is not null)
            {
                await PrepareExpressionAsync(choice.ElseResult, row, statement, cancellationToken).ConfigureAwait(false);
            }
            return;
        }
        // A published lookup proves the candidates need no subquery preparation.
        // Ordered DML still finishes the test before it visits a volatile sibling.
        if (expression is SqlBoundIn { HasLookup: true } fixedList)
        {
            await PrepareExpressionAsync(fixedList.Operand, row, statement, cancellationToken).ConfigureAwait(false);
            if (frame.PreparingOperandsInOrder) { EvaluatePrepared(fixedList, evaluator, row); }
            return;
        }
        if (frame.PreparingOperandsInOrder)
        {
            await PrepareOrderedChildrenAsync(expression, evaluator, row, statement, cancellationToken).ConfigureAwait(false);
            return;
        }
        foreach (var child in BoundChildren(expression))
        {
            await PrepareExpressionAsync(child, row, statement, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask PrepareOrderedChildrenAsync(SqlBoundExpression expression, SqlExpressionEvaluator evaluator,
        object?[] row, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (expression is SqlBoundIn memberList)
        {
            await PrepareOrderedMembershipAsync(memberList, evaluator, row, statement, cancellationToken).ConfigureAwait(false);
            return;
        }
        // Finish each eager operand before the next child's plan can run a volatile function.
        // EvaluatePrepared keys by bound occurrence. Two written nextval calls remain distinct.
        foreach (var child in BoundChildren(expression))
        {
            await PrepareOrderedOperandAsync(child, evaluator, row, statement, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<object?> PrepareOrderedOperandAsync(SqlBoundExpression operand, SqlExpressionEvaluator evaluator,
        object?[] row, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (HasRetentionSubquery(operand))
        {
            await PrepareExpressionAsync(operand, row, statement, cancellationToken).ConfigureAwait(false);
        }
        return EvaluatePrepared(operand, evaluator, row);
    }

    private async ValueTask PrepareOrderedMembershipAsync(SqlBoundIn member, SqlExpressionEvaluator evaluator,
        object?[] row, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (member.Candidates.Length == 0) { return; }
        var operand = SqlCharacter.Input(
            await PrepareOrderedOperandAsync(member.Operand, evaluator, row, statement, cancellationToken).ConfigureAwait(false),
            member.ComparisonType);
        if (operand is null) { return; }
        for (int index = 0; index < member.Candidates.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = SqlCharacter.Input(
                await PrepareOrderedOperandAsync(member.Candidates[index], evaluator, row, statement, cancellationToken).ConfigureAwait(false),
                member.ComparisonType);
            if (candidate is not null && SqlExpressionEvaluator.Compare(operand, candidate, member.Collations[index].Resolve(_subqueryValues)) == 0)
            { break; }
        }
    }

    private object? EvaluatePrepared(SqlBoundExpression expression, SqlExpressionEvaluator evaluator, object?[] row)
    {
        var values = _subqueryValues!.Evaluated!;
        if (values.TryGetValue(expression, out var value)) { return value; }
        value = evaluator.Evaluate(expression, row);
        values.Add(expression, value);
        return value;
    }

    // The PASSING loop has its own iterator state so ordinary binary and join
    // expressions keep the existing allocation for child discovery.
    internal static IEnumerable<SqlBoundExpression> BoundChildren(SqlBoundExpression expression)
        => expression switch
        {
            SqlBoundColumn or SqlBoundSlot or SqlBoundConstant or SqlBoundParameter => Array.Empty<SqlBoundExpression>(),
            SqlBoundJsonFunction { Passing.Length: > 0 } json => BoundJsonChildren(json),
            SqlBoundArray array => array.Items,
            SqlBoundArrayCall call => call.Arguments,
            SqlBoundArraySubscript subscript => SubscriptChildren(subscript),
            SqlBoundQuantifiedArrayComparison quantified => new[] { quantified.Operand, quantified.Array },
            _ => EnumerateBoundChildren(expression),
        };

    private static bool AnyChild(SqlBoundExpression expression, Func<SqlBoundExpression, bool> match)
    {
        foreach (var child in BoundChildren(expression))
        {
            if (match(child)) { return true; }
        }
        return false;
    }

    private static IEnumerable<SqlBoundExpression> SubscriptChildren(SqlBoundArraySubscript subscript)
    {
        yield return subscript.Operand;
        if (subscript.LowerBound is not null) { yield return subscript.LowerBound; }
        if (subscript.UpperBound is not null) { yield return subscript.UpperBound; }
    }

    private static IEnumerable<SqlBoundExpression> BoundJsonChildren(SqlBoundJsonFunction json)
    {
        yield return json.Context;
        foreach (var argument in json.Passing) { yield return argument.Value; }
        if (json.EmptyDefault is not null) { yield return json.EmptyDefault; }
        if (json.ErrorDefault is not null) { yield return json.ErrorDefault; }
    }

    private static IEnumerable<SqlBoundExpression> EnumerateBoundChildren(SqlBoundExpression expression)
    {
        switch (expression)
        {
            case SqlBoundBinary binary: yield return binary.Left; yield return binary.Right; break;
            case SqlBoundUnary unary: yield return unary.Operand; break;
            case SqlBoundBitwise bitwise:
                yield return bitwise.Left;
                if (bitwise.Right is not null) { yield return bitwise.Right; }
                break;
            case SqlBoundDistinct distinct: yield return distinct.Left; yield return distinct.Right; break;
            case SqlBoundJsonFunction json:
                yield return json.Context;
                if (json.EmptyDefault is not null) { yield return json.EmptyDefault; }
                if (json.ErrorDefault is not null) { yield return json.ErrorDefault; }
                break;
            case SqlBoundJsonAccess json:
                yield return json.Operand;
                foreach (var step in json.Steps) { yield return step.Selector; }
                break;
            case SqlBoundIsJson json: yield return json.Operand; break;
            case SqlBoundBooleanTest test: yield return test.Operand; break;
            case SqlBoundIsNull isNull: yield return isNull.Operand; break;
            case SqlBoundBetween between:
                yield return between.LowOperand; yield return between.HighOperand;
                yield return between.Low; yield return between.High; break;
            case SqlBoundIn member:
                yield return member.Operand;
                foreach (var candidate in member.Candidates) { yield return candidate; }
                break;
            case SqlBoundInSubquery member: yield return member.Operand; break;
            case SqlBoundQuantifiedComparison quantified: yield return quantified.Operand; break;
            case SqlBoundRegex:
                // Reuse the iterator's expression field. A regex local live across yields
                // adds a reference to every BoundChildren iterator, including visits to leaves.
                yield return ((SqlBoundRegex)expression).Operand;
                yield return ((SqlBoundRegex)expression).Pattern;
                if (((SqlBoundRegex)expression).Escape is { } escape) { yield return escape; }
                break;
            case SqlBoundLike like: yield return like.Operand; yield return like.Pattern; yield return like.Escape; break;
            case SqlBoundCall call:
                foreach (var argument in call.Arguments) { yield return argument; }
                break;
            case SqlBoundSequence sequence:
                foreach (var argument in sequence.Arguments) { yield return argument; }
                break;
            case SqlBoundSpecialForm form:
                foreach (var argument in form.Arguments) { yield return argument; }
                break;
            case SqlBoundCast cast: yield return cast.Operand; break;
            case SqlBoundDomainArgument domain: yield return domain.Operand; break;
            case SqlBoundVirtualColumn generated: yield return generated.Value; break;
            case SqlBoundDefault value: yield return value.Value; break;
        }
    }

    private async Task<DatabaseResult> ExecuteCorrelatedSelectAsync(IEnumerable<object?[]> rows,
        IReadOnlyList<SqlProjection> projections, SqlBoundExpression? where, IReadOnlyList<SqlBoundOrdering> orderBy,
        SqlRowCount? limit, SqlRowCount? offset, bool distinct, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        if (distinct && orderBy.Count == 0 && !_definitions.ForceSelectRetentionBasePath)
        {
            return await ProjectCorrelatedDistinctAsync(rows, projections, where, limit, offset, statement, cancellationToken).ConfigureAwait(false);
        }
        return await MaterializeCorrelatedSelectAsync(rows, projections, orderBy, limit, offset, distinct,
            ExecutionEvaluator(_subqueryValues, cancellationToken), statement, cancellationToken, where).ConfigureAwait(false);
    }

    private async Task<DatabaseResult> ProjectCorrelatedDistinctAsync(IEnumerable<object?[]> rows,
        IReadOnlyList<SqlProjection> projections, SqlBoundExpression? where, SqlRowCount? limit, SqlRowCount? offset,
        SqlStatementContext statement, CancellationToken cancellationToken)
    {
        var evaluator = ExecutionEvaluator(_subqueryValues, cancellationToken);
        _definitions.ObserveSelectRetention?.Invoke("distinct", true, 0);
        var distinct = new List<object?[]>();
        HashSet<object?[]>? seen = null;
        SqlSelectMemory retainedBytes = default, seenBytes = default;
        try
        {
            foreach (var row in rows)
            {
                var output = await ReadCorrelatedRowAsync(row, where, projections, evaluator, statement, cancellationToken).ConfigureAwait(false);
                if (output is null) { continue; }
                seen ??= new(new GroupKeyComparer(CaptureProjectionCollations(projections, evaluator, null, cancellationToken)));
                if (seen.Contains(output)) { continue; }
                RetainSelectRow(ref seenBytes, output, overhead: 64);
                RetainSelectRow(ref retainedBytes, output);
                seen.Add(output); distinct.Add(output);
                if (limit is not null && distinct.Count - (offset?.Count ?? 0) >= limit.Count) { break; }
            }
            _definitions.ObserveSelectRetention?.Invoke("distinct", true, distinct.Count);
            return MaterializeProjected(projections, ApplyRowWindow(distinct, limit, offset));
        }
        finally { ReleaseSelectMemory(ref retainedBytes); ReleaseSelectMemory(ref seenBytes); }
    }

    /// <summary>Computes projection and sort values within each outer row's frame, then sorts fixed keys.</summary>
    internal static Action<int>? SequenceCandidatesRetained { get; set; }

    private Task<DatabaseResult> MaterializeCorrelatedSelectAsync(IEnumerable<object?[]> matches,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> orderBy, SqlRowCount? limit, SqlRowCount? offset,
        bool distinct, SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken,
        SqlBoundExpression? where = null)
    {
        return !distinct && orderBy is not SqlDistinctOnOrdering && HasSequenceProjection(projections)
            ? MaterializeSequenceCandidatesAsync(matches, projections, orderBy, limit, offset, evaluator, statement, cancellationToken, where)
            : MaterializeOrdinaryCorrelatedSelectAsync(matches, projections, orderBy, limit, offset, distinct, evaluator, statement, cancellationToken, where);
    }

    private async Task<DatabaseResult> MaterializeSequenceCandidatesAsync(IEnumerable<object?[]> matches,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> orderBy, SqlRowCount? limit, SqlRowCount? offset,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken, SqlBoundExpression? where)
    {
        if (orderBy.Count == 0)
        {
            return await MaterializeUnorderedSequenceSelectAsync(matches, projections, limit, offset,
                evaluator, statement, cancellationToken, where).ConfigureAwait(false);
        }
        using var input = matches.GetEnumerator();
        if (!input.MoveNext()) { return MaterializeProjected(projections, []); }
        var slots = OrderingOutputSlots(orderBy, input.Current.Length);
        var candidates = SequenceRows(input);
        return !OrderingUsesSequence(projections, slots)
            ? await MaterializeSequenceSelectAsync(candidates, projections, orderBy, limit, offset,
                evaluator, statement, cancellationToken, where, slots).ConfigureAwait(false)
            : await MaterializeOrdinaryCorrelatedSelectAsync(candidates, projections, orderBy, limit, offset, false,
                evaluator, statement, cancellationToken, where).ConfigureAwait(false);
    }

    private async Task<DatabaseResult> MaterializeOrdinaryCorrelatedSelectAsync(IEnumerable<object?[]> matches,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> orderBy, SqlRowCount? limit, SqlRowCount? offset,
        bool distinct, SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken,
        SqlBoundExpression? where = null)
    {
        using var collected = new SqlRowCollector(orderBy, _subqueryValues,
            distinct ? null : limit, distinct ? null : offset, cancellationToken, statement.Metrics, SelectBufferBudget, output: SqlWindowMemory.TakeOutput(_metrics, projections), catalog: _catalog);
        Collation[]? projectionCollations = null;
        foreach (var source in matches)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await PrepareSubqueriesAsync(where, source, statement, cancellationToken).ConfigureAwait(false);
            if (!evaluator.Matches(where, source)) { continue; }
            if (matches is TrialRows trial) { trial.Found(); }
            using var rowScope = SqlSequenceExecution.Current?.BeginRow();
            var output = await ProjectCorrelatedRowAsync(source, projections, evaluator, statement, sequences: false,
                cancellationToken).ConfigureAwait(false);
            if (distinct)
            {
                projectionCollations = CaptureProjectionCollations(projections, evaluator, projectionCollations, cancellationToken);
            }
            var orderedRow = source;
            if (orderBy.Count > 0)
            {
                orderedRow = new object?[source.Length + output.Length];
                source.CopyTo(orderedRow, 0);
                output.CopyTo(orderedRow, source.Length);
            }
            var keys = collected.Keys();
            for (int i = 0; i < keys.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await PrepareSubqueriesAsync(orderBy[i].Key, orderedRow, statement, cancellationToken).ConfigureAwait(false);
                keys[i] = evaluator.Evaluate(orderBy[i].Key, orderedRow);
            }
            collected.Add(output, keys);
            if (collected.IsComplete) { break; }
        }
        return FinishSelect(collected.Finish(), projections, limit, offset, distinct, evaluator, cancellationToken, projectionCollations, collected.WindowMemory);
    }

    private static IEnumerable<object?[]> SequenceRows(IEnumerator<object?[]> input)
    {
        do { yield return input.Current; } while (input.MoveNext());
    }

    private async Task<DatabaseResult> MaterializeUnorderedSequenceSelectAsync(IEnumerable<object?[]> matches,
        IReadOnlyList<SqlProjection> projections, SqlRowCount? limit, SqlRowCount? offset,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken,
        SqlBoundExpression? where)
    {
        SqlSelectMemory retainedBytes = default;
        try
        {
            var returned = new List<object?[]>();
            var memory = RecursiveScratch;
            long skip = offset?.Count ?? 0;
            long remaining = limit?.Count ?? long.MaxValue;
            foreach (var source in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var rowScope = SqlSequenceExecution.Current?.BeginRow();
                await PrepareSubqueriesAsync(where, source, statement, cancellationToken).ConfigureAwait(false);
                if (!evaluator.Matches(where, source)) { continue; }
                var output = await ProjectCorrelatedRowAsync(source, projections, evaluator, statement, sequences: true,
                    cancellationToken).ConfigureAwait(false);
                if (skip > 0) { skip--; continue; }
                if (memory is null) { RetainSelectRow(ref retainedBytes, output); }
                else { memory.Retain(output); }
                returned.Add(output);
                if (--remaining == 0) { break; }
            }
            return MaterializeProjected(projections, returned);
        }
        finally { ReleaseSelectMemory(ref retainedBytes); }
    }

    private static HashSet<int> OrderingOutputSlots(IReadOnlyList<SqlBoundOrdering> ordering, int width)
    {
        var result = new HashSet<int>();
        foreach (var order in ordering) { Visit(order.Key); }
        return result;
        void Visit(SqlBoundExpression expression)
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
            if (expression is SqlBoundSlot slot && slot.Ordinal >= width) { result.Add(slot.Ordinal - width); }
            if (expression is SqlBoundCase choice)
            {
                if (choice.Input is not null) { Visit(choice.Input); }
                if (choice.ElseResult is not null) { Visit(choice.ElseResult); }
                foreach (var when in choice.Whens) { Visit(when.Condition); Visit(when.Result); }
            }
            if (expression is SqlBoundLogical logical) { foreach (var operand in logical.Operands) { Visit(operand); } }
            if (expression is SqlBoundCoalesce coalesce) { foreach (var argument in coalesce.Arguments) { Visit(argument); } }
            foreach (var child in BoundChildren(expression)) { Visit(child); }
        }
    }

    private async Task<DatabaseResult> MaterializeSequenceSelectAsync(IEnumerable<object?[]> matches,
        IReadOnlyList<SqlProjection> projections, IReadOnlyList<SqlBoundOrdering> orderBy, SqlRowCount? limit, SqlRowCount? offset,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken,
        SqlBoundExpression? where, HashSet<int> orderingSlots)
    {
        SqlSelectMemory retainedBytes = default;
        long selectedBytes = 0;
        try
        {
            using var collected = new SqlRowCollector(orderBy, _subqueryValues, limit,
                offset, cancellationToken, statement.Metrics, SelectBufferBudget, catalog: _catalog, projected: false);
            foreach (var source in matches)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await PrepareSubqueriesAsync(where, source, statement, cancellationToken).ConfigureAwait(false);
                if (!evaluator.Matches(where, source)) { continue; }
                var ordered = new object?[source.Length + projections.Count];
                source.CopyTo(ordered, 0);
                foreach (int index in orderingSlots)
                {
                    var projection = projections[index];
                    await PrepareSubqueriesAsync(projection.Value, source, statement, cancellationToken).ConfigureAwait(false);
                    ordered[source.Length + index] = projection.ColumnOrdinal is int ordinal ? evaluator.DeliverColumn(source, ordinal)
                        : NormalizeGroupValue(evaluator.Evaluate(projection.Value!, source, copySharedBinary: true), projection.Type);
                }
                var keys = collected.Keys();
                for (int index = 0; index < keys.Length; index++)
                {
                    await PrepareSubqueriesAsync(orderBy[index].Key, ordered, statement, cancellationToken).ConfigureAwait(false);
                    keys[index] = evaluator.Evaluate(orderBy[index].Key, ordered);
                }
                collected.Add(ordered, keys);
                SequenceCandidatesRetained?.Invoke(collected.RetainedCount);
                if (collected.IsComplete) { break; }
            }
            var returned = new List<object?[]>();
            var selected = collected.Finish(includeOffset: true);
            var memory = collected.WindowMemory;
            if (memory is null) { selectedBytes = AdmitSelectRows(selected, cancellationToken); }
            foreach (var ordered in selected)
            {
                using var rowScope = SqlSequenceExecution.Current?.BeginRow();
                var output = new object?[projections.Count];
                for (int index = 0; index < output.Length; index++)
                {
                    var projection = projections[index];
                    if (orderingSlots.Contains(index)) { output[index] = ordered[ordered.Length - projections.Count + index]; }
                    else
                    {
                        await PrepareSubqueriesAsync(projection.Value, ordered, statement, cancellationToken).ConfigureAwait(false);
                        output[index] = projection.ColumnOrdinal is int ordinal ? evaluator.DeliverColumn(ordered, ordinal)
                            : NormalizeGroupValue(evaluator.Evaluate(projection.Value!, ordered, copySharedBinary: true), projection.Type);
                    }
                    if (output[index] is byte[])
                    {
                        for (int previous = 0; previous < index; previous++)
                        {
                            if (ReferenceEquals(output[previous], output[index])) { output[index] = SqlBinaryValue.CopyShared(output[index]); break; }
                        }
                    }
                }
                if (memory is null) { RetainSelectRow(ref retainedBytes, output); }
                else { memory.Retain(output); }
                returned.Add(output);
            }
            return MaterializeProjected(projections, ApplyRowWindow(returned, limit, offset));
        }
        finally { ReleaseSelectMemory(ref selectedBytes); ReleaseSelectMemory(ref retainedBytes); }
    }

    private async ValueTask<object?[]> ProjectCorrelatedRowAsync(object?[] source, IReadOnlyList<SqlProjection> projections,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, bool sequences, CancellationToken cancellationToken)
    {
        AdmitLargeValues(source, projections);
        var output = new object?[projections.Count];
        for (int index = 0; index < output.Length; index++)
        {
            var projection = projections[index];
            await PrepareSubqueriesAsync(projection.Value, source, statement, cancellationToken).ConfigureAwait(false);
            output[index] = projection.ColumnOrdinal is int ordinal
                ? KeepsMarker(projection, source[ordinal]) ? source[ordinal]
                : sequences ? evaluator.DeliverColumn(source, ordinal) : SqlBinaryValue.CopyShared(source[ordinal])
                : NormalizeGroupValue(evaluator.Evaluate(projection.Value!, source, copySharedBinary: true), projection.Type);
            if (output[index] is byte[])
            {
                for (int previous = 0; previous < index; previous++)
                {
                    if (ReferenceEquals(output[previous], output[index])) { output[index] = SqlBinaryValue.CopyShared(output[index]); break; }
                }
            }
        }
        return output;
    }

    // A sequence call in WHERE shares a row with the projection only for a sequence projection.
    private async ValueTask<object?[]?> ReadCorrelatedRowAsync(object?[] source, SqlBoundExpression? where,
        IReadOnlyList<SqlProjection> projections,
        SqlExpressionEvaluator evaluator, SqlStatementContext statement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool sequences = HasSequenceProjection(projections);
        using var candidate = sequences ? SqlSequenceExecution.Current?.BeginRow() : null;
        await PrepareSubqueriesAsync(where, source, statement, cancellationToken).ConfigureAwait(false);
        if (!evaluator.Matches(where, source)) { return null; }
        using var selected = sequences ? null : SqlSequenceExecution.Current?.BeginRow();
        return await ProjectCorrelatedRowAsync(source, projections, evaluator, statement, sequences,
            cancellationToken).ConfigureAwait(false);
    }
}
