using Assimalign.Cohesion.Database.Sql.Client;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryStatement
{
    public SqlCommand CreateCommand(string text)
    {
        SqlCommand command = new(text);
        for (int i = 0; i < Parameters.Count; i++)
        {
            command.WithParameter($"@p{i}", Parameters[i]);
        }

        return command;
    }
}
