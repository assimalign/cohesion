using System;
using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Protocol;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>Statement-owned retained execution memory; no shared atomics or process-heap samples.</summary>
[global::System.Diagnostics.DebuggerDisplay("GraphQueryMemory")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphQueryMemory.DebugView))]
internal sealed class GraphQueryMemory
{
    private GraphQueryMemoryPool? _pool;
    private GraphQueryMemoryBuffers? _buffers;
    private Dictionary<object, (int References, ContainerShape Shape, long Bytes)>? _values;
    private Stack<object?>? _pending;
    private List<object>? _journal;
    private HashSet<object>? _parameterSnapshots;

    internal GraphQueryMemory(long limit, GraphQueryMemoryPool? pool = null)
    {
        Limit = limit;
        _pool = pool;
    }

    internal long Limit { get; }
    internal long RetainedBytes { get; private set; }
    internal long PeakRetainedBytes { get; private set; }
    internal int ActiveLeases { get; private set; }
    internal long RetainedBufferCapacity => (long)(_values?.EnsureCapacity(0) ?? 0) + (_pending?.EnsureCapacity(0) ?? 0) + (_journal?.Capacity ?? 0);

    internal enum ContainerShape : byte
    {
        Unknown,
        Scalar,
        HasGraphElement
    }

    private static readonly AsyncLocal<Func<object, string, bool>?> _callContainerHook = new();

    internal static Func<object, string, bool>? CallContainerTestHook
    {
        get => _callContainerHook.Value;
        set => _callContainerHook.Value = value;
    }

    // The outer binding table owns its imported values throughout CALL. Store the shape in
    // the existing identity entry so repeated imports require neither a walk nor a new grant.
    internal bool IsScalarContainer(object value, CancellationToken token)
    {
        if (value is GraphNode or GraphRelationship or GraphPath or IReadOnlyList<GraphNode> or IReadOnlyList<GraphRelationship>) { return false; }
        if (value is not (IList or IReadOnlyDictionary<string, object?>) || value is byte[]) { return true; }
        if (_values is null || !_values.TryGetValue(value, out var retained)) { return false; }
        var hook = CallContainerTestHook;
        if (hook?.Invoke(value, "cache") == false) { return false; }
        if (retained.Shape != ContainerShape.Unknown) { return retained.Shape == ContainerShape.Scalar; }
        RuntimeHelpers.EnsureSufficientExecutionStack();
        bool scalar = true;
        if (value is IReadOnlyDictionary<string, object?> map)
        {
            foreach (var entry in map)
            {
                if (!ScalarElement(entry.Value)) { scalar = false; break; }
            }
        }
        else if (value is IList list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (!ScalarElement(list[i])) { scalar = false; break; }
            }
        }
        _values[value] = (retained.References, scalar ? ContainerShape.Scalar : ContainerShape.HasGraphElement, retained.Bytes);
        return scalar;

