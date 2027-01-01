using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class SqlSharedKeyCases
{
    internal static async Task SeedJoinAsync(SqlByteSortCase query)
    {
        await query.StartAsync();
        await query.Session.ExecuteAsync("CREATE TABLE t(id INT)");
        await query.Session.ExecuteAsync("INSERT INTO t SELECT i FROM generate_series(1,60) g(i)");
        await query.Session.ExecuteAsync("CREATE TABLE b(w TEXT)");
        await query.Session.ExecuteAsync("INSERT INTO b VALUES('x')");
        await query.Session.ExecuteAsync("INSERT INTO b VALUES(RPAD('z',9000,'z'))");
        await query.Session.ExecuteAsync("INSERT INTO b VALUES(RPAD('y',9000,'y'))");
    }

    internal static IEnumerable<(DatabaseType Type, object Left, object Right)> LongValues()
    {
        string start = new string('Å', 160) + "𐐀";
        yield return (DatabaseType.String, start + "\0Я", start + "\0яb");
        yield return (DatabaseType.Character, new SqlCharacter(start + "z  "), new SqlCharacter(start + "à "));
        var binary = new byte[150];
        binary[^1] = 255;
        yield return (DatabaseType.Binary, new byte[150], binary);
        yield return (DatabaseType.JsonBinary,
            SqlJsonbValue.Normalize("\"" + start + "z\""), SqlJsonbValue.Normalize("\"" + start + "b\""));
        yield return (DatabaseType.Array,
            SqlArray.Create(new DatabaseTypeInfo(DatabaseType.String), new object?[] { start, null, "a" }),
            SqlArray.Create(new DatabaseTypeInfo(DatabaseType.String), new object?[] { start, "b", null }));
    }

    internal static int Compare(SqlBoundOrdering[] columns, object?[] left, object?[] right, int count)
    {
        for (int i = 0; i < count; i++)
        {
            var column = columns[i];
            int result = SqlPlanExecutor.CompareWindowKey(left[i], right[i], column, column.Collation.Resolve(null));
            if (result != 0) { return result; }
        }
        return 0;
    }

    internal static int[] StableOrder(SqlBoundOrdering[] columns, object?[][] rows)
        => Enumerable.Range(0, rows.Length).OrderBy(i => rows[i],
            Comparer<object?[]>.Create((a, b) => Compare(columns, a, b, columns.Length))).ToArray();

    internal static byte[][] FileKeys(SqlBoundOrdering[] columns, object?[][] rows)
    {
        var writer = new SqlByteOrder(columns, _ => { }, _ => { }, default);
        writer.PrepareSpill();
        var bytes = new byte[rows.Length][];
        for (int i = 0; i < rows.Length; i++)
        {
            writer.Encode(rows[i]).ShouldBeTrue();
            bytes[i] = writer.Pending.ToArray();
            writer.Consumed();
        }
        return bytes;
    }
}
