using System;
using System.Linq;
using System.Text.Json;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryPart
{
    /// <summary>
    /// Takes the page of each parent. The rows do not change after it.
    /// </summary>
    public void Complete()
    {
        if (Select.Keys.Count > 0 && Select.HasPage)
        {
            Nest(keepsColumns: true);
        }
    }

    public partial EntityKey? ReadKey(QueryRow row) => row[0].ValueKind != JsonValueKind.String ? null
        : (Link!.IsOnSource ? Link.Target : Link.Source).Id.Read(row[0].GetString()!);

    private static partial EntitySource AddRelated(QueryPart parent, EntityLink link)
    {
        parent.Complete();
        QuerySelect select = new(parent.Select.Statement);
        EntitySource owner = parent.Items.Rows[0].Source;
        if (link is { IsPair: true, IsDeclared: true })
        {
            // An entity comes several times when it is related to several others itself.
            string columns = $"{(parent.Link is { IsPair: true } ? "DISTINCT " : "")}{owner.Id} AS c0, {owner.GetIds(link)} AS c1";
            string name = select.AddSource($"({parent.Select.ToText(columns, isOrdered: false)})");
            return Join($"{name}.c0", select.AddSource($"{name}.c1", "UNNEST"));
        }

        if (link.IsOnSource || link.IsById)
        {
            string id = select.AddSource(parent.Select.GetDistinctList(link.IsOnSource ? owner.GetValue(link.SourceSlots[0]).Text : owner.Id));
            return Join(id, id);
        }

        (EntitySource items, EntitySource source) = EntitySource.Create(select, link);
        SetKey(source.Id);
        if (parent.Select.GetList(owner.Id) is { } list)
        {
            select.Restrict(source.Id, list);
        }

        return items;

        EntitySource Join(string key, string id)
        {
            SetKey(key);
            return EntitySource.Join(select, link.Target, id);
        }

        void SetKey(string key)
        {
            select.Keys = [key];
            select.AddColumn(key);
        }
    }

    private partial Func<QueryRow, (EntityMap Map, object?[] Values)?> AddValues(EntitySource source, bool isItem)
    {
        int id = Select.AddColumn(source.Id);
        int document = Select.AddColumn(source.Document);
        return row => source.Map.FindClass(row[document]) is { } map ? (map, map.Read(row[id].GetString()!, row[document])) : null;
    }
}
