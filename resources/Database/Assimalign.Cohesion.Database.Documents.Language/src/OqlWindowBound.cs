using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// A window frame boundary.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlWindowBound")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(OqlWindowBound.DebugView))]
public sealed class OqlWindowBound : OqlExpression
{
    private readonly long _integerOffset;

    /// <summary>
    /// Initializes a window frame boundary.
    /// </summary>
    /// <param name="kind">The boundary category.</param>
    /// <param name="offset">The nonnegative offset, or zero for an offset-free category.</param>
    /// <param name="location">The source span, when available.</param>
    /// <exception cref="ArgumentOutOfRangeException">The category or offset is outside its domain.</exception>
    public OqlWindowBound(OqlWindowBoundKind kind, long offset = 0, Location? location = null) : this(kind, (decimal)offset, location) { }

    /// <summary>
    /// Initializes a window boundary with an exact numeric offset.
    /// </summary>
    /// <param name="kind">The boundary category.</param>
    /// <param name="offset">The nonnegative distance, or zero for an offset-free category.</param>
    /// <param name="location">The source span, when available.</param>
    /// <exception cref="ArgumentOutOfRangeException">The category or offset is outside its domain.</exception>
    public OqlWindowBound(OqlWindowBoundKind kind, decimal offset, Location? location = null) : base(location)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan((int)kind, (int)OqlWindowBoundKind.UnboundedPreceding);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((int)kind, (int)OqlWindowBoundKind.UnboundedFollowing);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (kind is not (OqlWindowBoundKind.Preceding or OqlWindowBoundKind.Following))
        { ArgumentOutOfRangeException.ThrowIfNotEqual(offset, 0); }
        Kind = kind;
        RangeOffset = offset;
        _integerOffset = offset <= long.MaxValue && decimal.Truncate(offset) == offset ? (long)offset : -1;
    }

    /// <summary>
    /// Gets the boundary category.
    /// </summary>
    public OqlWindowBoundKind Kind { get; }

    /// <summary>
    /// Gets the offset as an integer, as required for ROWS and GROUPS.
    /// </summary>
    /// <exception cref="InvalidOperationException">The distance cannot be represented as an Int64.</exception>
    public long Offset => IsIntegerOffset ? _integerOffset : throw new InvalidOperationException(ErrorMessages.WindowIntegerOffsetRequired);

    /// <summary>
    /// Gets the exact numeric distance, including fractional RANGE offsets.
    /// </summary>
    public decimal RangeOffset { get; }

    internal bool IsIntegerOffset => _integerOffset >= 0;

    /// <summary>
    /// Renders this boundary using canonical OQL tokens.
    /// </summary>
    /// <returns>The boundary in OQL syntax.</returns>
    public override string ToString() => Kind switch
    {
        OqlWindowBoundKind.UnboundedPreceding => "UNBOUNDED PRECEDING",
        OqlWindowBoundKind.UnboundedFollowing => "UNBOUNDED FOLLOWING",
        OqlWindowBoundKind.CurrentRow => "CURRENT ROW",
        OqlWindowBoundKind.Preceding => RangeOffset.ToString("G29", CultureInfo.InvariantCulture) + " PRECEDING",
        _ => RangeOffset.ToString("G29", CultureInfo.InvariantCulture) + " FOLLOWING",
    };

    private sealed class DebugView
    {
        private readonly OqlWindowBound _target;
        public DebugView(OqlWindowBound target) { _target = target; }
        public OqlWindowBoundKind Kind => _target.Kind;
        public decimal RangeOffset => _target.RangeOffset;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
