using System;

using Assimalign.Cohesion.Fabric.Serialization;

namespace Assimalign.Cohesion.Fabric.ResourceManager;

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
    /// <exception cref="ArgumentException"><paramref name="name"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> or <paramref name="inputType"/> is <see langword="null"/>.</exception>
    public ResourceActionDefinition(string name, Type inputType)
        : this(name, inputType, null)
    {
    }

    /// <summary>
    /// Creates the contract for a named action with a reader for transported input.
    /// </summary>
    /// <param name="name">The action name within the resource category.</param>
    /// <param name="inputType">The type of input the action accepts.</param>
    /// <param name="readInput">Reads the input. A null reader uses the transport's scalar reader.</param>
    public ResourceActionDefinition(string name, Type inputType, Func<ResourceModelReader, object>? readInput)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(inputType);

        Name = name;
        InputType = inputType;
        ReadInput = readInput;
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
    /// Gets the reader for structured input, when the action supplies one.
    /// </summary>
    public Func<ResourceModelReader, object>? ReadInput { get; }
}
