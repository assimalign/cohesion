using System.Diagnostics;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// One step into the value of any expression: a member, an array element or an array slice.
/// </summary>
/// <remarks>
/// Fixed steps that follow a name stay in one <see cref="OqlPathExpression"/>. This node holds every other
/// step, such as <c>(SELECT RAW 1 FROM c)[0]</c>, <c>LOWER(c.a).b</c>, <c>c.a[$i]</c> and <c>c.a[1:3]</c>.
/// </remarks>
[DebuggerDisplay("OqlNavigationExpression")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class OqlNavigationExpression : OqlExpression
{
    /// <summary>
    /// Initializes a step to a member of an object.
    /// </summary>
    /// <param name="operand">The expression whose value holds the member.</param>
    /// <param name="member">The case-sensitive member name.</param>
    /// <param name="location">The source span.</param>
    public OqlNavigationExpression(OqlExpression operand, string member, Location? location = null) : base(location)
    {
        Operand = operand;
        Member = member;
    }

    /// <summary>
    /// Initializes a step to an element of an array.
    /// </summary>
    /// <param name="operand">The expression whose value is the array.</param>
    /// <param name="index">The zero-based position. A negative position counts from the end.</param>
    /// <param name="location">The source span.</param>
    public OqlNavigationExpression(OqlExpression operand, OqlExpression index, Location? location = null) : base(location)
    {
        Operand = operand;
        Index = index;
    }

    /// <summary>
    /// Initializes a step to a run of elements of an array.
    /// </summary>
    /// <param name="operand">The expression whose value is the array.</param>
    /// <param name="bounds">
    /// The first position, or null for the first element, and the position after the last element, or null for
    /// the end of the array.
    /// </param>
    /// <param name="location">The source span.</param>
    public OqlNavigationExpression(OqlExpression operand, (OqlExpression? Start, OqlExpression? End) bounds, Location? location = null) : base(location)
    {
        Operand = operand;
        (Start, End) = bounds;
        IsSlice = true;
    }

    /// <summary>
    /// Gets the expression whose value the step reads.
    /// </summary>
    public OqlExpression Operand { get; }

    /// <summary>
    /// Gets the member name, or null for an element or a slice.
    /// </summary>
    public string? Member { get; }

    /// <summary>
    /// Gets the position of an element, or null for a member or a slice.
    /// </summary>
    public OqlExpression? Index { get; }

    /// <summary>
    /// Gets whether the step is a slice.
    /// </summary>
    public bool IsSlice { get; }

    /// <summary>
    /// Gets the first position of a slice, or null when the slice starts at the first element.
    /// </summary>
    public OqlExpression? Start { get; }

    /// <summary>
    /// Gets the position after the last element of a slice, or null when the slice ends with the array.
    /// </summary>
    public OqlExpression? End { get; }

    private sealed class DebugView
    {
        private readonly OqlNavigationExpression _target;

        public DebugView(OqlNavigationExpression value)
        {
            _target = value;
        }

        public OqlExpression Operand => _target.Operand;
        public string? Member => _target.Member;
        public OqlExpression? Index => _target.Index;
        public bool IsSlice => _target.IsSlice;
        public OqlExpression? Start => _target.Start;
        public OqlExpression? End => _target.End;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
