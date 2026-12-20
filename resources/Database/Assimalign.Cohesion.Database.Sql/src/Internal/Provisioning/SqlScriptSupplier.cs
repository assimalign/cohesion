using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Adjacent suppliers have the same insertion point and retain their registration order.
internal readonly record struct SqlScriptSupplier(
    int PrecedingScriptCount,
    Func<SqlDatabaseSession, IReadOnlyList<SqlScriptReceipt>, CancellationToken, ValueTask<IReadOnlyList<SqlScript>>> Supply);
