using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

using Assimalign.Cohesion.Database.Sql.Client;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

/// <remarks>
/// Every row has the number of its part and its position there, and columns for all parts.
/// </remarks>
internal sealed partial class QueryPlan
{
    /// <summary>
    /// Creates the results.
    /// </summary>
    /// <typeparam name="T">The type of a result.</typeparam>
    /// <param name="rows">The rows of the statement.</param>
    /// <param name="work">The entities of the context.</param>
    /// <returns>The results in their order.</returns>
    public List<T> Read<T>(IReadOnlyList<SqlRow> rows, UnitOfWork work)
    {
        if (Parts.Count == 1)
        {
            return Read<T>(_ => rows.Select(row => new QueryRow(row, offset: 0)), work);
        }

        ILookup<long, SqlRow> parts = rows.ToLookup(row => (long)row[0]!);
        return Read<T>(part => parts[part.Index + 1].OrderBy(row => (long)row[1]!).Select(row => new QueryRow(row, part.Offset)), work);
    }

    private partial string GetText()
    {
        if (Parts.Count == 1)
        {
            string only = Parts[0].Select.ToText(isNamed: false);
            return Statement.GetTables() + only;
        }

        Parts.ForEach(part => part.Number());
        // A part can add other tables that it starts from.
        Parts.ForEach(part => Statement.AddTable(part.Select.ToText(), $"n{part.Index}"));

        // The first branch has no rows. It gives each column its type, because a null in the others has none.
        StringBuilder text = new($"{Statement.GetTables()}SELECT 0, n0.c{Parts[0].Position}");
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

        return text.ToString();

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
}
