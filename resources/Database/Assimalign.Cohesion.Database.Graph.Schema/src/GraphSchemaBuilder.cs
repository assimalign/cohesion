using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Schema.Internal;

namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// Declares the elements of one graph type. Edges may refer to nodes declared later.
/// </summary>
[DebuggerDisplay("GraphSchemaBuilder")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class GraphSchemaBuilder
{
    private readonly HashSet<string> _labels = new(StringComparer.Ordinal);
    private readonly HashSet<string> _types = new(StringComparer.Ordinal);
    private readonly List<GqlGraphNodeType> _nodes = [];
    private readonly List<GqlGraphEdgeType> _edges = [];
    private readonly OrderedDictionary<string, GqlSchemaCommand> _indexes = new(StringComparer.Ordinal);
    private readonly List<(string Message, string? MissingLabel)> _errors = [];
    private bool _finished;

    internal GraphSchemaBuilder() { }

    /// <summary>
    /// Declares a node type with one identifying label.
    /// </summary>
    /// <typeparam name="T">The type whose members supply property names and types.</typeparam>
    /// <param name="label">The identifying label, including its case.</param>
    /// <param name="configure">Declares the node's properties and indexes.</param>
    /// <exception cref="ArgumentNullException">The label or callback is null.</exception>
    /// <exception cref="ArgumentException">The label is empty or white space.</exception>
    public void Node<T>(string label, Action<GraphNodeBuilder<T>> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentNullException.ThrowIfNull(configure);
        if (_finished) { return; }

        if (!_labels.Add(label))
        {
            Error(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateLabel, label));
        }
        var element = new ElementBuilder(this, label, relationship: false);
        try
        {
            configure(new GraphNodeBuilder<T>(element));
        }
        finally
        {
            _nodes.Add(new(label, [], element.Finish()));
        }
    }

    /// <summary>
    /// Declares a directed edge type between two declared nodes.
    /// </summary>
    /// <typeparam name="T">The type whose members supply property names and types.</typeparam>
    /// <param name="type">The relationship type.</param>
    /// <param name="source">The identifying label of the source node.</param>
    /// <param name="target">The identifying label of the target node.</param>
    /// <param name="configure">Declares the edge's properties and indexes.</param>
    /// <exception cref="ArgumentNullException">A name or the callback is null.</exception>
    /// <exception cref="ArgumentException">A name is empty or white space.</exception>
    public void Edge<T>(string type, string source, string target, Action<GraphEdgeBuilder<T>> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (!DeclareEdge(type, source, target)) { return; }

        var element = new ElementBuilder(this, type, relationship: true);
        try
        {
            configure(new GraphEdgeBuilder<T>(element));
        }
        finally
        {
            _edges.Add(new(type, source, target, element.Finish()));
        }
    }

    /// <summary>
    /// Declares a directed edge type without properties.
    /// </summary>
    /// <param name="type">The relationship type.</param>
    /// <param name="source">The identifying label of the source node.</param>
    /// <param name="target">The identifying label of the target node.</param>
    /// <exception cref="ArgumentNullException">A name is null.</exception>
    /// <exception cref="ArgumentException">A name is empty or white space.</exception>
    public void Edge(string type, string source, string target)
    {
        if (DeclareEdge(type, source, target)) { _edges.Add(new(type, source, target, [])); }
    }

    private bool DeclareEdge(string type, string source, string target)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        if (_finished) { return false; }

        if (!_types.Add(type))
        {
            Error(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateRelationshipType, type));
        }
        // Reserve each unresolved endpoint's place in the diagnostics. A later node
        // can satisfy the reference without moving any subsequent error.
        if (!_labels.Contains(source))
        {
            _errors.Add((string.Format(CultureInfo.CurrentCulture, ErrorMessages.MissingSource, type, source), source));
        }
        if (!_labels.Contains(target))
        {
            _errors.Add((string.Format(CultureInfo.CurrentCulture, ErrorMessages.MissingTarget, type, target), target));
        }
        return true;
    }

    internal void Error(string message) => _errors.Add((message, null));

    internal void AddIndex(GqlSchemaCommand index)
    {
        if (!_indexes.TryAdd(index.Name!, index))
        {
            Error(string.Format(CultureInfo.CurrentCulture, ErrorMessages.DuplicateIndex, index.Name));
        }
    }

    internal GraphSchema Build(DatabaseName name)
    {
        _finished = true;
        var errors = _errors.Where(error => error.MissingLabel is null || !_labels.Contains(error.MissingLabel))
            .Select(error => error.Message).ToArray();
        if (errors.Length != 0) { throw new GraphSchemaException(errors); }
        if (_nodes.Count == 0 && _edges.Count == 0) { return new GraphSchema(name, []); }

        var add = new GqlSchemaCommand
        {
            Kind = GqlSchemaObjectKind.GraphType,
            GraphType = new GqlGraphTypeCommand
            {
                Operation = GqlGraphTypeOperation.Add,
                Nodes = _nodes.AsReadOnly(),
                Edges = _edges.AsReadOnly()
            }
        };
        return new GraphSchema(name, Array.AsReadOnly<GqlSchemaCommand>([add, .. _indexes.Values]));
    }

    private sealed class DebugView
    {
        public DebugView(GraphSchemaBuilder value) { }
    }
}
