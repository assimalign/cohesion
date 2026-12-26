using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

[global::System.Diagnostics.DebuggerDisplay("DocumentBuiltinAggregateFunction {Name}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DocumentBuiltinAggregateFunction.DebugView))]
internal sealed class DocumentBuiltinAggregateFunction : DocumentAggregateFunction
{
    private readonly string _name;

    internal DocumentBuiltinAggregateFunction(OqlFunction definition, int count)
        : base(definition.Name, count, definition.ResultType,
            count == 0 || definition.Name == "ARRAY_AGG" ? DocumentNullBehavior.CalledOnNullOrMissingInput : DocumentNullBehavior.PropagateMissingOrNull)
    {
        _name = definition.Name;
    }

    protected override DocumentAggregateAccumulator CreateAccumulatorCore(scoped in DocumentFunctionContext context)
        => new Accumulator(this, context.CancellationToken);

    internal DocumentAggregateAccumulator CreateAccumulator(scoped in DocumentFunctionContext context,
        DocumentAggregateMemory? memory, string? writeVerb, int maxDepth, string resultClause)
    {
        var accumulator = (Accumulator)base.CreateAccumulator(in context);
        accumulator.Configure(memory, writeVerb, maxDepth, resultClause);
        return accumulator;
    }

    // Only engine-owned native transitions have a repeatable final projection.
    internal static object? Snapshot(DocumentAggregateAccumulator accumulator)
        => ((Accumulator)accumulator).Snapshot().Value;

    internal static int ArrayCount(DocumentAggregateAccumulator accumulator) => ((Accumulator)accumulator).ArrayCount;

    // Every aggregate leaves out what it has no use for. COUNT(*) has no value to look at.
    internal bool Takes(object? value) => _name switch
    {
        "ARRAY_AGG" => value is not DocumentMissing,
        "BOOL_AND" or "BOOL_OR" or "EVERY" => value is bool,
        "STDDEV" or "VARIANCE" => value is decimal or long,
        _ => MinimumArguments == 0 || value is not (null or DocumentMissing),
    };

    // A lent value is a part of a document that is gone with the next row, so the state gets a copy. It then
    // pays for the least or the greatest value as it does for the values of an array.
    internal void Add(ref DocumentAggregateState state, object? value, DocumentAggregateMemory? memory, bool isLent, CancellationToken cancellationToken)
    {
        if (!Takes(value)) { return; }
        try
        {
            state.Count = checked(state.Count + 1);
            switch (_name)
            {
                case "COUNT":
                    return;
                case "SUM" or "AVG":
                    state.Sum += DocumentExpressionEvaluator.Number(value!);
                    return;
                case "BOOL_AND" or "BOOL_OR" or "EVERY":
                    if (value is true) { state.Sum++; }
                    return;
                case "STDDEV" or "VARIANCE":
                    state.Value ??= new DocumentSampleStatistics();
                    ((DocumentSampleStatistics)state.Value).Add(DocumentExpressionEvaluator.Number(value!));
                    return;
                case "ARRAY_AGG":
                    if (state.Value is null) { memory?.Charge(96); state.Value = new List<object?>(); }
                    memory?.Retain(value);
                    ((List<object?>)state.Value).Add(isLent ? Own(value) : value);
                    return;
            }
            if (state.Count > 1)
            {
                int order = DocumentExpressionEvaluator.Compare(value, state.Value, cancellationToken);
                if (_name == "MIN" ? order >= 0 : order <= 0) { return; }
            }
            if (isLent) { memory!.Charge(memory.ValueBytes(value) - (state.Count == 1 ? 0 : memory.ValueBytes(state.Value))); }
            state.Value = isLent ? Own(value) : value;
        }
        catch (OverflowException error)
        { throw new DocumentPlanningException("CD02007", ErrorMessages.ExpressionEvaluatorEvaluateFailure2, innerException: error); }
    }

    // The result of the values so far. How deep an array may be nested depends on the place that reads it.
    internal object? Read(in DocumentAggregateState state, string? writeVerb, int maxDepth, string resultClause, CancellationToken cancellationToken)
    {
        if (_name == "COUNT") { return state.Count; }
        if (state.Count == 0) { return null; }
        try
        {
            return _name switch
            {
                "SUM" => state.Sum,
                "AVG" => state.Sum / state.Count,
                "BOOL_OR" => state.Sum > 0m,
                "BOOL_AND" or "EVERY" => state.Sum == state.Count,
                "STDDEV" or "VARIANCE" => ((DocumentSampleStatistics)state.Value!).Finish(_name == "STDDEV"),
                "ARRAY_AGG" => DocumentJsonValue.Array(Elements((List<object?>)state.Value!, cancellationToken), writeVerb, maxDepth, resultClause),
                _ => state.Value,
            };
        }
        catch (OverflowException error)
        { throw new DocumentPlanningException("CD02007", ErrorMessages.ExpressionEvaluatorEvaluateFailure2, innerException: error); }
    }

    private static object? Own(object? value) => value is JsonElement json ? DocumentJsonValue.Own(json) : value;

    private static IEnumerable<object?> Elements(List<object?> values, CancellationToken cancellationToken)
    {
        foreach (var value in values) { cancellationToken.ThrowIfCancellationRequested(); yield return value; }
    }

    // The state of a call that takes the rows of a window frame.
    [global::System.Diagnostics.DebuggerDisplay("Accumulator")]
    [global::System.Diagnostics.DebuggerTypeProxy(typeof(Accumulator.DebugView))]
    private sealed class Accumulator : DocumentAggregateAccumulator
    {
        private readonly DocumentBuiltinAggregateFunction _function;
        private readonly CancellationToken _cancellationToken;
        private DocumentAggregateState _state;
        private DocumentAggregateMemory? _memory;
        private string? _writeVerb;
        private int _maxDepth = 256;
        private string _resultClause = "SELECT";

        internal int ArrayCount => _state.Value is List<object?> values ? values.Count : 0;

        internal Accumulator(DocumentBuiltinAggregateFunction function, CancellationToken cancellationToken)
        {
            _function = function;
            _cancellationToken = cancellationToken;
        }

        internal void Configure(DocumentAggregateMemory? memory, string? writeVerb, int maxDepth, string resultClause)
        {
            _memory = memory;
            _writeVerb = writeVerb;
            _maxDepth = maxDepth;
            _resultClause = resultClause;
        }

        protected override void AddCore(scoped in DocumentArguments arguments)
            => _function.Add(ref _state, arguments.Count == 0 ? null : arguments[0].Value, _memory, isLent: false, _cancellationToken);

        protected override DocumentValue FinishCore()
        {
            try { return Snapshot(); }
            finally { _state = default; }
        }

        internal DocumentValue Snapshot() => new(_function.Read(in _state, _writeVerb, _maxDepth, _resultClause, _cancellationToken));

        private sealed class DebugView
        {
            public DebugView(Accumulator value) { _ = value; }
        }
    }

    private sealed class DebugView
    {
        private readonly DocumentBuiltinAggregateFunction _target;
        public DebugView(DocumentBuiltinAggregateFunction value) { _target = value; }
        public DocumentFunctionName Name => _target.Name;
    }
}
