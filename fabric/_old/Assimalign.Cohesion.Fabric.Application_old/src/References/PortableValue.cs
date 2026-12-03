using System;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Carries a literal, parameter or portable output for a declaration member.
/// </summary>
/// <typeparam name="T">The type of value carried by the declaration.</typeparam>
// Deviates from the repo interface-first rule per design decision: the concrete value type supports implicit conversions from literals and references.
public sealed class PortableValue<T> : IFabricDeclaredValue<T> where T : notnull
{
    private readonly FabricValue<T> _value;
    private readonly ResourceIdentity? _source;

    private PortableValue(FabricValue<T> value, ResourceIdentity? source)
    {
        _value = value;
        _source = source;
    }

    FabricValue<T> IFabricDeclaredValue<T>.Value => _value;

    ResourceIdentity? IFabricDeclaredValue<T>.Source => _source;

    /// <summary>
    /// Converts a literal to a portable value.
    /// </summary>
    /// <param name="literal">The literal value.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    /// <exception cref="FabricDeclarationException">The literal contains the marked text of a reference.</exception>
    public static implicit operator PortableValue<T>(T literal)
        => literal is null ? null! : new(FabricValue<T>.FromLiteral(FabricDeclarationException.ThrowIfLiteralContainsReference(literal)), null);

    /// <summary>
    /// Converts a parameter to a structural reference.
    /// </summary>
    /// <param name="parameter">The environment parameter to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator PortableValue<T>(Parameter parameter)
        => parameter is null ? null! : new(FabricValue<T>.FromRef(((IFabricDeclarationReference)parameter).Reference), null);

    /// <summary>
    /// Converts an output to a reference to its source resource.
    /// </summary>
    /// <param name="output">The resource output to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator PortableValue<T>(Output<T> output)
    {
        if (output is null)
        {
            return null!;
        }
        IFabricDeclarationReference reference = output;
        return new(FabricValue<T>.FromRef(reference.Reference), reference.Source);
    }

    string IFabricDeclaredValue<T>.Describe() => _value.Ref is { } reference ? reference.Target : $"{_value.Literal}";

    /// <inheritdoc />
public override string ToString()
        => _value.Ref is { } reference ? DeclarationTextMarker.Mark($"a reference to {reference.Target}") : $"{_value.Literal}";
}
