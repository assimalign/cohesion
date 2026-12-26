using System.Collections.Generic;
using System.Diagnostics;

using Assimalign.Cohesion.Database.Documents.Language;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// What a grouped select reads from its groups: the keys, and the aggregates that a group computes
/// while its rows arrive.
/// </summary>
/// <remarks>
/// Planning fills it. The plan is shared after that, so nothing changes it then.
/// </remarks>
[DebuggerDisplay("Keys = {KeyCount}, Aggregates = {Aggregates.Count}")]
[DebuggerTypeProxy(typeof(DocumentGrouping.DebugView))]
internal sealed class DocumentGrouping
{
    // A slot below the number of keys is a key. The aggregates follow.
    private readonly Dictionary<OqlExpression, int> _slots = new(ReferenceEqualityComparer.Instance);
    private readonly List<OqlCallExpression> _aggregates = [];

    // The paths that go on behind a key, with the number of steps that the key has taken already.
    private Dictionary<OqlExpression, int>? _parts;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentGrouping"/> class.
    /// </summary>
    /// <param name="keyCount">The number of GROUP BY keys.</param>
    public DocumentGrouping(int keyCount)
    {
        KeyCount = keyCount;
    }

    public int KeyCount { get; }

    /// <summary>
    /// Gets the aggregates that need a state of their own.
    /// </summary>
    public IReadOnlyList<OqlCallExpression> Aggregates => _aggregates;

    /// <summary>
    /// Gets or sets whether an expression of the select reads the first row of a group beside its keys.
    /// </summary>
    public bool ReadsRow { get; set; }

    public bool TryFind(OqlExpression expression, out int slot) => _slots.TryGetValue(expression, out slot);

    public void AddKey(OqlExpression expression, int key) => _slots[expression] = key;

    /// <summary>
    /// Lets a path read a part of a key.
    /// </summary>
    /// <param name="path">The path, which begins with the key.</param>
    /// <param name="key">The place of the key.</param>
    /// <param name="start">The first step behind the key.</param>
    public void AddKeyPart(OqlPathExpression path, int key, int start)
    {
        _slots[path] = key;
        (_parts ??= new(ReferenceEqualityComparer.Instance))[path] = start;
    }

    /// <summary>
    /// Gets whether an expression reads a part of its key, and where its own steps begin.
    /// </summary>
    public bool TryFindPart(OqlExpression expression, out int start)
    {
        start = 0;
        return _parts is not null && _parts.TryGetValue(expression, out start);
    }

    public void AddAggregate(OqlCallExpression call)
    {
        _slots.Add(call, KeyCount + _aggregates.Count);
        _aggregates.Add(call);
    }

    /// <summary>
    /// Lets an aggregate read the state of an equal one.
    /// </summary>
    /// <param name="call">The aggregate.</param>
    /// <param name="index">The place of the equal one in <see cref="Aggregates"/>.</param>
    public void ShareAggregate(OqlCallExpression call, int index) => _slots.Add(call, KeyCount + index);

    private sealed class DebugView
    {
        private readonly DocumentGrouping _target;

        public DebugView(DocumentGrouping value)
        {
            _target = value;
        }

        public int KeyCount => _target.KeyCount;
        public IReadOnlyList<OqlCallExpression> Aggregates => _target.Aggregates;
        public bool ReadsRow => _target.ReadsRow;
    }
}
