using System;
using System.Collections;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Collections.Generic;
using System.Threading;

using Assimalign.Cohesion.Database.Graph.Protocol;
using Assimalign.Cohesion.Database.Graph.Protocol.Internal;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>Statement-owned retained execution memory; no shared atomics or process-heap samples.</summary>
[global::System.Diagnostics.DebuggerDisplay("GraphQueryMemory")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Graph.Internal.GraphQueryMemory.DebugView))]
internal sealed class GraphQueryMemory : IGraphMeasuredValues
{
    // A short list or map is walked again sooner than it is looked up.
    internal const int MinimumKnownValues = 32;

    private GraphQueryMemoryPool? _pool;
    private GraphQueryMemoryBuffers? _buffers;
    private Dictionary<object, Entry>? _values;
    private Dictionary<object, GraphContainerFacts>? _facts;
    private Stack<object?>? _pending;
    private List<object>? _journal;
    private HashSet<object>? _parameterSnapshots;
    private List<object>? _heldParameters;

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

    internal readonly record struct Entry(int References, ContainerShape Shape, long Bytes, bool HasFacts = false);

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
        _values[value] = retained with { Shape = scalar ? ContainerShape.Scalar : ContainerShape.HasGraphElement };
        return scalar;

        bool ScalarElement(object? element)
        {
            hook?.Invoke(value, "refresh");
            token.ThrowIfCancellationRequested();
            return element is null || IsScalarContainer(element, token);
        }
    }

    internal void Bind(GraphParameters? parameters) => _parameterSnapshots = parameters?.Snapshots;

    /// <inheritdoc />
    public bool TryGetSize(object container, bool entities, out GraphMeasuredSize size)
    {
        if (_facts is not null && _facts.TryGetValue(container, out var facts) && (entities ? facts.WireSize : facts.Size) is { } known)
        {
            CallContainerTestHook?.Invoke(container, "known");
            size = known;
            return true;
        }
        size = default;
        return false;
    }

    /// <inheritdoc />
    public void KeepSize(object container, bool entities, GraphMeasuredSize size)
    {
        if (size.Values < MinimumKnownValues || !TryGetFacts(container, out var facts)) { return; }
        _facts![container] = entities ? facts with { WireSize = size } : facts with { Size = size };
    }

    /// <summary>
    /// Gets the hash code of a retained list or map that was hashed before.
    /// </summary>
    internal bool TryGetHash(object container, out (int Code, int Values) hash)
    {
        if (_facts is not null && _facts.TryGetValue(container, out var facts) && facts.Hash is { } known) { hash = known; return true; }
        hash = default;
        return false;
    }

    /// <summary>
    /// Keeps the hash code of a list or map when the statement retains it.
    /// </summary>
    internal void KeepHash(object container, (int Code, int Values) hash)
    {
        if (TryGetFacts(container, out var facts)) { _facts![container] = facts with { Hash = hash }; }
    }

    // A retained container does not change, and its entry leaves together with its facts. The facts of a container
    // take less than the grants of the values in it, so they have no grant of their own.
    private bool TryGetFacts(object container, out GraphContainerFacts facts)
    {
        facts = default;
        if (_values is null || !_values.TryGetValue(container, out var retained)) { return false; }
        _facts ??= new(ReferenceEqualityComparer.Instance);
        if (retained.HasFacts) { facts = _facts[container]; }
        else { _values[container] = retained with { HasFacts = true }; }
        return true;
    }

    private void Forget(object value, Entry retained)
    {
        _values!.Remove(value);
        if (retained.HasFacts) { _facts!.Remove(value); }
        Release(retained.Bytes);
    }

    internal void RetainValue(object? value, CancellationToken token)
    {
        var buffers = _buffers ??= _pool?.RentBuffers() ?? new();
        var values = _values ??= buffers.Values;
        var pending = _pending ??= buffers.Pending;
        var journal = _journal ??= buffers.Journal;
        var visit = CallContainerTestHook;
        long scalars = 0;
        int held = 0;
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
                    values[current] = retained with { References = references, Bytes = retainedBytes };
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
                values.Add(current, new(parameter ? 2 : 1, ContainerShape.Unknown, bytes));
                journal.Add(current);
                if (parameter) { journal.Add(current); (_heldParameters ??= []).Add(current); held++; }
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
                if (retained.References == 1) { Forget(current, retained); }
                else { values[current] = retained with { References = retained.References - 1 }; }
            }
            _heldParameters?.RemoveRange(_heldParameters.Count - held, held);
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
            if (retained.References > 1) { values[current] = retained with { References = retained.References - 1 }; continue; }
            Forget(current, retained);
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
        _parameterSnapshots = null;
        if (_heldParameters is { } held)
        {
            _heldParameters = null;
            foreach (object parameter in held) { ReleaseValue(parameter); }
        }
        if (RetainedBytes == 0)
        {
            // LastStatementMetrics preserves totals, never the workspaces those totals describe.
            _values = null; _pending = null; _journal = null; _facts = null;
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
