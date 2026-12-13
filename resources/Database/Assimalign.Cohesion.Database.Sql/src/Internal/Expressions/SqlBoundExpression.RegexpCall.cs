using System;
using System.Threading;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>An ordinary scalar call that locates regex admission failures at the function.</summary>
internal sealed class SqlBoundRegexpCall : SqlBoundCall
{
    internal SqlBoundRegexpCall(SqlRegexpFunction function, SqlBoundExpression[] arguments, SqlBoundCollation collation,
        DatabaseName database, CancellationToken token, DateTimeOffset? transactionStart, Location? location)
        : base(function, arguments, SqlFunctionResolver.CoercionTargets(function, arguments.Length),
            collation, database, token, transactionStart)
    { Location = location; }

    internal Location? Location { get; }
}