        bool ScalarElement(object? element)
        {
            hook?.Invoke(value, "refresh");
            token.ThrowIfCancellationRequested();
            return element is null || IsScalarContainer(element, token);
        }
    }

    internal void Bind(GraphParameters? parameters) => _parameterSnapshots = parameters?.Snapshots;

    internal void RetainValue(object? value, CancellationToken token)
    {
        var buffers = _buffers ??= _pool?.RentBuffers() ?? new();
        var values = _values ??= buffers.Values;
        var pending = _pending ??= buffers.Pending;
        var journal = _journal ??= buffers.Journal;
        var visit = CallContainerTestHook;
        long scalars = 0;
        pending.Push(value);
        try
        {
            while (pending.TryPop(out var current))
            {
                token.ThrowIfCancellationRequested();
                if (current is null) { continue; }
                if (!GraphValueMemory.IsTracked(current))
                {
                    long scalarBytes = GraphValueMemory.Shallow(current);
                    Add(scalarBytes); scalars += scalarBytes;
                    GraphValueMemory.PushChildren(current, pending, token, visit);
                    continue;
                }
                if (values.TryGetValue(current, out var retained))
                {
                    int references = checked(retained.References + 1);
                    long retainedBytes = retained.Bytes;
                    if (current is ValueType && ReferenceEquals(current, value))
                    {
                        // A scalar first retained inside a container may later become an
                        // operator root. Include that owner entry once, without recharging storage.
                        long rootBytes = 96 + GraphValueMemory.Shallow(current);
                        if (rootBytes > retainedBytes) { Add(rootBytes - retainedBytes); retainedBytes = rootBytes; }
                    }
                    values[current] = (references, retained.Shape, retainedBytes);
                    journal.Add(current);
                    continue;
                }
                // Nested boxed scalars need only the identity entry. Root grants also cover
                // owner-map bookkeeping; containers keep the conservative combined grant.
                long bytes = (current is ValueType && !ReferenceEquals(current, value) ? 48 : 96) + GraphValueMemory.Shallow(current);
                Add(bytes);
                // The first operator to keep a parameter also acquires a statement reference.
                // Journal both increments so cancellation partway through the children undoes both.
                bool parameter = _parameterSnapshots?.Contains(current) == true;
                values.Add(current, (parameter ? 2 : 1, ContainerShape.Unknown, bytes));
                journal.Add(current);
                if (parameter) { journal.Add(current); }
                GraphValueMemory.PushChildren(current, pending, token, visit);
            }
        }
        catch
        {
            // Roll back only the successful increments, without walking descendants twice.
            for (int i = journal.Count - 1; i >= 0; i--)
            {
                var current = journal[i];
                var retained = values[current];
                if (retained.References == 1) { values.Remove(current); Release(retained.Bytes); }
                else { values[current] = (retained.References - 1, retained.Shape, retained.Bytes); }
            }
            Release(scalars);
            throw;
        }
        finally { pending.Clear(); journal.Clear(); }
    }

    internal void ReleaseValue(object? value)
    {
        var values = _values!;
        var pending = _pending!;
        var visit = CallContainerTestHook;
        pending.Push(value);
        while (pending.TryPop(out var current))
        {
            if (current is null) { continue; }
            if (!GraphValueMemory.IsTracked(current))
            {
                Release(GraphValueMemory.Shallow(current));
                GraphValueMemory.PushChildren(current, pending, visit: visit, action: "release");
                continue;
            }
            var retained = values[current];
            if (retained.References > 1) { values[current] = (retained.References - 1, retained.Shape, retained.Bytes); continue; }
            values.Remove(current);
            Release(retained.Bytes);
            GraphValueMemory.PushChildren(current, pending, visit: visit, action: "release");
        }
    }

    internal GraphMemoryLease Reserve(long bytes)
    {
        Add(bytes);
        ActiveLeases++;
        return new(this, bytes);
    }

    internal Dictionary<object, int> RentOwner() => _pool?.RentOwner() ?? new(ReferenceEqualityComparer.Instance);
    internal void ReturnOwner(Dictionary<object, int> owner) => _pool?.ReturnOwner(owner);

    internal void Add(long bytes)
    {
        if (bytes < 0) { throw new ArgumentOutOfRangeException(nameof(bytes)); }
        if (bytes > Limit - RetainedBytes)
        { throw new GraphPlanningException("CG05020", string.Format(CultureInfo.CurrentCulture, ErrorMessages.QueryMemoryBudgetExceeded, Limit)); }
        RetainedBytes += bytes;
        PeakRetainedBytes = Math.Max(PeakRetainedBytes, RetainedBytes);
    }

    internal void Release(long bytes)
    {
        if (bytes < 0 || bytes > RetainedBytes) { throw new ArgumentOutOfRangeException(nameof(bytes)); }
        RetainedBytes -= bytes;
    }

    internal void EndLease(long bytes)
    {
        Release(bytes);
        ActiveLeases--;
        if (ActiveLeases != 0) { return; }
        if (_parameterSnapshots is { } snapshots)
        {
            _parameterSnapshots = null;
            foreach (var parameter in snapshots)
            {
                if (_values?.ContainsKey(parameter) == true) { ReleaseValue(parameter); }
            }
        }
        if (RetainedBytes == 0)
        {
            // LastStatementMetrics preserves totals, never the workspaces those totals describe.
            _values = null; _pending = null; _journal = null;
            var buffers = _buffers;
            _buffers = null;
            var pool = _pool;
            _pool = null;
            if (buffers is not null) { pool?.ReturnBuffers(buffers); }
        }
    }

    private sealed class DebugView
    {
        public DebugView(global::Assimalign.Cohesion.Database.Graph.Internal.GraphQueryMemory value)
        {
            _ = value;
        }
    }
}
