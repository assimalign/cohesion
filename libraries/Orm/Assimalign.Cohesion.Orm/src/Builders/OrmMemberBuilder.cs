using System;
using System.Diagnostics;

namespace Assimalign.Cohesion.Orm;

/// <summary>
/// Names one stored value.
/// </summary>
[DebuggerDisplay("OrmMemberBuilder")]
[DebuggerTypeProxy(typeof(OrmMemberBuilder.DebugView))]
public sealed class OrmMemberBuilder
{
    private readonly OrmModelBuilder _model;
    private readonly IOrmEntityMember _value;

    internal OrmMemberBuilder(OrmModelBuilder model, IOrmEntityMember value)
    {
        _model = model;
        _value = value;
    }

    /// <summary>
    /// Sets the column, property or field name for the value. In a document this is the whole path,
    /// such as <c>info.first</c> for a field inside <c>info</c>.
    /// </summary>
    /// <param name="name">The name to use in the database.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="name"/> is null.</exception>
    /// <exception cref="ArgumentException">The name is empty or white space.</exception>
    /// <exception cref="InvalidOperationException">The model is already built.</exception>
    public OrmMemberBuilder HasName(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        _model.SetName(_value, name);
        return this;
    }

    private sealed class DebugView
    {
        public DebugView(OrmMemberBuilder builder)
        {
            _ = builder;
        }
    }
}
