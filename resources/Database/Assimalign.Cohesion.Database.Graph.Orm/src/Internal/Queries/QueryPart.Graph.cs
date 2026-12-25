using System;
using System.Linq;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryPart
{
    private Func<QueryRow, EntityKey?>? _readKey;

    /// <summary>
    /// Gets the entity that this part is for.
    /// </summary>
    public EntitySource Source => Items.Rows[0].Source;

    public partial EntityKey? ReadKey(QueryRow row) => _readKey!(row);

    // One related entity fits into the row of its parent. A collection has rows of its own.
    private static partial EntitySource AddRelated(QueryPart parent, EntityLink link) => !link.IsCollection ? parent.Source.GetReference(link)
        : parent.Source.Follow(new QuerySelect(parent.Select.Statement) { Outer = parent.Select }, link, isOptional: false);

    private partial void ClosePage() => Select.ClosePage();

    private partial Func<QueryRow, (EntityMap Map, object?[] Values)?> AddValues(EntitySource source, bool isItem)
    {
        EntityMap map = source.Map;
        int[] columns = [.. Enumerable.Range(0, map.Accessor.Values.Count).Select(slot => Select.AddColumn(source.GetValue(slot).Text))];
        // A node does not tell what it is related to. Only a query that includes the related entity finds out.
        Func<QueryRow, EntityKey?>?[] references = [.. map.Slots.Skip(columns.Length).Select(slot => map.GetLink(slot.Reference!)).Select(link
            => map.Edge is not null || isItem && Includes.Exists(include => include.Link == link) ? AddKey(source.GetReference(link)) : null)];
        if (isItem && Parent is not null)
        {
            _readKey = AddKey(Link!.IsOnSource ? source : Parent.Source);
        }

        return row =>
        {
            object?[] values = new object?[map.Slots.Count];
            for (int i = 0; i < columns.Length; i++)
            {
                values[i] = row.Read(columns[i], map.Slots[i].Mapping.Stored, map.Slots[i]);
            }

            for (int i = 0; i < references.Length; i++)
            {
                values[columns.Length + i] = references[i] is { } read ? read(row)?.Reference : EntityEntry.Unknown;
            }

            return (map, values);
        };
    }

    private Func<QueryRow, EntityKey?> AddKey(EntitySource source)
    {
        (int Column, EntitySlot Slot)[] parts = [.. source.Map.Key.Select(slot => (Select.AddColumn(source.GetValue(slot).Text), source.Map.Slots[slot]))];
        int[] all = [.. Enumerable.Range(0, parts.Length)];
        return row => EntityKey.Create([.. parts.Select(part => row.Read(part.Column, part.Slot.Mapping.Stored, part.Slot))], all);
    }
}
