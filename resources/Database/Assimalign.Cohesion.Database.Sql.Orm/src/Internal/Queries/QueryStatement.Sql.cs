using System.Collections.Generic;
using System.Linq;

using Assimalign.Cohesion.Database.Sql.Client;

// Deviates from the repo RootNamespace rule per design decision: this completes a type of the shared Context module, which
// keeps the namespace of the library that owns it.
namespace Assimalign.Cohesion.Orm.Internal;

internal sealed partial class QueryStatement
{
    /// <summary>
    /// Gets the table expressions that the statement starts with.
    /// </summary>
    public List<(string Name, string Text)> Tables { get; } = [];

    /// <summary>
    /// Adds rows that the statement needs in several places. The database finds them once.
    /// </summary>
    /// <param name="text">The <c>SELECT</c> for them. It can use the ones before.</param>
    /// <param name="name">The name, or <see langword="null"/> when it can be one that has the same rows already.</param>
    /// <returns>The name.</returns>
    public string AddTable(string text, string? name = null)
    {
        if (name is null && Tables.Find(table => table.Text == text).Name is { } known)
        {
            return known;
        }

        name ??= $"r{Tables.Count}";
        Tables.Add((name, text));
        return name;
    }

    /// <summary>
    /// Writes the start of the statement.
    /// </summary>
    /// <returns>The table expressions, or an empty text.</returns>
    public string GetTables() => Tables.Count == 0 ? "" : $"WITH {string.Join(", ", Tables.Select(table => $"{table.Name} AS ({table.Text})"))} ";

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
