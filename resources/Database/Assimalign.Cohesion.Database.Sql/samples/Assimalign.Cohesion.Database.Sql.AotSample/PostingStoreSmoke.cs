using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Database.Sql.AotSample;

internal static class PostingStoreSmoke
{
    internal static async Task<bool> RunAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = timeout.Token;
        string root = Path.Combine(Path.GetTempPath(), "cohesion-sql-postings-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = SqlDatabaseEngine.Create("postings", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("search", token);
                await using var session = await database.CreateSessionAsync(token);
                await session.ExecuteAsync("CREATE TABLE docs(id INT, body TEXT)", cancellationToken: token);
                await session.ExecuteAsync("CREATE INDEX terms ON docs USING FULLTEXT(body)", cancellationToken: token);
                await session.ExecuteAsync("INSERT INTO docs VALUES (5,'wind energy'),(8,'solar energy')", cancellationToken: token);
                if (!await MatchesAsync(session, [5, 8], token)) { return false; }
                await session.ExecuteAsync("DELETE FROM docs WHERE id = 5", cancellationToken: token);
                if (!await MatchesAsync(session, [8], token)) { return false; }
            }

            await using var reopened = SqlDatabaseEngine.Create("postings", new() { RootPath = root });
            var recovered = await reopened.OpenDatabaseAsync("search", token);
            await using var reader = await recovered.CreateSessionAsync(token);
            return await MatchesAsync(reader, [8], token);
        }
        finally
        {
            if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); }
        }
    }

    private static async Task<bool> MatchesAsync(SqlDatabaseSession session, int[] expected, CancellationToken cancellationToken)
    {
        const string query = "SELECT id FROM docs WHERE to_tsvector(body) @@ to_tsquery('energy') ORDER BY id";
        var plan = await Program.RowsAsync(session, "EXPLAIN " + query, cancellationToken);
        if (!plan.Any(row => Equals(row[2], "FullTextIndexScan"))) { return false; }
        var rows = await Program.RowsAsync(session, query, cancellationToken);
        return rows.Select(row => (int)row[0]!).SequenceEqual(expected);
    }
}
