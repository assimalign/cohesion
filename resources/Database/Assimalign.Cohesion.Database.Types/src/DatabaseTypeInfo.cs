using System.Diagnostics;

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
    /// <param name="elementType">The scalar descriptor required for an array and absent otherwise.</param>
    /// <exception cref="DatabaseTypeException">
    /// A declared vector dimension is outside 1 through 16,000, the element descriptor is invalid,
    /// or a spatial descriptor has a scalar modifier.
    /// </exception>
    public DatabaseTypeInfo(DatabaseType type, int? maxLength = null, int? precision = null, int? scale = null,
        DatabaseTypeInfo? elementType = null)
    {
        if (type is DatabaseType.Geometry or DatabaseType.Geography &&
            (maxLength.HasValue || precision.HasValue || scale.HasValue))
        {
            throw new DatabaseTypeException(ErrorMessages.SpatialModifiers);
        }

        if (type == DatabaseType.Vector && maxLength is { } dimension)
        {
            VectorComponentEncoding.ValidateDimension(dimension);
        }

        if ((type == DatabaseType.Array) != (elementType is not null) ||
            elementType is { Type: < DatabaseType.Boolean or > DatabaseType.Character })
        {
            throw new DatabaseTypeException(ErrorMessages.ArrayElementInvalid);
        }

        Type = type;
        // Keep scalar descriptors compact even with the additional reference.
        maxLength ??= elementType?.MaxLength;
        precision ??= elementType?.Precision;
        scale ??= elementType?.Scale;
        ElementType = elementType is not null && (maxLength != elementType.MaxLength ||
            precision != elementType.Precision || scale != elementType.Scale)
            ? new DatabaseTypeInfo(elementType.Type, maxLength, precision, scale)
            : elementType;
        _length = maxLength.GetValueOrDefault();
        _precision = precision.GetValueOrDefault();
        _scale = scale.GetValueOrDefault();
        _hasLength = maxLength.HasValue;
        _hasPrecision = precision.HasValue;
        _hasScale = scale.HasValue;
    }

    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly int _length, _precision, _scale;
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    private readonly bool _hasLength, _hasPrecision, _hasScale;

    /// <summary>
    /// Gets the element descriptor for an array, or null for a scalar.
    /// </summary>
    public DatabaseTypeInfo? ElementType { get; }

    /// <summary>
    /// Gets the base data type.
    /// </summary>
    public DatabaseType Type { get; }

    /// <summary>
    /// Gets the maximum string or binary length, or the exact vector dimension when declared.
    /// </summary>
    public int? MaxLength => _hasLength ? _length : null;

    /// <summary>
    /// Gets the precision for decimal types.
    /// </summary>
    public int? Precision => _hasPrecision ? _precision : null;

    /// <summary>
    /// Gets the scale for decimal types.
    /// </summary>
    public int? Scale => _hasScale ? _scale : null;
}
