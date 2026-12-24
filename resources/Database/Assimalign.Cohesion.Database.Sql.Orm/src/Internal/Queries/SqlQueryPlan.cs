using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm.Internal;

namespace Assimalign.Cohesion.Database.Sql.Orm.Internal;

/// <summary>
/// Is one statement for a query and everything it includes.
/// </summary>
/// <remarks>
/// The rows of the query and of each <c>Include</c> are parts of one <c>UNION ALL</c>. Every row has the number of its part
/// and its position there, and columns for all parts. A join instead would repeat each entity for every row of its
/// relationships.
/// </remarks>
internal sealed class SqlQueryPlan
{
    public SqlQueryPlan(EntityMap map, IReadOnlyList<QueryStep> steps)
    {
        Add(new SqlQueryPart(Statement, map, steps));
        if (Parts.Count == 1)
        {
            Text = Parts[0].Select.ToText(isNamed: false);
            return;
        }

        StringBuilder text = new("WITH ");
        text.AppendJoin(", ", Parts.Select((part, i) => $"n{i} AS ({part.Select.ToText()})"));

        // The first branch has no rows. It gives each column its type, because a null in the others has none.
        text.Append(" SELECT 0, n0.c").Append(Parts[0].Position);
        AppendColumns((part, column) => $"n{part}.c{column}");
        text.Append(" FROM ").AppendJoin(", ", Parts.Select((_, i) => $"(SELECT * FROM n{i} LIMIT 0) AS n{i}"));
        int offset = 2;
        for (int i = 0; i < Parts.Count; i++)
        {
            text.Append($" UNION ALL SELECT {i + 1}, n{i}.c{Parts[i].Position}");
            int own = i;
            AppendColumns((part, column) => part == own ? $"n{part}.c{column}" : "NULL");
            text.Append($" FROM n{i}");
            Parts[i].Offset = offset;
            offset += Parts[i].Position;
        }

        Text = text.ToString();

        void AppendColumns(Func<int, int, string> getText)
        {
            for (int part = 0; part < Parts.Count; part++)
            {
                for (int column = 0; column < Parts[part].Position; column++)
                {
                    text.Append(", ").Append(getText(part, column));
                }
            }
        }
    }

    public SqlStatement Statement { get; } = new();

    /// <summary>
    /// Gets the parts, each after the one with its parents.
    /// </summary>
    public List<SqlQueryPart> Parts { get; } = [];

    public string Text { get; }

    /// <summary>
    /// Creates the results from the rows of the statement.
    /// </summary>
    /// <typeparam name="T">The type of a result.</typeparam>
    /// <param name="rows">The rows.</param>
    /// <param name="work">The entities of the context.</param>
    /// <returns>The results in their order.</returns>
    public List<T> Read<T>(IReadOnlyList<SqlRow> rows, UnitOfWork work)
    {
        if (Parts.Count == 1)
        {
            return [.. rows.Select(row => (T)Parts[0].Read(row, work)!)];
        }

        List<T> results = [];
        ILookup<long, SqlRow> parts = rows.ToLookup(row => (long)row[0]!);
        for (int i = 0; i < Parts.Count; i++)
        {
            SqlQueryPart part = Parts[i];
            Dictionary<EntityKey, List<object>> groups = [];
            foreach (SqlRow row in parts[i + 1].OrderBy(row => (long)row[1]!))
            {
                object? result = part.Read(row, work);
                if (part.Link is null)
                {
                    results.Add((T)result!);
                    continue;
                }

                EntityKey key = part.ReadKey(row);
                if (!groups.TryGetValue(key, out List<object>? group))
                {
                    groups.Add(key, group = []);
                }

                group.Add(result!);
            }

            if (part.Link is { } link)
            {
                Relate(link, part.Parent!, groups, work);
            }
        }

        return results;
    }

    private static void Relate(EntityLink link, SqlQueryPart parents, Dictionary<EntityKey, List<object>> groups, UnitOfWork work)
    {
        foreach ((EntityEntry parent, object?[] row) in parents.Loaded)
        {
            List<object> related = EntityKey.Create(row, link.SourceSlots) is { } key ? groups.GetValueOrDefault(key, []) : [];
            if (!link.IsCollection && related.Count > 1)
            {
                throw new InvalidOperationException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.RelatedRowRepeated,
                    link, related.Count, link.Target.Table.Name));
            }

            work.Relate(parent, link.Navigation, related);
            if (!link.Navigation.Inverse.IsCollection)
            {
                object[] parentOnly = [parent.Entity];
                foreach (object item in related)
                {
                    work.Relate(work.Entries[item], link.Navigation.Inverse, parentOnly);
                }
            }
        }
    }

    private void Add(SqlQueryPart part)
    {
        int index = Parts.Count;
        Parts.Add(part);

        // As in other mappers, a relationship is only loaded when the query returns the entity that has it.
        bool includes = part.Includes.Count > 0 && part.Columns.Count > 0;
        if (includes || part.Link is not null)
        {
            part.Number();
        }

        foreach (QueryStep.Include include in includes ? part.Includes : [])
        {
            Add(new SqlQueryPart(part, $"n{index}", include));
        }
    }
}
