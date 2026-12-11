using System;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// An explicit ROWS or offset-free RANGE frame.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlWindowFrame")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(OqlWindowFrame.DebugView))]
public sealed class OqlWindowFrame : OqlExpression
{
    /// <summary>
    /// Initializes an explicit ROWS or offset-free RANGE frame.
    /// </summary>
    /// <param name="unit">The type of frame.</param>
    /// <param name="start">The inclusive starting bound.</param>
    /// <param name="end">The inclusive ending bound.</param>
    /// <param name="between">Whether both bounds were written using BETWEEN.</param>
    /// <param name="location">The source span, when available.</param>
    /// <exception cref="ArgumentNullException">A boundary is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The unit is unknown.</exception>
    /// <exception cref="ArgumentException">The boundaries are incompatible with the unit or frame syntax.</exception>
    public OqlWindowFrame(OqlWindowFrameUnit unit, OqlWindowBound start, OqlWindowBound end, bool between = true, Location? location = null) : base(location)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        ArgumentOutOfRangeException.ThrowIfLessThan((int)unit, (int)OqlWindowFrameUnit.Rows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((int)unit, (int)OqlWindowFrameUnit.Range);
        if (!IsValid(start, end) || !between && end.Kind != OqlWindowBoundKind.CurrentRow)
        { throw new ArgumentException(ErrorMessages.WindowBoundsInvalid); }
        if (unit == OqlWindowFrameUnit.Range &&
            (start.Kind is OqlWindowBoundKind.Preceding or OqlWindowBoundKind.Following ||
             end.Kind is OqlWindowBoundKind.Preceding or OqlWindowBoundKind.Following))
        { throw new ArgumentException(ErrorMessages.WindowRangeOffset); }
        Unit = unit;
        Start = start;
        End = end;
        Between = between;
    }

    internal static bool IsValid(OqlWindowBound start, OqlWindowBound end) =>
        start.Kind != OqlWindowBoundKind.UnboundedFollowing && end.Kind != OqlWindowBoundKind.UnboundedPreceding && start.Kind <= end.Kind;

    /// <summary>
    /// Gets the frame unit.
    /// </summary>
    public OqlWindowFrameUnit Unit { get; }

    /// <summary>
    /// Gets the inclusive starting bound.
    /// </summary>
    public OqlWindowBound Start { get; }

    /// <summary>
    /// Gets the inclusive ending bound, including the implicit CURRENT ROW in short form.
    /// </summary>
    public OqlWindowBound End { get; }

    /// <summary>
    /// Gets whether the frame uses BETWEEN and AND.
    /// </summary>
    public bool Between { get; }

    /// <summary>
    /// Renders the frame, preserving the short or BETWEEN form.
    /// </summary>
    /// <returns>The frame in OQL syntax.</returns>
    public override string ToString() => (Unit == OqlWindowFrameUnit.Rows ? "ROWS " : "RANGE ") +
        (Between ? "BETWEEN " + Start + " AND " + End : Start.ToString());

    private sealed class DebugView
    {
        private readonly OqlWindowFrame _target;
        public DebugView(OqlWindowFrame target) { _target = target; }
        public OqlWindowFrameUnit Unit => _target.Unit;
        public OqlWindowBound Start => _target.Start;
        public OqlWindowBound End => _target.End;
        public bool Between => _target.Between;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
