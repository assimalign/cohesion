using System;

using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal static class SqlExecutionBudget
{
    private static readonly long _defaultParseLimit = new SqlQueryParserOptions().ParseMemoryLimit;

    // Execution tests deliberately make the grant smaller than their seed statements,
    // sometimes smaller than SELECT 1. Keep the text and plan-cache paths intact while
    // testing the exact execution grant, including one-byte refusal boundaries.
    internal static void UseDefaultParseLimit(SqlDatabaseEngine engine)
    {
        var options = engine.ParserOptions;
        options.ParseMemoryLimit = Math.Max(options.ParseMemoryLimit, _defaultParseLimit);
    }
}
