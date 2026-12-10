namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Identifies the token at the current position in a resource document.
/// </summary>
public enum ResourceModelTokenType
{
    None,
    StartObject,
    EndObject,
    StartArray,
    EndArray,
    PropertyName,
    String,
    Number,
    True,
    False,
    Null
}
