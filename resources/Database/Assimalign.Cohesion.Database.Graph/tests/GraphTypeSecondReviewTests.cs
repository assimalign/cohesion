using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Language;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

[Collection(nameof(GraphConcurrencyCollection))]
public sealed class GraphTypeSecondReviewTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - ALTER tightening scans existing members and preserves the prior declaration (#1806)")]
    [InlineData("implied")]
    [InlineData("required")]
    [InlineData("type")]
    [InlineData("property")]
    public async Task AlterGraphTypeAsync_TighteningExistingType_ShouldValidateMembersAsync(string change)
    {
        // Arrange: exactly one existing member violates the proposed tightening.
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => {p :: INT64})}", CancellationToken.None);
        var values = new Dictionary<string, object?>();
        if (change != "required") { values["p"] = 1L; }
        if (change == "property") { values["q"] = "x"; }
        await database.CreateNodeAsync(session, ["N"], values, CancellationToken.None);
        string proposed = change switch
        {
            "implied" => "(:N => :I {p :: INT64})",
            "property" => "(:N => {p :: INT64, q :: INT64})",
            "type" => "(:N => {p :: STRING})",
            _ => "(:N => {p :: INT64 NOT NULL})",
        };
        long decoded = database.Store.NodeRecordsDecoded;

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {" + proposed + "}"));

        // Assert: the scan ran and a failed publication retained the complete old rule.
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03010");
        database.Store.NodeRecordsDecoded.ShouldBeGreaterThan(decoded);
        var previous = (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.ShouldHaveSingleItem();
        previous.Label.ShouldBe("N");
        previous.ImpliedLabels.ShouldBeEmpty();
        var property = previous.Properties.ShouldHaveSingleItem();
        (property.Name, property.Type, property.Required).ShouldBe(("p", GqlSchemaPropertyType.Int64, false));
        await database.CreateNodeAsync(session, ["N"], cancellationToken: CancellationToken.None);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - adopted definitions lock changed and removed rules while unrelated ADD proceeds (#1806)")]
    [InlineData("drop")]
    [InlineData("dropAll")]
    [InlineData("set")]
    [InlineData("alter")]
    [InlineData("implied")]
    [InlineData("edge")]
    public async Task ChangeGraphTypeAsync_AdoptedDefinition_ShouldLockOnlyChangesAsync(string change)
    {
        // Arrange: publish ad hoc, then adopt an existing definition into a schema.
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        string implied = change == "implied" ? " :Owned" : "";
        string edge = change == "edge" ? ", (:Customer)-[:R =>]->(:Customer)" : "";
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Customer =>" + implied +
            " {email :: STRING NOT NULL})" + edge + "}");
        string owned = change == "implied" ? "Owned" : "Customer";
        if (change == "edge")
        {
            var relationship = (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES", CancellationToken.None)).ShouldHaveSingleItem();
            await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveRelationshipTypeAsync(new((Guid)relationship[1]!, "R", DatabaseObjectOwner.Schema, "Application"), context, CancellationToken.None), CancellationToken.None);
            owned = "R";
        }
        else
        {
            var label = (await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None)).Single(item => Equals(item[2], owned));
            await GraphStatements.EditCatalogAsync(session, (catalog, context) => catalog.SaveLabelAsync(new((Guid)label[1]!, owned, DatabaseObjectOwner.Schema, "Application"), context, CancellationToken.None), CancellationToken.None);
        }

        // Act: an unrelated change proceeds despite the adopted definition.
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ADD {(:Invoice =>)}", CancellationToken.None);
        var previous = (await GraphStatements.CurrentAsync(session, CancellationToken.None))!;
        previous.Nodes.Select(item => item.Label).ShouldBe(["Customer", "Invoice"]);
        var error = await Should.ThrowAsync<DatabaseObjectLockedException>(async () =>
        {
            switch (change)
            {
                case "drop": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {(:Customer =>)}", CancellationToken.None); break;
                case "dropAll": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {}"); break;
                case "set": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:Invoice =>)}", CancellationToken.None); break;
                case "edge": await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE DROP {()-[:R =>]->()}", CancellationToken.None); break;
                default: await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ALTER {(:Customer =>)}", CancellationToken.None); break;
            }
        });

        // Assert: removals, including a removed implied label, cannot bypass schema ownership.
        error.ObjectName.ShouldBe(owned);
        (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.ToString().ShouldBe(previous.ToString());
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - unrelated ADD decodes no keys or constraints of 500 retained node types (#1806)")]
    public async Task AddGraphTypeAsync_AnnotatedRetainedTypes_ShouldAvoidMetadataDecodesAsync()
    {
        // Arrange / Act: identical type/token catalogs differ only by kind-3/5 annotations.
        long plain = await CountReadsAsync(false);
        long annotated = await CountReadsAsync(true);

        // Assert: none of the extra physical key/constraint records were decoded.
        plain.ShouldBeGreaterThan(500);
        annotated.ShouldBe(plain);

        static async Task<long> CountReadsAsync(bool annotate)
        {
            await using var engine = GraphDatabaseEngine.Create("types", new() { MaintenanceInterval = TimeSpan.FromHours(1) });
            var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
            await using var session = await database.CreateSessionAsync(CancellationToken.None);
            var nodes = Enumerable.Range(0, 500).Select(i => $"(:N{i} => {{p :: INT64}})");
            await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {" + string.Join(", ", nodes) + "}");
            if (annotate)
            {
                foreach (var label in await GraphStatements.RowsAsync(session, "SHOW LABELS", CancellationToken.None))
                {
                    await GraphStatements.RunAsync(session, $"CREATE CONSTRAINT c_{label[2]} FOR (n:{label[2]}) REQUIRE n.p IS :: INT64");
                }
            }
            long reads = 0;
            database.Catalog.BeforeRecordRead = () => reads++;
            try { await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE ADD {(:Extra =>)}", CancellationToken.None); }
            finally { database.Catalog.BeforeRecordRead = null; }
            (await GraphStatements.CurrentAsync(session, CancellationToken.None))!.Nodes.Count.ShouldBe(501);
            return reads;
        }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - compatibility comparisons consume statement work in both publication orders (#1806)")]
    [InlineData("type")]
    [InlineData("constraint")]
    public async Task ChangeGraphTypeAsync_CompatibilityKeys_ShouldChargeWorkAsync(string change)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None);
        var properties = Enumerable.Range(0, 30).Select(i => "p" + i).ToArray();
        if (change == "type")
        {
            foreach (var key in properties) { await GraphStatements.RunAsync(session, $"CREATE CONSTRAINT c_{key} FOR (n:N) REQUIRE n.{key} IS :: INT64"); }
        }
        else { await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => {" + string.Join(", ", properties.Select(key => key + " :: INT64")) + "})}"); }
        engine.EngineOptions.QueryWorkBudget = 20;

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            if (change == "type") { await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => {z :: INT64})}", CancellationToken.None); }
            else { await GraphStatements.RunAsync(session, "CREATE CONSTRAINT c FOR (n:N) REQUIRE n.z IS :: INT64", CancellationToken.None); }
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05004");
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        (await GraphStatements.RowsAsync(session, "SHOW PROPERTY KEYS", CancellationToken.None)).ShouldNotContain(item => Equals(item[4], "z"));
    }

    [Fact(DisplayName = "Cohesion Test [Graph] - reverse compatibility admits the kind-7 decode grant before decoding (#1806)")]
    public async Task CreateConstraintAsync_GraphTypeDecode_ShouldChargeMemoryAsync()
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE LABEL N", CancellationToken.None);
        var properties = Enumerable.Range(0, 30).Select(i => $"property_{i} :: INT64");
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {(:N => {" + string.Join(", ", properties) + "})}");
        engine.EngineOptions.QueryMemoryBudget = 1024;

        // Act
        var error = await Should.ThrowAsync<DatabaseException>(async () =>
        {
            await GraphStatements.RunAsync(session, "CREATE CONSTRAINT c FOR (n:N) REQUIRE n.property_0 IS :: INT64");
        });

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG05020");
        session.LastStatementMetrics!.Memory.ActiveLeases.ShouldBe(0);
        session.LastStatementMetrics.Memory.RetainedBytes.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - token DROP uses the identifying kind-7 or relationship kind-8 key (#1806)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DropDefinitionAsync_LargeUnrelatedType_ShouldUseKeyedLookupAsync(bool relationship)
    {
        // Arrange
        await using var engine = GraphDatabaseEngine.Create("types", new());
        var database = await engine.CreateDatabaseAsync("graph", CancellationToken.None);
        await using var session = await database.CreateSessionAsync(CancellationToken.None);
        await GraphStatements.RunAsync(session, "CREATE RELATIONSHIP TYPE Loose", CancellationToken.None);
        var elements = Enumerable.Range(0, 100).Select(i => $"(:N{i} =>)")
            .Concat(Enumerable.Range(0, 100).Select(i => $"(:N0)-[:R{i} =>]->(:N0)"));
        await GraphStatements.RunAsync(session, "ALTER CURRENT GRAPH TYPE SET {" + string.Join(", ", elements) + "}");
        engine.EngineOptions.QueryWorkBudget = 20;

        engine.EngineOptions.QueryMemoryBudget = 8192;

        // Act / Assert
        if (relationship)
        {
            await GraphStatements.RunAsync(session, "DROP RELATIONSHIP TYPE Loose", CancellationToken.None);
            (await GraphStatements.RowsAsync(session, "SHOW RELATIONSHIP TYPES", CancellationToken.None)).ShouldNotContain(item => Equals(item[2], "Loose"));
        }
        else
        {
            var error = await Should.ThrowAsync<DatabaseException>(async () => await GraphStatements.RunAsync(session, "DROP LABEL N0", CancellationToken.None));
            error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG03003");
        }
    }
}
