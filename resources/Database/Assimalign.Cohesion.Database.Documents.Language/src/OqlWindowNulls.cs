using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// An explicit RESPECT NULLS or IGNORE NULLS modifier.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlWindowNulls")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(OqlWindowNulls.DebugView))]
public sealed class OqlWindowNulls : OqlExpression
{
    /// <summary>
    /// Initializes an explicit RESPECT NULLS or IGNORE NULLS modifier.
    /// </summary>
    /// <param name="ignore">Whether to skip null and missing members.</param>
    /// <param name="location">The source span, when available.</param>
    public OqlWindowNulls(bool ignore, Location? location = null) : base(location)
    {
        Ignore = ignore;
    }

    /// <summary>
    /// Gets whether to skip NULL and MISSING members.
    /// </summary>
    public bool Ignore { get; }

    private sealed class DebugView
    {
        private readonly OqlWindowNulls _target;
        public DebugView(OqlWindowNulls target) { _target = target; }
        public bool Ignore => _target.Ignore;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
