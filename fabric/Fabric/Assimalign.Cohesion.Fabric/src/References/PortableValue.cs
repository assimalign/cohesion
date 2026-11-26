using System;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Carries a literal, parameter or portable output for a declaration member.
/// </summary>
/// <typeparam name="T">The type of value carried by the declaration.</typeparam>
// Deviates from the repo interface-first rule per design decision: the concrete value type supports implicit conversions from literals and references.
public sealed class PortableValue<T> where T : notnull
{
    private PortableValue(FabricValue<T> value, ResourceIdentity? source)
    {
        Value = value;
        Source = source;
    }

    /// <summary>
    /// Gets the structural value used by provider packages.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricValue<T> Value { get; }

    /// <summary>
    /// Gets the originating resource identity for an output reference.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity? Source { get; }

    /// <summary>
    /// Converts a literal to a portable value.
    /// </summary>
    /// <param name="literal">The literal value.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    /// <exception cref="ArgumentException">The literal contains the marked text of a reference.</exception>
    public static implicit operator PortableValue<T>(T literal)
        => literal is null ? null! : new(FabricValue<T>.FromLiteral(FabricDeclarationException.ThrowIfLiteralContainsReference(literal)), null);

    /// <summary>
    /// Converts a parameter to a structural reference.
    /// </summary>
    /// <param name="parameter">The environment parameter to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator PortableValue<T>(Parameter parameter)
        => parameter is null ? null! : new(FabricValue<T>.FromRef(parameter.Ref), null);

    /// <summary>
    /// Converts an output to a reference to its source resource.
    /// </summary>
    /// <param name="output">The resource output to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator PortableValue<T>(Output<T> output)
        => output is null ? null! : new(FabricValue<T>.FromRef(output.Ref), output.Source);

    /// <summary>
    /// Formats the target of a reference or the supplied literal.
    /// </summary>
    /// <returns>The formatted description.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public string Describe() => Value.Ref is { } reference ? reference.Target : $"{Value.Literal}";

    /// <inheritdoc />
public override string ToString()
        => Value.Ref is { } reference ? FabricDeclarationException.MarkReference($"a reference to {reference.Target}") : $"{Value.Literal}";
}
