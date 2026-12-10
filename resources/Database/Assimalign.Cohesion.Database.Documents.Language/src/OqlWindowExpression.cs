using System;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// A function evaluated over a window partition or frame.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlWindowExpression")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(OqlWindowExpression.DebugView))]
public sealed class OqlWindowExpression : OqlExpression
{
    /// <summary>
    /// Initializes an OVER expression.
    /// </summary>
    /// <param name="call">The window function call.</param>
    /// <param name="specification">The inline or copied specification; null for a direct named reference.</param>
    /// <param name="name">The direct window name; null for a parenthesized specification.</param>
    /// <param name="location">The source span.</param>
    /// <exception cref="ArgumentNullException">The call is null.</exception>
    public OqlWindowExpression(OqlCallExpression call, OqlWindowSpecification? specification = null, string? name = null, Location? location = null) : this(call, specification, name, location, null, null) { }

    /// <summary>
    /// Initializes a window call with explicit modifiers.
    /// </summary>
    /// <param name="call">The window function call.</param>
    /// <param name="specification">The inline or copied specification; null for a direct named reference.</param>
    /// <param name="name">The direct window name; null for a parenthesized specification.</param>
    /// <param name="location">The source span.</param>
    /// <param name="from">The explicit FROM FIRST or LAST modifier.</param>
    /// <param name="nulls">The explicit RESPECT or IGNORE NULLS modifier.</param>
    /// <exception cref="ArgumentNullException">The call is null.</exception>
    public OqlWindowExpression(OqlCallExpression call, OqlWindowSpecification? specification, string? name, Location? location,
        OqlWindowFrom? from, OqlWindowNulls? nulls) : base(location)
    {
        ArgumentNullException.ThrowIfNull(call);
        Call = call;
        Specification = specification;
        Name = name;
        From = from;
        Nulls = nulls;
    }

    /// <summary>
    /// Gets the function call.
    /// </summary>
    public OqlCallExpression Call { get; }
    /// <summary>
    /// Gets the parenthesized specification, or null for OVER name.
    /// </summary>
    public OqlWindowSpecification? Specification { get; }
    /// <summary>
    /// Gets the direct reference name.
    /// </summary>
    public string? Name { get; }

    /// <summary>
    /// Gets the explicit FROM FIRST or LAST modifier.
    /// </summary>
    public OqlWindowFrom? From { get; }

    /// <summary>
    /// Gets the explicit RESPECT or IGNORE NULLS modifier.
    /// </summary>
    public OqlWindowNulls? Nulls { get; }

    private sealed class DebugView
    {
        private readonly OqlWindowExpression _target;
        public DebugView(OqlWindowExpression target) { _target = target; }
        public OqlCallExpression Call => _target.Call;
        public OqlWindowSpecification? Specification => _target.Specification;
        public string? Name => _target.Name;
        public OqlWindowFrom? From => _target.From;
        public OqlWindowNulls? Nulls => _target.Nulls;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
