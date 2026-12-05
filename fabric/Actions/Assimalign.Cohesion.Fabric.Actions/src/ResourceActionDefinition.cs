using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.Fabric.Actions;

/// <summary>
/// Describes an action that a resource may expose.
/// </summary>
public sealed class ResourceActionDefinition
{
    /// <summary>
    /// Creates the contract for a named action.
    /// </summary>
    /// <param name="name">The action name within the resource category.</param>
    /// <param name="inputType">The type of input the action accepts.</param>
    /// <param name="writableSpecPaths">The spec paths the action can propose changing.</param>
    public ResourceActionDefinition(string name, Type inputType, IReadOnlyList<string> writableSpecPaths)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(inputType);
        ArgumentNullException.ThrowIfNull(writableSpecPaths);

        string[] paths = [.. writableSpecPaths];
        foreach (var path in paths)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path, nameof(writableSpecPaths));
        }

        Name = name;
        InputType = inputType;
        WritableSpecPaths = Array.AsReadOnly(paths);
    }

    /// <summary>
    /// Gets the action name within the resource category.
    /// </summary>
    public string Name { get; }

    /// <summary>
    /// Gets the type of input the action accepts.
    /// </summary>
    public Type InputType { get; }

    /// <summary>
    /// Gets the spec paths the action can propose changing.
    /// </summary>
    public IReadOnlyList<string> WritableSpecPaths { get; }
}
