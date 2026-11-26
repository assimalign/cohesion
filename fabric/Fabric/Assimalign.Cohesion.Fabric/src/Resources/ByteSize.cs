using System;
using System.ComponentModel;
using System.Globalization;
using System.Linq;

namespace Assimalign.Cohesion.Fabric;

/// <summary>
/// Represents a positive whole-number size in a binary unit.
/// </summary>
// Deviates from the repo interface-first rule per design decision: the authoring contract uses a concrete record for this value.
public sealed record ByteSize
{
    private ByteSize(string value)
    {
        Value = value;
    }

    /// <summary>
    /// Gets the size text supplied by the declaration.
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// Gets the size in bytes.
    /// </summary>
    /// <exception cref="OverflowException">The size is too large to represent in bytes.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public decimal Bytes => decimal.Parse(Value[..^2]) * (1L << ("KMGT".IndexOf(Value[^2]) * 10 + 10));

    /// <summary>
    /// Converts a size literal to a binary size.
    /// </summary>
    /// <param name="value">The value to check or record.</param>
    /// <returns>The converted value, or null when the input is null.</returns>
    /// <exception cref="ArgumentException">The literal does not contain a positive whole number and a supported binary unit.</exception>
    /// <exception cref="FabricDeclarationException">The literal contains the marked text of a reference.</exception>
    public static implicit operator ByteSize(string value)
    {
        if (value is null)
        {
            return null!;
        }
        var unit = value is { Length: > 2 } ? value[^2..] : "";
        var ok = unit is "Ki" or "Mi" or "Gi" or "Ti" && value[..^2].All(char.IsAsciiDigit) && value[0] != '0';
        return ok ? new(FabricDeclarationException.ThrowIfLiteralContainsReference(value)) : throw new ArgumentException(
            string.Format(CultureInfo.CurrentCulture, ErrorMessages.ByteSizeInvalid, FabricDeclarationException.ThrowIfLiteralContainsReference(value)));
    }

    /// <inheritdoc />
public override string ToString() => Value;
}
