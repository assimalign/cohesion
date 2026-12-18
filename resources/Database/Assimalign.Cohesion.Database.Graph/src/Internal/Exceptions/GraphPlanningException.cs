using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Protocol;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

/// <summary>A planner rejection with a stable diagnostic and the offending node's source span.</summary>
internal sealed class GraphPlanningException : DatabaseException
{
    private static readonly string _failed = ErrorMessages.FunctionCallbackFailure;
    internal static bool IsExternalFunctionFailure(Exception error, CancellationToken token) => error is not (DatabaseException or OutOfMemoryException or InsufficientExecutionStackException)
        && !(error is OperationCanceledException && token.IsCancellationRequested);
    internal static GraphPlanningException FunctionFailed(GraphFunctionName name, Exception error, Location? location = null)
        => new("CG05021", string.Format(CultureInfo.CurrentCulture, _failed, name, error.Message), location, error);
    internal static GraphPlanningException FunctionContract(GraphFunctionName name, Location? location = null)
        => new("CG05021", string.Format(CultureInfo.CurrentCulture, _failed, name, ErrorMessages.FunctionContractInvalid), location);

    internal static void ValidateFunctionValue(GraphFunction function, object? value, GraphFunctionType type, bool argument = false)
    {
        try { GraphCompositeEncoding.Measure(value); }
        catch (DatabaseTypeException error) when (argument)
        { throw new GraphPlanningException("CG02013", error.Message, innerException: error); }
        catch (DatabaseTypeException error) { throw FunctionFailed(function.Name, error); }
        if (!type.Accepts(value) || !SupportedScalars(value))
        {
            if (argument) { throw new GraphPlanningException("CG02013", string.Format(CultureInfo.CurrentCulture, ErrorMessages.FunctionValue, function.Name)); }
            throw FunctionContract(function.Name);
        }
    }

    // Measure has already bounded ordinary lists and maps. Graph entities are opaque to it.
    private static bool SupportedScalars(object? value)
    {
        if (value is DatabaseVector or DatabaseGeometry or DatabaseGeography) { return false; }
        if (value is GraphNode node) { return SupportedProperties(node.Properties); }
        if (value is GraphRelationship edge) { return SupportedProperties(edge.Properties); }
        if (value is GraphPath path)
        {
            if (path.Nodes is { } nodes)
            { foreach (var item in nodes) { if (!SupportedProperties(item.Properties)) { return false; } } }
            if (path.Relationships is { } edges)
            { foreach (var item in edges) { if (!SupportedProperties(item.Properties)) { return false; } } }
        }
        if (value is double number) { return double.IsFinite(number); }
        if (value is float single) { return float.IsFinite(single); }
        if (value is IReadOnlyDictionary<string, object?> map)
        { foreach (var pair in map) { if (!SupportedScalars(pair.Value)) { return false; } } }
        else if (value is IList list && value is not byte[])
        { foreach (var child in list) { if (!SupportedScalars(child)) { return false; } } }
        return true;
    }

    // Callback-created entities may contain shared or cyclic property collections. Examine each
    // reachable container once by reference, without copying, mutating or imposing a wire limit.
    private static bool SupportedProperties(IReadOnlyDictionary<string, object?>? properties)
    {
        if (properties is null) { return true; }
        Stack<object>? pending = null;
        HashSet<object>? visited = null;
        foreach (var pair in properties)
        { if (!Visit(pair.Value)) { return false; } }

        while (pending is { Count: > 0 })
        {
            switch (pending.Pop())
            {
                case IReadOnlyDictionary<string, object?> map:
                    foreach (var pair in map) { if (!Visit(pair.Value)) { return false; } }
                    break;
                case IList list:
                    foreach (var item in list) { if (!Visit(item)) { return false; } }
                    break;
                case GraphPath path:
                    if (path.Nodes is { } nodes)
                    { foreach (var node in nodes) { if (!Visit(node.Properties)) { return false; } } }
                    if (path.Relationships is { } edges)
                    { foreach (var edge in edges) { if (!Visit(edge.Properties)) { return false; } } }
                    break;
            }
        }
        return true;

        bool Visit(object? value)
        {
            if (value is DatabaseVector or DatabaseGeometry or DatabaseGeography) { return false; }
            object? container = value switch
            {
                GraphNode node => node.Properties,
                GraphRelationship edge => edge.Properties,
                GraphPath or IReadOnlyDictionary<string, object?> => value,
                IList when value is not byte[] => value,
                _ => null
            };
            if (container is not null)
            {
                visited ??= new HashSet<object>(ReferenceEqualityComparer.Instance) { properties };
                if (visited.Add(container)) { (pending ??= new Stack<object>()).Push(container); }
            }
            return true;
        }
    }

    internal GraphPlanningException(string code, string message, Location? location = null, Exception? innerException = null)
        : base(message, [new Diagnostic
        {
            Code = code,
            Message = message,
            Severity = DiagnosticSeverity.Error,
            Location = location is null ? null : DiagnosticLocation.Absolute,
            Start = location?.Start,
            End = location?.End,
            Line = location?.StartLine ?? 1,
        }], innerException)
    {
    }

    internal bool IsUndoLedgerLimit { get; init; }

    internal GraphPlanningException At(Location? location) => Diagnostics[0].Start is not null || location is null
        ? this : new(Diagnostics[0].Code!, Message, location, InnerException) { IsUndoLedgerLimit = IsUndoLedgerLimit };
}
