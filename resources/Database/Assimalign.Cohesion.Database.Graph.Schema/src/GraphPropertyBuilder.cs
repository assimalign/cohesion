using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;

using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Schema.Internal;

namespace Assimalign.Cohesion.Database.Graph.Schema;

/// <summary>
/// Declares the storage type and nullability of a node or edge property.
/// </summary>
[DebuggerDisplay("GraphPropertyBuilder")]
[DebuggerTypeProxy(typeof(DebugView))]
public sealed class GraphPropertyBuilder
{
    private readonly ElementBuilder _element;
    private readonly string _name;

    internal GraphPropertyBuilder(ElementBuilder element, string name)
    {
        _element = element;
        _name = name;
    }

    internal GqlSchemaPropertyType? Type { get; private set; }
    internal bool Required { get; private set; }

    /// <summary>
    /// Uses BOOLEAN storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder BooleanType() => SetType(GqlSchemaPropertyType.Boolean);

    /// <summary>
    /// Uses INT8 storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder Int8Type() => SetType(GqlSchemaPropertyType.Int8);

    /// <summary>
    /// Uses INT16 storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder Int16Type() => SetType(GqlSchemaPropertyType.Int16);

    /// <summary>
    /// Uses INT32 storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder Int32Type() => SetType(GqlSchemaPropertyType.Int32);

    /// <summary>
    /// Uses INT64 storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder Int64Type() => SetType(GqlSchemaPropertyType.Int64);

    /// <summary>
    /// Uses FLOAT32 storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder Float32Type() => SetType(GqlSchemaPropertyType.Float32);

    /// <summary>
    /// Uses FLOAT64 storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder Float64Type() => SetType(GqlSchemaPropertyType.Float64);

    /// <summary>
    /// Uses DECIMAL storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder DecimalType() => SetType(GqlSchemaPropertyType.Decimal);

    /// <summary>
    /// Uses STRING storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder StringType() => SetType(GqlSchemaPropertyType.String);

    /// <summary>
    /// Uses POINT storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder PointType() => SetType(GqlSchemaPropertyType.Point);

    /// <summary>
    /// Uses VECTOR storage.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder VectorType() => SetType(GqlSchemaPropertyType.Vector);

    /// <summary>
    /// Requires a non-null value for this property.
    /// </summary>
    /// <returns>This property builder.</returns>
    public GraphPropertyBuilder NotNull()
    {
        if (_element.Schema is not null) { Required = true; }
        return this;
    }

    private GraphPropertyBuilder SetType(GqlSchemaPropertyType type)
    {
        if (_element.Schema is not { } schema) { return this; }
        if (Type is null) { Type = type; }
        else
        {
            schema.Error(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MultiplePropertyTypes, _name, _element.Description));
        }
        return this;
    }

    internal void Validate(List<string> errors)
    {
        if (Type is null)
        {
            errors.Add(string.Format(CultureInfo.CurrentCulture, ErrorMessages.MissingPropertyType, _name, _element.Description));
        }
    }

    private sealed class DebugView
    {
        public DebugView(GraphPropertyBuilder value) { }
    }
}
