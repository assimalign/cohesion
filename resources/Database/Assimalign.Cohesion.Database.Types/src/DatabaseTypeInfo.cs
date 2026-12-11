using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// Describes a data type with optional length and precision constraints.
/// </summary>
public sealed class DatabaseTypeInfo
{
    /// <summary>
    /// Initializes a new <see cref="DatabaseTypeInfo"/> with the specified type and optional constraints.
    /// </summary>
    /// <param name="type">The base data type.</param>
    /// <param name="maxLength">The maximum string or binary length, or the exact vector dimension.
    /// A null vector dimension admits every supported dimension.</param>
    /// <param name="precision">The precision for decimal types.</param>
    /// <param name="scale">The scale for decimal types.</param>
    /// <exception cref="DatabaseTypeException">A declared vector dimension is outside 1 through 16,000.</exception>
    public DatabaseTypeInfo(DatabaseType type, int? maxLength = null, int? precision = null, int? scale = null)
    {
        if (type == DatabaseType.Vector && maxLength is { } dimension)
        {
            VectorComponentEncoding.ValidateDimension(dimension);
        }

        Type = type;
        MaxLength = maxLength;
        Precision = precision;
        Scale = scale;
    }

    /// <summary>
    /// Gets the base data type.
    /// </summary>
    public DatabaseType Type { get; }

    /// <summary>
    /// Gets the maximum string or binary length, or the exact vector dimension when declared.
    /// </summary>
    public int? MaxLength { get; }

    /// <summary>
    /// Gets the precision for decimal types.
    /// </summary>
    public int? Precision { get; }

    /// <summary>
    /// Gets the scale for decimal types.
    /// </summary>
    public int? Scale { get; }
}
