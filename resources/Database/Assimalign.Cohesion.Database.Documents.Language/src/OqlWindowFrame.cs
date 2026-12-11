using System;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// An explicit ROWS, RANGE or GROUPS frame.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlWindowFrame")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(OqlWindowFrame.DebugView))]
public sealed class OqlWindowFrame : OqlExpression
{
    /// <summary>
    /// Initializes an explicit ROWS, RANGE or GROUPS frame.
    /// </summary>
    /// <param name="unit">The type of frame.</param>
    /// <param name="start">The inclusive starting bound.</param>
    /// <param name="end">The inclusive ending bound.</param>
    /// <param name="between">Whether both bounds were written using BETWEEN.</param>
    /// <param name="location">The source span, when available.</param>
    /// <exception cref="ArgumentNullException">A boundary is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The unit is unknown.</exception>
    /// <exception cref="ArgumentException">The boundaries are incompatible with the unit or frame syntax.</exception>
    public OqlWindowFrame(OqlWindowFrameUnit unit, OqlWindowBound start, OqlWindowBound end, bool between = true, Location? location = null)
        : this(unit, start, end, between, location, null) { }

    /// <summary>
    /// Initializes an explicit frame with optional member exclusion.
    /// </summary>
    /// <param name="unit">The type of frame.</param>
    /// <param name="start">The inclusive starting bound.</param>
    /// <param name="end">The inclusive ending bound.</param>
    /// <param name="between">Whether both bounds were written using BETWEEN.</param>
    /// <param name="location">The source span, when available.</param>
    /// <param name="exclusion">The written exclusion, or null when omitted.</param>
    /// <exception cref="ArgumentNullException">A boundary is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The unit or exclusion is unknown.</exception>
    /// <exception cref="ArgumentException">The boundaries are incompatible with the unit or frame syntax.</exception>
    public OqlWindowFrame(OqlWindowFrameUnit unit, OqlWindowBound start, OqlWindowBound end, bool between, Location? location,
        OqlWindowExclusion? exclusion) : base(location)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        ArgumentOutOfRangeException.ThrowIfLessThan((int)unit, (int)OqlWindowFrameUnit.Rows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan((int)unit, (int)OqlWindowFrameUnit.Groups);
        if (exclusion.HasValue)
        {
            ArgumentOutOfRangeException.ThrowIfLessThan((int)exclusion.Value, (int)OqlWindowExclusion.NoOthers, nameof(exclusion));
            ArgumentOutOfRangeException.ThrowIfGreaterThan((int)exclusion.Value, (int)OqlWindowExclusion.Ties, nameof(exclusion));
        }
        if (!IsValid(start, end) || !between && end.Kind != OqlWindowBoundKind.CurrentRow)
        { throw new ArgumentException(ErrorMessages.WindowBoundsInvalid); }
        if (unit != OqlWindowFrameUnit.Range && (!start.IsIntegerOffset || !end.IsIntegerOffset))
        { throw new ArgumentException(ErrorMessages.WindowIntegerOffsetRequired); }
        Exclusion = exclusion;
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
    /// Gets the explicit exclusion, or null when the clause was omitted.
    /// </summary>
    public OqlWindowExclusion? Exclusion { get; }

    /// <summary>
    /// Gets whether either boundary specifies a literal offset, including zero.
    /// </summary>
    public bool HasOffset => Start.Kind is OqlWindowBoundKind.Preceding or OqlWindowBoundKind.Following ||
        End.Kind is OqlWindowBoundKind.Preceding or OqlWindowBoundKind.Following;

    /// <summary>
    /// Renders the frame, preserving the short or BETWEEN form.
    /// </summary>
    /// <returns>The frame in OQL syntax.</returns>
    public override string ToString()
    {
        string unit = Unit switch
        {
            OqlWindowFrameUnit.Rows => "ROWS ",
            OqlWindowFrameUnit.Range => "RANGE ",
            _ => "GROUPS ",
        };
        string extent = Between ? "BETWEEN " + Start + " AND " + End : Start.ToString();
        string exclusion = Exclusion switch
        {
            OqlWindowExclusion.CurrentRow => " EXCLUDE CURRENT ROW",
            OqlWindowExclusion.Group => " EXCLUDE GROUP",
            OqlWindowExclusion.Ties => " EXCLUDE TIES",
            OqlWindowExclusion.NoOthers => " EXCLUDE NO OTHERS",
            _ => string.Empty,
        };
        return unit + extent + exclusion;
    }

    private sealed class DebugView
    {
        private readonly OqlWindowFrame _target;
        public DebugView(OqlWindowFrame target) { _target = target; }
        public OqlWindowFrameUnit Unit => _target.Unit;
        public OqlWindowBound Start => _target.Start;
        public OqlWindowBound End => _target.End;
        public bool Between => _target.Between;
        public OqlWindowExclusion? Exclusion => _target.Exclusion;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
