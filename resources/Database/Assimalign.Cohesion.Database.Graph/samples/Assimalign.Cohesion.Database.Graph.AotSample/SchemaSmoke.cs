using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Schema;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations;

namespace Assimalign.Cohesion.Database.Graph.AotSample;

internal static class SchemaSmoke
{
    internal static async Task RunAsync(CancellationToken cancellationToken = default)
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            await StartAsync(GraphProvisioningMode.Apply, changed: false);
            await StartAsync(GraphProvisioningMode.Verify, changed: false);
            await StartAsync(GraphProvisioningMode.Apply, changed: true);
        }
        finally { root.Delete(recursive: true); }

        async Task StartAsync(GraphProvisioningMode mode, bool changed)
        {
            var builder = GraphDatabaseEngine.CreateBuilder("schema-aot");
            builder.Options.RootPath = root.FullName;
            builder.AddDatabase("people", database =>
            {
                database.Provisioning = mode;
                database.Script("founder", "INSERT (:Person {Name: 'Ada'})");
                database.Schema(schema =>
                {
                    schema.Node("Person", node =>
                    {
                        node.Property("Name").StringType().NotNull();
                        if (changed)
                        {
                            node.Property("Email").StringType();
                            node.Index("Person_Email_Text").Text("Email");
                        }
                        else { node.Index("Person_Name").Exact("Name"); }
                    });
                    schema.Edge("KNOWS", "Person", "Person", edge => edge.Property("Since").Int32Type().NotNull());
                });
            });
            await using var engine = await builder.BuildAsync(cancellationToken);
            var graph = await engine.OpenDatabaseAsync("people", cancellationToken);
            await using var session = await graph.CreateSessionAsync(cancellationToken);
            await using (var people = (DatabaseResultSet)await session.ExecuteAsync(
                "MATCH (n:Person) RETURN n.Name", cancellationToken: cancellationToken))
            {
                int count = 0;
                await foreach (var person in people.GetRowsAsync(cancellationToken))
                {
                    if (person.GetValue(0) is "Ada") { count++; }
                }
                if (count != 1) { throw new InvalidOperationException("Expected one founder."); }
            }
            await using var result = (DatabaseResultSet)await session.ExecuteAsync(
                "SHOW OBJECT OWNERSHIP", cancellationToken: cancellationToken);
            int found = 0;
            await foreach (var row in result.GetRowsAsync(cancellationToken))
            {
                if (row.GetValue(6) is not "Schema" || row.GetValue(7) is not "people")
                { throw new InvalidOperationException("Missing graph schema owner."); }
                found |= (row.GetValue(4), row.GetValue(5)) switch
                {
                    ("NODE TYPE", "Person") => 1,
                    ("EDGE TYPE", "KNOWS") => 2,
                    ("INDEX", "Person_Name") when !changed => 4,
                    ("INDEX", "Person_Email_Text") when changed => 4,
                    _ => throw new InvalidOperationException("Unexpected graph schema object.")
                };
            }
            if (found != 7) { throw new InvalidOperationException("Incomplete graph schema."); }
        }
    }
}
