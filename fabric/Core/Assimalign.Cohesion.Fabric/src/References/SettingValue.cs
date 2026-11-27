using System;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Carries a literal or a reference assigned to a program setting.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete setting type supports implicit conversions from literals and references.
public sealed class SettingValue : IDeclaredValue<string>
{
    private readonly FabricValue<string> _value;
    private readonly ResourceIdentity? _source;

    private SettingValue(FabricValue<string> value, bool secret, ResourceIdentity? source = null)
    {
        _value = value;
        IsSecret = secret;
        _source = source;
    }

    FabricValue<string> IDeclaredValue<string>.Value => _value;

    /// <summary>
    /// Gets whether the setting refers to an environment secret.
    /// </summary>
    public bool IsSecret { get; }

    ResourceIdentity? IDeclaredValue<string>.Source => _source;

    string IDeclaredValue<string>.Describe() => _value.Ref is { } reference ? reference.Target : $"{_value.Literal}";

    /// <summary>
    /// Converts a literal to a setting value.
    /// </summary>
    /// <param name="literal">The literal value.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    /// <exception cref="FabricDeclarationException">The literal contains the marked text of a reference.</exception>
    public static implicit operator SettingValue(string literal)
        => literal is null ? null! : new(FabricValue<string>.FromLiteral(FabricDeclarationException.ThrowIfLiteralContainsReference(literal)), false);

    /// <summary>
    /// Converts a parameter to a structural reference.
    /// </summary>
    /// <param name="parameter">The environment parameter to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator SettingValue(Parameter parameter)
        => parameter is null ? null! : new(FabricValue<string>.FromRef(((IDeclaredReference)parameter).Ref), false);

    /// <summary>
    /// Converts an output to a reference to its source resource.
    /// </summary>
    /// <param name="output">The resource output to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator SettingValue(Output<string> output)
    {
        if (output is null)
        {
            return null!;
        }
        IDeclaredReference reference = output;
        return new(FabricValue<string>.FromRef(reference.Ref), false, reference.Source);
    }

    /// <summary>
    /// Converts a secret to a setting reference.
    /// </summary>
    /// <param name="secret">The environment secret to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator SettingValue(Secret secret)
        => secret is null ? null! : new(FabricValue<string>.FromRef(secret.Ref), true);
}
