using System;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// A window frame boundary.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlWindowBound")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(OqlWindowBound.DebugView))]
public sealed class OqlWindowBound : OqlExpression
{
    /// <summary>
    /// Initializes a window frame boundary.
    /// </summary>
    /// <param name="kind">The boundary category.</param>
    /// <param name="offset">The nonnegative ROWS offset, or zero for an offset-free category.</param>
    /// <param name="location">The source span, when available.</param>
    /// <exception cref="ArgumentOutOfRangeException">The category or offset is outside its domain.</exception>
    public OqlWindowBound(OqlWindowBoundKind kind, long offset = 0, Location? location = null) : base(location)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan((int)kind, (int)OqlWindowBoundKind.UnboundedPreceding);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((int)kind, (int)OqlWindowBoundKind.UnboundedFollowing);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if (kind is not (OqlWindowBoundKind.Preceding or OqlWindowBoundKind.Following))
        { ArgumentOutOfRangeException.ThrowIfNotEqual(offset, 0); }
        Kind = kind;
        Offset = offset;
    }

    /// <summary>
    /// Gets the boundary category.
    /// </summary>
    public OqlWindowBoundKind Kind { get; }

    /// <summary>
    /// Gets the number of rows preceding or following the current row.
    /// </summary>
    public long Offset { get; }

    /// <summary>
    /// Renders this boundary using canonical OQL tokens.
    /// </summary>
    /// <returns>The boundary in OQL syntax.</returns>
    public override string ToString() => Kind switch
    {
        OqlWindowBoundKind.UnboundedPreceding => "UNBOUNDED PRECEDING",
        OqlWindowBoundKind.UnboundedFollowing => "UNBOUNDED FOLLOWING",
        OqlWindowBoundKind.CurrentRow => "CURRENT ROW",
        OqlWindowBoundKind.Preceding => Offset.ToString(System.Globalization.CultureInfo.InvariantCulture) + " PRECEDING",
        _ => Offset.ToString(System.Globalization.CultureInfo.InvariantCulture) + " FOLLOWING",
    };

    private sealed class DebugView
    {
        private readonly OqlWindowBound _target;
        public DebugView(OqlWindowBound target) { _target = target; }
        public OqlWindowBoundKind Kind => _target.Kind;
        public long Offset => _target.Offset;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
