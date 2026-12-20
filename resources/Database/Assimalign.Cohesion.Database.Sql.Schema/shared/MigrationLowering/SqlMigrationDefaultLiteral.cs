using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

// Deviates from the repo RootNamespace rule per shared-source design: stateless migration
// DEFAULT admission keeps its owning schema namespace in the engine and SDK task assemblies.
namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal static class SqlMigrationDefaultLiteral
{
    private const string parserOutOfStackCode = "CS00007";

    internal static string? CanonicalDefault(string? text)
    {
        if (text is null) { return null; }
        if (!TryParse(text, out var expression, out string? problem, out bool outOfStack))
        {
            if (outOfStack) { throw SqlMigrationDefaultBindings.InsufficientStack(); }
            throw SqlMigrationDefaultBindings.InvalidDefinition(text, problem);
        }
        foreach (var node in SqlPersistedExpressionWalk.Nodes(expression))
        {
            SqlMigrationDefaultBindings.RefusePersistedNode(node);
        }
        if (!SqlPersistedExpressionRules.IsDefaultLiteral(expression))
        {
            throw SqlMigrationDefaultBindings.LiteralRequired();
        }
        return expression is SqlLiteralExpression { LiteralType: SqlLiteralType.Null }
            ? null : SqlMigrationDefaultBindings.CanonicalizeLiteral(expression);
    }

    internal static bool TryParse(string text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SqlExpression? expression,
        out string? problem, out bool outOfStack, bool useCeiling = false)
    {
        expression = useCeiling
            ? SqlScalarExpressionReader.ParseAtCeiling(text, out var error)
            : SqlScalarExpressionReader.ParseDeclaration(text, out error);
        outOfStack = error?.Code == parserOutOfStackCode;
        if (expression is null)
        {
            problem = error is null ? SqlMigrationDefaultBindings.ScalarExpressionRequired : $"{error.Code}: {error.Message}";
            return false;
        }

        problem = null;
        return true;
    }
}
