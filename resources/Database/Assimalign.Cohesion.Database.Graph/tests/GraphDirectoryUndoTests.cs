using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphDirectoryUndoTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Directory undo: a rollback to a savepoint and a refused statement leave every directory as it was")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Undo_DirectoryChanges_ShouldRestoreTheDirectories(bool refused)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("directories", new() { UndoLedgerLimit = 1024 * 1024, MaintenanceInterval = TimeSpan.FromHours(1) });
        var database = await engine.CreateDatabaseAsync("d");
        await using var session = await database.CreateSessionAsync();
        await session.ExecuteAsync("INSERT (:Known {k:1})-[:KNOWN]->(:Known {k:2}), (:Known {k:3})");
        await GraphStatements.RunAsync(session, "CREATE INDEX known FOR (n:Known) ON (n.k)");
        await using var transaction = await session.BeginTransactionAsync();
        if (!refused) { await session.ExecuteAsync("MATCH (n:Known) SET n.k = n.k + 10"); }
        await session.ExecuteAsync("SAVEPOINT s");
        string[] before = ReadDirectories(database.Store);

        // Act: every change moves elements, and most of them also add names or a definition.
        for (int round = 0; round < 2; round++)
        {
            await session.ExecuteAsync($"INSERT (:Known {{k:20}}), (:Known:First{round}:Second{round} {{k:21}})");
            await session.ExecuteAsync($"MATCH (n:Known) SET n:Third{round}, n.k = n.k + 1");
            await session.ExecuteAsync($"MATCH (a:First{round}), (b:Known) INSERT (a)-[:KNOWN]->(b), (b)-[:NEW{round}]->(a)");
            // No statement defines an index inside a transaction. The store can.
            await database.Store.CreateIndexAsync($"Third{round}", "k", transaction.Context, null, null, default);
            await session.ExecuteAsync("MATCH (n:Known) WHERE n.k > 21 DETACH DELETE n");
        }
        string[] changed = ReadDirectories(database.Store);
        if (refused)
        {
            // Nearly all of this undo is names, so the ledger refuses the change of a directory.
            string nodes = string.Join(", ", Enumerable.Range(0, 1100).Select(i => $"(:{new string('N', 1000)}{i})"));
            (await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync("INSERT " + nodes))).Diagnostics.Single().Code.ShouldBe("CG05020");
        }
        else { await session.ExecuteAsync("ROLLBACK TO SAVEPOINT s"); }

        // Assert
        changed.Length.ShouldBeGreaterThan(before.Length + 10);
        ReadDirectories(database.Store).ShouldBe(before);
    }

    // The location of every element, the definitions, and the tokens of every label and type.
    private static string[] ReadDirectories(GraphStore store)
    {
        var lines = DirectoryImage.ReadDirectory(store).Select(entry => $"{entry.Key}: {entry.Value}").ToList();
        foreach (DictionaryEntry definition in Field<IDictionary>(store, "_definitions"))
        { lines.Add($"definition {definition.Key}: {definition.Value}"); }
        foreach (string name in new[] { "_labelTokens", "_relationshipTypeTokens" })
        {
            lines.AddRange(Field<Dictionary<string, HashSet<Guid>>>(store, name)
                .Select(entry => $"{name} {entry.Key}: {string.Join(", ", entry.Value.Order())}"));
        }
        return [.. lines.Order(StringComparer.Ordinal)];
    }

    private static T Field<T>(object owner, string name)
        => (T)owner.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!;
}
