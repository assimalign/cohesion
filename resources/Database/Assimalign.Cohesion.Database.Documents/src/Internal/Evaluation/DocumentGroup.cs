using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// One group of a grouped select: the values of its keys and the states of its aggregates.
/// </summary>
[DebuggerDisplay("Keys = {Keys.Length}, States = {States.Length}, Bytes = {Bytes}")]
[DebuggerTypeProxy(typeof(DocumentGroup.DebugView))]
internal sealed class DocumentGroup
{
    private readonly DocumentExpressionEvaluator.GroupFold _fold;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentGroup"/> class.
    /// </summary>
    /// <param name="fold">Computes the aggregates and reads the values of the group.</param>
    /// <param name="keys">The values of the keys, which the group owns.</param>
    public DocumentGroup(DocumentExpressionEvaluator.GroupFold fold, object?[] keys)
    {
        _fold = fold;
        Keys = keys;
    }

    public object?[] Keys { get; }

    /// <summary>
    /// Gets or sets the states of the aggregates. A group that keeps its rows has them from its turn on.
    /// </summary>
    public DocumentAggregateState[] States { get; set; } = [];

    /// <summary>
    /// Gets or sets what the select reads beside the keys and the aggregates: the names of the keys, and
    /// the first row of the group when an expression needs it.
    /// </summary>
    public DocumentEvaluationContext Row { get; set; }

    /// <summary>
    /// Gets or sets the rows of the group, or null when no GROUP AS shows them.
    /// </summary>
    public List<DocumentEvaluationContext>? Rows { get; set; }

    /// <summary>
    /// Gets or sets what the statement gives back when this group has had its turn.
    /// </summary>
    public long Bytes { get; set; }

    /// <summary>
    /// Computes the aggregates of a group that keeps its rows.
    /// </summary>
    public ValueTask AddRowsAsync() => _fold.AddRowsAsync(this);

    /// <summary>
    /// Reads an expression that is a key or an aggregate of the select.
    /// </summary>
    public bool TryRead(OqlExpression expression, out object? value) => _fold.TryRead(this, expression, out value);

    /// <summary>
    /// Gets whether a value is a key with a buffer of its own. When the group keeps its rows, a key is a part
    /// of one of them.
    /// </summary>
    public bool OwnsKey(JsonElement value)
    {
        if (Rows is not null) { return false; }
        foreach (object? key in Keys)
        {
            if (key is JsonElement json && JsonMarshal.GetRawUtf8Value(json) == JsonMarshal.GetRawUtf8Value(value)) { return true; }
        }
        return false;
    }

    private sealed class DebugView
    {
        private readonly DocumentGroup _target;

        public DebugView(DocumentGroup value)
        {
            _target = value;
        }

        public object?[] Keys => _target.Keys;
        public DocumentAggregateState[] States => _target.States;
        public DocumentEvaluationContext Row => _target.Row;
        public List<DocumentEvaluationContext>? Rows => _target.Rows;
        public long Bytes => _target.Bytes;
    }
}
