using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Internal;

internal static class GraphNumberAssignment
{
    extension(GraphOperation operation)
    {
        [return: NotNullIfNotNull(nameof(properties))]
        internal IReadOnlyDictionary<string, object?>? AssignNumbers(IReadOnlyList<string>? labels,
            string? relationship, IReadOnlyDictionary<string, object?>? properties)
        {
            var declarations = operation.NumberRules;
            if (declarations.IsEmpty || properties is null || properties.Count == 0) { return properties; }
            Dictionary<string, object?>? copy = null;
            for (int i = 0; i < (labels?.Count ?? 1); i++)
            {
                string owner = relationship ?? labels![i];
                foreach (var rule in declarations.For(relationship is not null, owner))
                {
                    if (!properties.TryGetValue(rule.Property, out var value) || value is null || !GraphValueComparer.IsNumber(value)) { continue; }
                    if (GraphDatabase.TypeOf(value) == rule.Type) { continue; }
                    if (copy is null)
                    {
                        operation.EnsureQueryBudget();
                        operation.Updates.Charge(128L + 96L * properties.Count);
                        copy = new Dictionary<string, object?>(properties, StringComparer.Ordinal);
                    }
                    // Never round through two types. Check every other label against
                    // the first assignment, including one already satisfied on input.
                    if (!copy.TryGetValue(rule.Property, out var original) || GraphDatabase.TypeOf(original) != GraphDatabase.TypeOf(value)) { continue; }
                    try { copy[rule.Property] = GraphExpressionEvaluator.ConvertNumber(value, rule.Type); }
                    catch (Exception error) when (error is ArithmeticException or FormatException or InvalidCastException)
                    {
                        throw DatabaseException.CreateGraphFailure("CG03003", string.Format(CultureInfo.InvariantCulture,
                            ErrorMessages.GraphNumberOutOfRange, rule.Property, owner, Name(rule.Type), value));
                    }
                }
            }
            if (copy is null) { return properties; }
            if (labels is { Count: > 1 })
            {
                for (int i = 0; i < labels.Count; i++)
                {
                    foreach (var rule in declarations.For(false, labels[i]))
                    {
                        if (copy.TryGetValue(rule.Property, out var value) && value is not null && GraphValueComparer.IsNumber(value))
                        { Validate(copy, labels[i], rule.Property, rule.Type, false); }
                    }
                }
            }
            return new ReadOnlyDictionary<string, object?>(copy);
        }
    }

    internal static void Validate(IReadOnlyDictionary<string, object?>? properties, string owner, string name,
        DatabaseType? type, bool required)
    {
        if (properties is null || !properties.TryGetValue(name, out var value) || value is null)
        {
            if (required)
            {
                throw DatabaseException.CreateGraphFailure("CG03003", string.Format(CultureInfo.CurrentCulture,
                    ErrorMessages.RequiredGraphProperty, name, owner));
            }
            return;
        }
        if (type is not { } expected) { return; }
        var actual = GraphDatabase.TypeOf(value);
        if (actual != expected)
        {
            throw DatabaseException.CreateGraphFailure("CG03003", string.Format(CultureInfo.CurrentCulture,
                ErrorMessages.GraphPropertyMismatch, name, owner, Name(expected), Name(actual)));
        }
    }

    private static string Name(DatabaseType type) => type == DatabaseType.Geometry ? "POINT" : type.ToString().ToUpperInvariant();
}
