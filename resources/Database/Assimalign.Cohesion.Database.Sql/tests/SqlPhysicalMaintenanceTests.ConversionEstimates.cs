using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed partial class SqlPhysicalMaintenanceTests
{

    private static void SeedRaw(SqlDatabase database, object?[] values, int count)
    {
        var table = Table(database);
        byte[] record = SqlRowCodec.Encode(table, values, TransactionSequence.None);
        for (int first = 0; first < count; first += 64)
        {
            using var bracket = database.DataStorage.BeginTransaction();
            for (int row = first; row < Math.Min(count, first + 64); row++)
            { database.DataStorage.InsertRow(bracket, table.ObjectId, record); }
            bracket.Commit();
        }
    }
}
