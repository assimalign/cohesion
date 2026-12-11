using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

internal sealed partial class DocumentExpressionEvaluator
{
    // A frame reuses the ordinary aggregate's admission, transition and result rules.
    // Only engine-owned transitions can expose a snapshot before their final input.
    [global::System.Diagnostics.DebuggerDisplay("WindowFold")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(WindowFold.DebugView))]
    internal sealed class WindowFold : IDisposable
    {
        private readonly DocumentExpressionEvaluator _evaluator;
        private readonly OqlCallExpression _call;
        private readonly DocumentNestedExecutionContext _nested;
        private readonly DocumentAggregateFunction? _function;
        private readonly DocumentAggregateMemory _memory;
        private readonly DocumentAggregateMemory.Reservation _state;
        private readonly object?[] _arguments;
        private readonly string _name;
        private DocumentAggregateAccumulator? _accumulator;
        private SortedSet<object?>? _distinct;
        private long _extremeBytes;
        private long _arrayBytes;
        private decimal _sum;

        internal WindowFold(DocumentExpressionEvaluator evaluator, OqlCallExpression call, bool ratio,
            DocumentNestedExecutionContext nested, DocumentAggregateMemory.Reservation partition)
        {
            _evaluator = evaluator;
            _call = call;
            _nested = nested;
            _memory = evaluator.Memory;
            _function = ratio ? null : (DocumentAggregateFunction)evaluator.ResolveFunction(call);
            _name = ratio ? "RATIO_TO_REPORT" : _function!.Name.ToString().ToUpperInvariant();
            int arity = _function?.MinimumArguments ?? 1;
            if (!nested.SkipWindowCharge(DocumentWindowCharge.ReplayScratch)) { partition.Charge(64L + arity * 16L); }
            _arguments = arity == 0 ? [] : new object?[arity];
            _state = _memory.Reserve();
        }

        internal bool RequiresRestart
        {
            get
            {
                if (_function is not (null or DocumentBuiltinAggregateFunction)) { return true; }
                foreach (var argument in _call.Arguments)
                {
                    if (!DocumentPlanner.IsDeterministic(argument, _evaluator._functions)) { return true; }
                }
                return false;
            }
        }

        internal bool SupportsMoving => _function is null or DocumentBuiltinAggregateFunction &&
            !DocumentPlanner.HasSubquery(_call, _evaluator._cancellationToken) &&
            (_name is "MIN" or "MAX" || _call.Quantifier != OqlAggregateQuantifier.Distinct &&
            _name is "COUNT" or "SUM" or "AVG" or "RATIO_TO_REPORT" or "BOOL_AND" or "BOOL_OR" or "EVERY" or "STDDEV" or "VARIANCE");

        internal DocumentMovingWindowFold CreateMoving(int count, int slots, DocumentAggregateMemory.Reservation partition,
            DocumentAggregateMemory.Reservation scratch, Func<int, ValueTask<object?>> read, CancellationToken cancellationToken)
            => new(_name, _function?.MinimumArguments == 0, count, slots, _nested, partition, scratch, read, cancellationToken);

        internal void Reset()
        {
            ReleaseState();
            if (_function is null) { return; }
            bool admit = !_nested.SkipWindowCharge(DocumentWindowCharge.Accumulator);
            bool distinct = _call.Quantifier == OqlAggregateQuantifier.Distinct && _name is not ("MIN" or "MAX");
            long before = _memory.Bytes;
            try
            {
                _accumulator = _evaluator.CreateAggregate(_function, _name, _memory,
                    distinct && !_nested.SkipWindowCharge(DocumentWindowCharge.Distinct), admit,
                    _name != "ARRAY_AGG" || !_nested.SkipWindowCharge(DocumentWindowCharge.ArrayInput));
                if (distinct) { _distinct = _evaluator.DistinctValues(_call); }
            }
            finally { _state.Adopt(_memory.Bytes - before); }
        }

        internal async ValueTask AddAsync(DocumentEvaluationContext document, IReadOnlyList<DocumentEvaluationContext>? group,
            DocumentAggregateMemory.Reservation scratch)
        {
            long checkpoint = scratch.Bytes;
            try
            {
                for (int i = 0; i < _arguments.Length; i++)
                {
                    _arguments[i] = await _evaluator.ReadWindowInputAsync(_call.Arguments[i], document, group, _nested, scratch).ConfigureAwait(false);
                }
                if (_function is null)
                {
                    if (_arguments[0] is long or decimal) { _sum += Number(_arguments[0]!); }
                    return;
                }

                // Adopt native array/list growth and DISTINCT insertions, including on failure.
                int arrayCount = _name == "ARRAY_AGG" ? DocumentBuiltinAggregateFunction.ArrayCount(_accumulator!) : 0;
                long before = _memory.Bytes;
                try
                {
                    _evaluator.AddAggregate(_function, _name, _accumulator!, _distinct, _arguments,
                        _distinct is null || !_nested.SkipWindowCharge(DocumentWindowCharge.Distinct) ? _memory : null);
                }
                finally { _state.Adopt(_memory.Bytes - before); }
                if (_name == "ARRAY_AGG" && DocumentBuiltinAggregateFunction.ArrayCount(_accumulator!) != arrayCount)
                {
                    // Includes UTF-8 writer growth, parsed tokens and the independent JSON result.
                    _arrayBytes += 128L + 12L * _memory.ValueBytes(_arguments[0]);
                }
                if (_name is "MIN" or "MAX" && !_nested.SkipWindowCharge(DocumentWindowCharge.Accumulator))
                {
                    long bytes = _memory.ValueBytes(DocumentBuiltinAggregateFunction.Snapshot(_accumulator!));
                    if (bytes > _extremeBytes) { _state.Charge(bytes - _extremeBytes); }
                    else { _state.Rewind(_state.Bytes - (_extremeBytes - bytes)); }
                    _extremeBytes = bytes;
                }
            }
            finally
            {
                Array.Clear(_arguments);
                scratch.Rewind(checkpoint);
            }
        }

        internal object? Result(bool empty, bool final, DocumentAggregateMemory.Reservation scratch)
        {
            if (empty) { return _name == "COUNT" ? (object)0L : null; }
            if (_function is null) { return _sum; }
            if (_arrayBytes > 0 && !_nested.SkipWindowCharge(DocumentWindowCharge.ArrayOutput))
            { scratch.Charge(512L + _arrayBytes); }
            return final ? _accumulator!.Finish().Value : DocumentBuiltinAggregateFunction.Snapshot(_accumulator!);
        }

        internal void ReleaseState()
        {
            _accumulator = null;
            _distinct = null;
            _state.Rewind(0);
            _extremeBytes = 0;
            _arrayBytes = 0;
            _sum = 0;
        }

        public void Dispose() => ReleaseState();

        private sealed class DebugView
        {
            public DebugView(WindowFold value) { _ = value; }
        }
    }

    internal async ValueTask<object?> ReadWindowInputAsync(OqlExpression expression, DocumentEvaluationContext document,
        IReadOnlyList<DocumentEvaluationContext>? group, DocumentNestedExecutionContext nested, DocumentAggregateMemory.Reservation scratch)
    {
        var memory = Memory;
        long before = memory.Bytes - nested.RetainedBytes;
        long checkpoint = scratch.Bytes;
        try
        {
            var value = await EvaluateAsync(expression, document, group, nested).ConfigureAwait(false);
            if (!nested.SkipWindowCharge(DocumentWindowCharge.ReplayScratch)) { scratch.Retain(value); }
            return value is JsonElement json ? json.Clone() : value;
        }
        finally { memory.Release(memory.Bytes - nested.RetainedBytes - before - (scratch.Bytes - checkpoint)); }
    }
}
