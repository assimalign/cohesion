using System;
using System.ComponentModel;

using Assimalign.Cohesion.Fabric.ResourceModel;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Carries a literal or a reference assigned to a program setting.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the concrete setting type supports implicit conversions from literals and references.
public sealed class SettingValue
{
    private SettingValue(FabricValue<string> value, bool secret, ResourceIdentity? source = null)
    {
        Value = value;
        IsSecret = secret;
        Source = source;
    }

    /// <summary>
    /// Gets the underlying literal or structural reference.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public FabricValue<string> Value { get; }

    /// <summary>
    /// Gets whether the setting refers to an environment secret.
    /// </summary>
    public bool IsSecret { get; }

    /// <summary>
    /// Gets the originating resource identity for an output reference.
    /// </summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ResourceIdentity? Source { get; }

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
        => parameter is null ? null! : new(FabricValue<string>.FromRef(parameter.Ref), false);

    /// <summary>
    /// Converts an output to a reference to its source resource.
    /// </summary>
    /// <param name="output">The resource output to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator SettingValue(Output<string> output)
        => output is null ? null! : new(FabricValue<string>.FromRef(output.Ref), false, output.Source);

    /// <summary>
    /// Converts a secret to a setting reference.
    /// </summary>
    /// <param name="secret">The environment secret to reference.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    public static implicit operator SettingValue(Secret secret)
        => secret is null ? null! : new(FabricValue<string>.FromRef(secret.Ref), true);
}
