using System;
using System.Collections.Generic;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class EntitySource
{
    private readonly Func<string> _getId;
    private readonly Func<string, string> _getField;

    /// <summary>
    /// Initializes the access to a document.
    /// </summary>
    /// <param name="select">The <c>SELECT</c> that has it.</param>
    /// <param name="map">Its class.</param>
    /// <param name="getId">Gets the text for its id.</param>
    /// <param name="getField">Gets the text for one of its fields, or for the whole document when the access to the field is empty.</param>
    /// <param name="isOptional">Whether there can be no document.</param>
    public EntitySource(QuerySelect select, EntityMap map, Func<string> getId, Func<string, string> getField, bool isOptional = false)
    {
        Select = select;
        Map = map;
        IsOptional = isOptional;
        _getId = getId;
        _getField = getField;
    }

    public string Id => _getId();

    public string Document => _getField("");

    public partial IReadOnlyList<ValueNode> Key => [new ValueNode(_getId, ValueMapping.Text) { CanBeNull = IsOptional }];

    public partial string Presence => Document;

    public static partial EntitySource Create(QuerySelect select, EntityMap map)
    {
        string name = select.AddSource(QueryStatement.Quote(map.Place));
        return Filter(select, map, name, $"META({name}).id");
    }

    /// <summary>
    /// Adds the documents that a list or an array has the ids of.
    /// </summary>
    /// <param name="select">The <c>SELECT</c> to add them to.</param>
    /// <param name="map">Their class.</param>
    /// <param name="id">The text for an id.</param>
    /// <returns>The documents that are there.</returns>
    public static EntitySource Join(QuerySelect select, EntityMap map, string id)
        => Filter(select, map, select.AddSource(QueryStatement.Quote(map.Place), "JOIN", name => $"META({name}).id = {id}"), id);

    /// <summary>
    /// Starts a query with everything that a relationship leads to.
    /// </summary>
    /// <param name="select">The query without any source.</param>
    /// <param name="link">The relationship.</param>
    /// <returns>The related entities, and for each of them the one that has the relationship.</returns>
    public static (EntitySource Items, EntitySource Owner) Create(QuerySelect select, EntityLink link)
    {
        if (!link.IsPair)
        {
            EntitySource items = Create(select, link.Target);
            return (items, items.GetReference(link.Inverse));
        }

        EntitySource declaring = Create(select, link.IsDeclared ? link.Source : link.Target);
        string id = select.AddSource(declaring._getField(EntitySlot.GetAccess(link.Field)), "UNNEST");
        return link.IsDeclared ? (Join(select, link.Target, id), declaring) : (declaring, Follow(select, link.Source, () => id, isKnown: true));
    }

    public string GetIds(EntityLink link) => _getField(EntitySlot.GetAccess(link.Field));

    public partial ValueNode GetValue(int slot)
    {
        EntitySlot value = Map.Slots[slot];
        bool isKey = Map.Key is [var key] && key == slot;
        return isKey && value.Mapping.Stored is { IsText: true } or { Key: not null } ? new ValueNode(_getId, value.Mapping) { CanBeNull = IsOptional }
            : new ValueNode(() => _getField(value.Access), value.Mapping)
            {
                CanBeNull = IsOptional || !value.IsRequired,
                IsField = !IsOptional,
                WriteId = isKey ? _getId : null
            };
    }

    public partial EntitySource GetReference(EntityLink link)
    {
        if (!References.TryGetValue(link, out EntitySource? reference))
        {
            reference = link.IsOnSource ? Follow(Select, link.Target, () => GetValue(link.SourceSlots[0]).Text, isKnown: true)
                : Follow(Select, link.Target, link.IsById ? _getId : () => FindId(link), isKnown: false);
            References.Add(link, reference);
        }

        return reference;
    }

    public partial EntitySource Import(QuerySelect select)
        => new(select, Map, () => select.Import(Id), access => select.Import(_getField(access)), IsOptional);

    private static EntitySource Filter(QuerySelect select, EntityMap map, string name, string id)
    {
        if (map.GetKind(select.Statement, name) is { } condition)
        {
            select.Conditions.Add(condition);
        }

        return new EntitySource(select, map, () => id, access => name + access);
    }

    /// <summary>
    /// Follows an id to its document.
    /// </summary>
    /// <param name="select">The <c>SELECT</c> with the id.</param>
    /// <param name="map">The class of the document.</param>
    /// <param name="getId">Gets the text for the id.</param>
    /// <param name="isKnown">Whether the id counts also when the document is gone.</param>
    /// <returns>The document. It is joined when something else than the id is used.</returns>
    private static EntitySource Follow(QuerySelect select, EntityMap map, Func<string> getId, bool isKnown)
    {
        string? name = null;
        string? condition = null;
        return new EntitySource(select, map, isKnown ? getId : () => Read(document => $"META({document}).id"),
            access => Read(document => document + access), isOptional: true);

        string Read(Func<string, string> getText)
        {
            if (name is null)
            {
                // It can join another document first.
                string id = getId();
                name = select.AddSource(QueryStatement.Quote(map.Place), "LEFT JOIN", document => $"META({document}).id = {id}");
                condition = map.GetKind(select.Statement, name);
            }

            return condition is null ? getText(name) : $"CASE WHEN {condition} THEN {getText(name)} END";
        }
    }

    // Finds the document that has a reference to this one.
    private string FindId(EntityLink link)
    {
        QuerySelect groups = new(Select.Statement);
        (EntitySource items, EntitySource owner) = Create(groups, link);
        groups.AddColumn(owner.Id);
        groups.Groups.Add(owner.Id);
        return Select.AddGroups(groups, [Id], groups.AddColumn($"MAX({items.Id})"));
    }
}
