using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentExpressionEvaluator
{
    // Computes the aggregates of a grouped select while its rows arrive, and reads the values of a group
    // where an expression of the select names them. One fold serves all groups of an execution.
    [DebuggerDisplay("Aggregates = {_aggregates.Length}")]
    [DebuggerTypeProxy(typeof(GroupFold.DebugView))]
    internal sealed class GroupFold
    {
        private readonly DocumentExpressionEvaluator _evaluator;
        private readonly DocumentGrouping _grouping;
        private readonly DocumentNestedExecutionContext? _nested;
        private readonly DocumentAggregateMemory.Reservation _retained;
        private readonly GroupAggregate[] _aggregates;
        private readonly DocumentValueEquality? _equality;
        private readonly long _stateBytes;

        internal GroupFold(DocumentExpressionEvaluator evaluator, DocumentGrouping grouping, DocumentNestedExecutionContext? nested,
            DocumentAggregateMemory.Reservation retained)
        {
            _evaluator = evaluator;
            _grouping = grouping;
            _nested = nested;
            _retained = retained;
            _aggregates = new GroupAggregate[grouping.Aggregates.Count];
            for (int index = 0; index < _aggregates.Length; index++)
            {
                var call = grouping.Aggregates[index];
                var function = (DocumentAggregateFunction)evaluator.ResolveFunction(call);
                var builtin = function as DocumentBuiltinAggregateFunction;
                string name = function.Name.ToString();
                bool takesNone = call.Arguments.Count == 1 && call.Arguments[0] is OqlStarExpression;

                // The least and the greatest value are the same without the duplicates.
                bool isDistinct = call.Quantifier == OqlAggregateQuantifier.Distinct && (builtin is null || name is not ("MIN" or "MAX"));
                _aggregates[index] = new GroupAggregate(call, function, builtin, isDistinct, takesNone ? [] : new object?[call.Arguments.Count]);

                // A registered function has an accumulator, a deviation its moments and DISTINCT a set.
                _stateBytes += 64L + (builtin is null || name is "STDDEV" or "VARIANCE" ? 256L : 0L) + (isDistinct ? 128L : 0L);
                if (isDistinct) { _equality ??= new DocumentValueEquality(evaluator._cancellationToken); }
            }
        }

        // A group that keeps its rows gets no states before its turn, so that they do not wait beside the rows.
        internal DocumentGroup CreateGroup(object?[] keys, bool keepsRows = false)
        {
            var group = new DocumentGroup(this, keys);
            if (keepsRows) { group.Rows = []; }
            else { AddStates(group); }
            return group;
        }

        private void AddStates(DocumentGroup group)
        {
            _retained.Charge(_stateBytes);
            group.Bytes += _stateBytes;
            var states = _aggregates.Length == 0 ? [] : new DocumentAggregateState[_aggregates.Length];
            for (int index = 0; index < states.Length; index++)
            {
                var aggregate = _aggregates[index];
                if (aggregate.IsDistinct) { states[index].Seen = new HashSet<object?>(_equality); }
                if (aggregate.Builtin is not null) { continue; }
                try { states[index].Value = aggregate.Function.CreateAccumulator(CreateContext()); }
                catch (DocumentPlanningException error) { states[index].Failure = error; }
            }
            group.States = states;
        }

        internal async ValueTask AddRowsAsync(DocumentGroup group)
        {
            AddStates(group);
            foreach (var row in group.Rows!)
            {
                _evaluator._cancellationToken.ThrowIfCancellationRequested();
                await AddAsync(group, row).ConfigureAwait(false);
            }
        }

        // Every aggregate takes every row of its group, also of a group that HAVING rejects later.
        internal async ValueTask AddAsync(DocumentGroup group, DocumentEvaluationContext row)
        {
            for (int index = 0; index < _aggregates.Length; index++)
            {
                if (group.States[index].Failure is not null) { continue; }
                var aggregate = _aggregates[index];
                try
                {
                    await ReadArgumentsAsync(aggregate, row).ConfigureAwait(false);
                    Add(group, index);
                }
                catch (DocumentPlanningException error) when (!EndsStatement(error)) { group.States[index].Failure = error; }
                catch (DocumentPlanningException error) when (error.Diagnostics[0].Start is null && aggregate.Call.Location is not null)
                { throw error.At(aggregate.Call.Location); }
                finally { Array.Clear(aggregate.Arguments); }
            }
        }

        internal bool TryRead(DocumentGroup group, OqlExpression expression, out object? value)
        {
            if (!_grouping.TryFind(expression, out int slot)) { value = null; return false; }
            if (slot >= _grouping.KeyCount) { value = Read(ref group.States[slot - _grouping.KeyCount], _aggregates[slot - _grouping.KeyCount]); }
            else
            {
                value = group.Keys[slot];
                if (_grouping.TryFindPart(expression, out int start)) { value = ReadSteps(value, (OqlPathExpression)expression, start); }
            }
            return true;
        }

        // The budgets of the statement. No expression can leave them out.
        private static bool EndsStatement(DocumentPlanningException error)
            => error.Diagnostics[0].Code is "CD05018" or "CD05020" or "CD05024";

        private async ValueTask ReadArgumentsAsync(GroupAggregate aggregate, DocumentEvaluationContext row)
        {
            var memory = _evaluator.Memory;
            long before = memory.Bytes - (_nested?.RetainedBytes ?? 0);
            try
            {
                for (int index = 0; index < aggregate.Arguments.Length; index++)
                {
                    var argument = aggregate.Call.Arguments[index];
                    aggregate.Arguments[index] = _nested is null ? _evaluator.Evaluate(argument, row)
                        : await _evaluator.EvaluateAsync(argument, row, null, _nested).ConfigureAwait(false);
                }
            }
            finally { memory.Release(memory.Bytes - (_nested?.RetainedBytes ?? 0) - before); }
        }

        // What the state keeps of the row is charged to the group. A row is lent, unless its group keeps it.
        private void Add(DocumentGroup group, int index)
        {
            var (_, function, builtin, isDistinct, arguments) = _aggregates[index];
            ref var state = ref group.States[index];
            var memory = _evaluator.Memory;
            bool isLent = group.Rows is null;
            long before = memory.Bytes;
            try
            {
                if (isDistinct && !_evaluator.AddDistinct(function, state.Seen!, ref arguments[0], memory, isLent)) { return; }
                if (builtin is not null)
                {
                    // The set of a DISTINCT owns its values and has paid for them.
                    builtin.Add(ref state, arguments.Length == 0 ? null : arguments[0], isDistinct ? null : memory, isLent && !isDistinct, _evaluator._cancellationToken);
                    return;
                }

                // A registered function can keep what it is given.
                for (int argument = 0; argument < arguments.Length && isLent && !isDistinct; argument++)
                { if (arguments[argument] is JsonElement json) { arguments[argument] = DocumentJsonValue.Own(json); } }
                var context = CreateContext();
                var values = new DocumentArguments(arguments, in context);
                ((DocumentAggregateAccumulator)state.Value!).Add(in values);
            }
            finally
            {
                _retained.Adopt(memory.Bytes - before);
                group.Bytes += memory.Bytes - before;
            }
        }

        private object? Read(ref DocumentAggregateState state, in GroupAggregate aggregate)
        {
            if (state.Failure is { } failure) { ExceptionDispatchInfo.Throw(failure); }
            if (aggregate.Builtin is { } builtin)
            {
                object? value = builtin.Read(in state, _evaluator._writeVerb, _evaluator._constructorMaxDepth, _evaluator._resultClause, _evaluator._cancellationToken);
                // An array is built for this expression, whose consumer keeps it or gives its memory back.
                if (state.Value is List<object?>) { _evaluator.Memory.Retain(value); }
                return value;
            }
            if (!state.IsFinished)
            {
                state.Value = ((DocumentAggregateAccumulator)state.Value!).Finish().Value;
                state.IsFinished = true;
            }
            return state.Value;
        }

        private DocumentFunctionContext CreateContext()
            => new(_evaluator._databaseName, _evaluator._cancellationToken, _evaluator._transactionStart);

        // The arguments are read into one array, row after row.
        private readonly record struct GroupAggregate(OqlCallExpression Call, DocumentAggregateFunction Function,
            DocumentBuiltinAggregateFunction? Builtin, bool IsDistinct, object?[] Arguments);

        private sealed class DebugView
        {
            private readonly GroupFold _target;

            public DebugView(GroupFold value)
            {
                _target = value;
            }

            public IReadOnlyList<OqlCallExpression> Aggregates => _target._grouping.Aggregates;
        }
    }
}
