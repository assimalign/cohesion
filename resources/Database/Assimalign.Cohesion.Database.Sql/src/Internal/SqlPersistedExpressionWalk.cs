using System;

using Assimalign.Cohesion.Database.Sql.Internal;

// Deviates from the repo RootNamespace rule per shared-source design: the engine and SDK
// compile these rules in their owning SQL language namespace.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static partial class SqlPersistedExpressionWalk
{
    static partial void BindTableFunctions(ref Func<string, bool>? isRegistered)
        => isRegistered = SqlTableFunctions.IsRegistered;
}
