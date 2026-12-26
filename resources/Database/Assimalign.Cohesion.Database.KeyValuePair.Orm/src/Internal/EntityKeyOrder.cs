using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Internal;

/// <summary>
/// Sorts the entities under one parent by their keys. The database sorts the keys as texts, where 10 comes before 9.
/// </summary>
internal sealed class EntityKeyOrder : IComparer<EntityKey>
{
    public static EntityKeyOrder Instance { get; } = new();

    public int Compare(EntityKey x, EntityKey y)
    {
        int order = 0;
        for (int i = 0; i < x.Parts.Length && order == 0; i++)
        {
            order = Compare(x.Parts[i], y.Parts[i]);
        }

        return order;
    }

    private static int Compare(object left, object right) => left switch
    {
        // Both have the same parent.
        _ when left.Equals(right) => 0,
        string text => string.CompareOrdinal(text, (string)right),
        byte[] bytes => bytes.AsSpan().SequenceCompareTo((byte[])right),
        _ => Comparer<object>.Default.Compare(left, right)
    };
}
