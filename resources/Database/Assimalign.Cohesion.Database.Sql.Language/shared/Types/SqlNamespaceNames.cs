// Deviates from the repo RootNamespace rule per shared-source design: the stateless SQL default
// namespace spelling is shared by the language, runtime and schema renderer.
namespace Assimalign.Cohesion.Database.Sql.Language.Internal;

internal static class SqlNamespaceNames
{
    internal const string Default = "dbo";
}
