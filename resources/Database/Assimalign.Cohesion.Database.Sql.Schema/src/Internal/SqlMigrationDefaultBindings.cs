using System;
using System.Globalization;

using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Language.Internal;

using ModelErrorMessages = Assimalign.Cohesion.Database.Sql.Schema.ErrorMessages;

namespace Assimalign.Cohesion.Database.Sql.Schema.Internal;

internal static class SqlMigrationDefaultBindings
{
    internal static string ScalarExpressionRequired => ModelErrorMessages.MigrationScalarExpressionRequired;
    internal static Exception InsufficientStack() => SqlMigrationLowering.InvalidDefinition("CS00007", ModelErrorMessages.ExpressionParseDeclarationFailure);
    internal static Exception InvalidDefinition(string text, string? problem)
        => SqlMigrationLowering.InvalidDefinition("CS03059", string.Format(CultureInfo.CurrentCulture, ModelErrorMessages.ExpressionDeclarationInvalid, text, problem));
    internal static Exception LiteralRequired() => SqlMigrationLowering.InvalidDefinition("CS03105", ModelErrorMessages.ProvisionerCanonicalDefaultDatabase);
    internal static void RefusePersistedNode(SqlExpression expression)
    {
        if (SqlPersistedExpressionRules.IsSequenceReference(expression))
        {
            throw SqlMigrationLowering.InvalidDefinition("CS03074", ModelErrorMessages.SequencePersistedUnsupported, location: expression.Location);
        }
    }
    internal static string CanonicalizeLiteral(SqlExpression expression)
    {
        string text;
        try { text = SqlExpressionRenderer.Render(expression); }
        catch (NotSupportedException exception)
        {
            throw SqlMigrationLowering.InvalidDefinition("CS03059", string.Format(CultureInfo.CurrentCulture, ModelErrorMessages.ExpressionStoreUnsupported,
                ModelErrorMessages.CompiledDefaultSubject, exception.Message), exception);
        }
        bool parsed = SqlMigrationDefaultLiteral.TryParse(text, out var reloaded, out string? problem, out bool outOfStack, useCeiling: true);
        if (outOfStack)
        {
            throw SqlMigrationLowering.InvalidDefinition("CS00007", string.Format(CultureInfo.CurrentCulture,
                ModelErrorMessages.ExpressionCanonicalizeFailure, ModelErrorMessages.CompiledDefaultSubject));
        }
        // Sql.Language exposes no tree equivalence API. Literal rendering must reach a fixed
        // point after reparsing; the engine additionally compares its expression trees.
        if (!parsed || !string.Equals(SqlExpressionRenderer.Render(reloaded!), text, StringComparison.Ordinal))
        {
            throw SqlMigrationLowering.InvalidDefinition("CS05060", string.Format(CultureInfo.CurrentCulture, ModelErrorMessages.ExpressionRoundTripFailed,
                ModelErrorMessages.CompiledDefaultSubject, text, problem is null ? string.Empty : $" ({problem})"));
        }
        return text;
    }
}
