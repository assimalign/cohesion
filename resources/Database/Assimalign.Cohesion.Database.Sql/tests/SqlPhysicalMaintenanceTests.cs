using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlLockWaitCollection.Name)]
public sealed partial class SqlPhysicalMaintenanceTests
{
    private readonly ITestOutputHelper _output;

    public SqlPhysicalMaintenanceTests(ITestOutputHelper output) { _output = output; }

    private static SqlDatabaseEngineBuilder Builder(CrashCaptureSqlStorageStrategy storage)
    {
        var builder = SqlDatabaseEngine.CreateBuilder("physical-maintenance");
        builder.Options.StorageStrategy = storage;
        builder.Options.Durability = storage.Durability;
        return builder;
    }

    private static async Task ExecuteOwnedDdlAsync(SqlDatabase database, CancellationToken token, params string[] statements)
    {
        await using var session = database.CreateSchemaSession("typed", token);
        foreach (string sql in statements) { await session.ExecuteAsync(sql, cancellationToken: token); }
    }

    private static SqlCatalogTable Table(SqlDatabase database)
    {
        database.Catalog.TryGetTable("dbo", "items", out var table).ShouldBeTrue();
        return table;
    }

    private static async Task<object?[][]> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(token)) { rows.Add(Enumerable.Range(0, result.Columns.Count).Select(row.GetValue).ToArray()); }
        return rows.ToArray();
    }
}
