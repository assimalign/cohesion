using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntityLink
{
    /// <summary>
    /// Gets where the document that declares a many-to-many relationship has the ids of the other ones.
    /// </summary>
    public string Field { get; private set; } = "";

    /// <summary>
    /// Gets the index of the value in this field, or -1 when the source has no property for it.
    /// </summary>
    public int FieldSlot { get; private set; } = -1;

    /// <summary>
    /// Gets whether the related document has the same id as this one, because its reference is its key.
    /// </summary>
    public bool IsById => !IsOnSource && !IsPair && Target.Key is [var key] && key == TargetSlots[0];

    public void SetField(string field)
    {
        Field = field;
        FieldSlot = Source.Slots.Index().FirstOrDefault(slot => slot.Item.Reference == Navigation, (-1, null!)).Index;
    }
}
