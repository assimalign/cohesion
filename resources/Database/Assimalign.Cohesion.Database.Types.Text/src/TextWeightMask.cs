using System;

namespace Assimalign.Cohesion.Database.Types.Text;

/// <summary>
/// Restricts a query operand to selected position weights.
/// </summary>
[Flags]
public enum TextWeightMask : byte
{
    /// <summary>
    /// An unrestricted operand.
    /// </summary>
    None = 0,

    /// <summary>
    /// Selects positions of weight D.
    /// </summary>
    D = 1,

    /// <summary>
    /// Selects positions of weight C.
    /// </summary>
    C = 2,

    /// <summary>
    /// Selects positions of weight B.
    /// </summary>
    B = 4,

    /// <summary>
    /// Selects positions of weight A.
    /// </summary>
    A = 8,
}
