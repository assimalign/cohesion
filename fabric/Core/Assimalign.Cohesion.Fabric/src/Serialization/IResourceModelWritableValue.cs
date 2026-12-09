namespace Assimalign.Cohesion.Fabric.Serialization;

/// <summary>
/// Writes a structured value for a property change or resource action.
/// </summary>
public interface IResourceModelWritableValue
{
    /// <summary>
    /// Writes one value, including the start and end of an object or array.
    /// </summary>
    /// <param name="writer">The writer for the value.</param>
    void Write(ResourceModelWriter writer);
}
