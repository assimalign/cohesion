using System.Runtime.CompilerServices;

using Assimalign.Cohesion.Database.Language;
using Assimalign.Cohesion.Database.Sql.Language;

namespace Assimalign.Cohesion.Database.Sql.Tests;

internal static class SqlDefinitionSyntax
{
    // Malformed typed declarations cannot be obtained from a successful text parse.
    // The parser's list type is internal: pass a parsed node's Parameters.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    internal static extern SqlCreateFunctionExpression Function(string name,
        [UnsafeAccessorType("Assimalign.Cohesion.Database.Sql.Language.Internal.SqlSyntaxList`1[[Assimalign.Cohesion.Database.Sql.Language.SqlFunctionParameter, Assimalign.Cohesion.Database.Sql.Language]], Assimalign.Cohesion.Database.Sql.Language")] object parameters,
        string returnType, string volatility, bool isStrict, SqlExpression body, Location location);

    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    internal static extern SqlCreateDomainExpression Domain(string name, string baseType, SqlExpression? defaultValue,
        bool isNotNull, string? constraintName, SqlExpression? check, Location location);
}
