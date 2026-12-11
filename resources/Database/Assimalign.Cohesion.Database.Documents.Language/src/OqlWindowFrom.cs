using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Documents.Language;

/// <summary>
/// An explicit FROM FIRST or FROM LAST modifier.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("OqlWindowFrom")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(OqlWindowFrom.DebugView))]
public sealed class OqlWindowFrom : OqlExpression
{
    /// <summary>
    /// Initializes an explicit FROM FIRST or FROM LAST modifier.
    /// </summary>
    /// <param name="last">Whether to count backward from the last member.</param>
    /// <param name="location">The source span, when available.</param>
    public OqlWindowFrom(bool last, Location? location = null) : base(location)
    {
        Last = last;
    }

    /// <summary>
    /// Gets whether to count backward from the last member.
    /// </summary>
    public bool Last { get; }

    private sealed class DebugView
    {
        private readonly OqlWindowFrom _target;
        public DebugView(OqlWindowFrom target) { _target = target; }
        public bool Last => _target.Last;
        public string? Text => _target.Text;
        public Location? Location => _target.Location;
    }
}
