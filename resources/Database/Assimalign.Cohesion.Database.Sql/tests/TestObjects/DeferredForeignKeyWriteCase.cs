using System;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Tests;

internal sealed class DeferredForeignKeyWriteCase
{
    internal static readonly string[] Paths =
    [
        "INSERT VALUES", "INSERT SELECT", "UPDATE", "UPDATE FROM", "DELETE", "ON CONFLICT UPDATE",
        "MERGE INSERT", "MERGE UPDATE", "MERGE DELETE", "MERGE BY SOURCE UPDATE", "MERGE BY SOURCE DELETE",
        "MERGE DO NOTHING", "UPDATE CASCADE", "DELETE CASCADE", "UPDATE SET NULL", "DELETE SET NULL",
        "UPDATE SET DEFAULT", "DELETE SET DEFAULT",
    ];

    private readonly string _path;
    private readonly bool _parent;

    internal DeferredForeignKeyWriteCase(string path, bool parent)
    {
        _path = path;
        _parent = parent;
    }

    internal bool IntroducesViolation => _path switch
    {
        "INSERT VALUES" or "INSERT SELECT" or "MERGE INSERT" => !_parent,
        "DELETE" or "MERGE DELETE" or "MERGE BY SOURCE DELETE" or "DELETE CASCADE" => _parent,
        "UPDATE SET NULL" or "DELETE SET NULL" => _parent,
        "MERGE DO NOTHING" => false,
        _ => true,
    };

    internal async Task CreateAsync(SqlDatabaseSession session, string timing, CancellationToken token)
    {
        string action = _path switch
        {
            "UPDATE CASCADE" => " ON UPDATE CASCADE",
            "DELETE CASCADE" => " ON DELETE CASCADE",
            "UPDATE SET NULL" => " ON UPDATE SET NULL",
            "DELETE SET NULL" => " ON DELETE SET NULL",
            "UPDATE SET DEFAULT" => " ON UPDATE SET DEFAULT",
            "DELETE SET DEFAULT" => " ON DELETE SET DEFAULT",
            _ => "",
        };
        string driver = "";
        if (action.Length != 0)
        {
            await session.ExecuteAsync("CREATE TABLE driver (k INT PRIMARY KEY)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO driver VALUES (1),(2),(8)", cancellationToken: token);
            driver = ", CONSTRAINT fk_driver FOREIGN KEY(k) REFERENCES driver(k)" + action;
        }

        await session.ExecuteAsync("CREATE TABLE p (id INT PRIMARY KEY, k INT DEFAULT 2 UNIQUE" +
            (_parent ? driver : "") + ")", cancellationToken: token);
        await session.ExecuteAsync("CREATE TABLE c (id INT PRIMARY KEY, k INT DEFAULT 2, " +
            "CONSTRAINT fk_target FOREIGN KEY(k) REFERENCES p(k)" + timing +
            (_parent ? "" : driver) + ")", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO p VALUES (1,1)", cancellationToken: token);
        await session.ExecuteAsync("INSERT INTO c VALUES (1,1)", cancellationToken: token);
    }

    internal string Mutation()
    {
        string table = _parent ? "p" : "c";
        string matched = $"MERGE INTO {table} USING (SELECT 1 AS id) s ON {table}.id=s.id WHEN MATCHED THEN ";
        string bySource = $"MERGE INTO {table} USING (SELECT 20 AS id) s ON {table}.id=s.id " +
            $"WHEN NOT MATCHED BY SOURCE AND {table}.id=1 THEN ";
        return _path switch
        {
            "INSERT VALUES" => $"INSERT INTO {table} VALUES (20,2)",
            "INSERT SELECT" => $"INSERT INTO {table} SELECT 20,2 FROM {table} WHERE id=1",
            "UPDATE" => $"UPDATE {table} SET k=2 WHERE id=1",
            "UPDATE FROM" => $"UPDATE {table} SET k=s.v FROM (SELECT 1 AS id, 2 AS v) s WHERE {table}.id=s.id",
            "DELETE" => $"DELETE FROM {table} WHERE id=1",
            "ON CONFLICT UPDATE" => $"INSERT INTO {table} VALUES (1,2) ON CONFLICT(id) DO UPDATE SET k=EXCLUDED.k",
            "MERGE INSERT" => $"MERGE INTO {table} USING (SELECT 20 AS id) s ON {table}.id=s.id WHEN NOT MATCHED THEN INSERT VALUES(s.id,2)",
            "MERGE UPDATE" => matched + "UPDATE SET k=2",
            "MERGE DELETE" => matched + "DELETE",
            "MERGE BY SOURCE UPDATE" => bySource + "UPDATE SET k=2",
            "MERGE BY SOURCE DELETE" => bySource + "DELETE",
            "MERGE DO NOTHING" => matched + "DO NOTHING",
            "UPDATE CASCADE" or "UPDATE SET NULL" or "UPDATE SET DEFAULT" => "UPDATE driver SET k=3 WHERE k=1",
            "DELETE CASCADE" or "DELETE SET NULL" or "DELETE SET DEFAULT" => "DELETE FROM driver WHERE k=1",
            _ => throw new ArgumentOutOfRangeException(nameof(_path)),
        };
    }

    internal string Repair() => !IntroducesViolation ? "INSERT INTO p VALUES (99,8)" :
        _parent ? "DELETE FROM c WHERE id=1" :
        _path == "UPDATE CASCADE" ? "INSERT INTO p VALUES (20,3)" : "INSERT INTO p VALUES (20,2)";
}
