using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Sql.Schema.Migrations.Tests;

public sealed partial class SqlSchemaMigrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Canonical UTF-8 chunks share a revision up to one MiB")]
    [InlineData(3071, 1)]
    [InlineData(3072, 1)]
    [InlineData(3073, 2)]
    [InlineData(6144, 2)]
    [InlineData(1048576, 342)]
    public async Task BuildAsync_BoundedDocument_ShouldRoundTripTheExactBytes(int bytes, int parts)
    {
        // Arrange
        var schema = Padded(bytes);
        var expected = Encoding.UTF8.GetBytes(schema.Compile().CanonicalDocument);
        expected.Length.ShouldBe(bytes);

        // Act
        await using (var applied = await ApplyAsync(schema))
        {
            var payload = await ValuesAsync(applied, "SELECT payload FROM dbo.__cohesion_schema ORDER BY part");
            payload.Count.ShouldBe(parts);
            var decoded = new List<byte>();
            for (int i = 0; i < parts; i++)
            {
                var part = (string)payload[i]!;
                if (i < parts - 1) { part.Length.ShouldBe(4096); }
                decoded.AddRange(Convert.FromBase64String(part));
            }
            decoded.SequenceEqual(expected).ShouldBeTrue();
        }

        // Assert
        await using var verified = await ApplyAsync(schema, SqlProvisioningMode.Verify);
        (await ValuesAsync(verified, revisions)).ShouldBe([schema.Compile().Hash]);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - One byte over the document limit refuses the whole declaration")]
    public async Task BuildAsync_OversizeDocument_ShouldNotRunStaticScript()
    {
        // Arrange
        var schema = Padded(1048577);
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("earlier", "CREATE TABLE earlier (Id INT)");
            db.Schema(schema);
        });

        // Act
        var refusal = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe("CS03101");
        refusal.Message.ShouldContain("1048577");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldBeEmpty();
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Corrupt or missing history cannot be treated as empty")]
    [InlineData("UPDATE dbo.__cohesion_schema SET digest = 'wrong' WHERE revision = 2")]
    [InlineData("UPDATE dbo.__cohesion_schema SET payload = 'AAAA' WHERE revision = 2")]
    [InlineData("UPDATE dbo.__cohesion_schema SET payload = '!!!!' WHERE revision = 2")]
    [InlineData("UPDATE dbo.__cohesion_schema SET payload = '/w==' WHERE revision = 2")]
    [InlineData("UPDATE dbo.__cohesion_schema SET parts = 3 WHERE part = 0 AND revision = 2")]
    [InlineData("DELETE FROM dbo.__cohesion_schema WHERE part = 0 AND revision = 2")]
    [InlineData("DELETE FROM dbo.__cohesion_schema WHERE revision = 2")]
    [InlineData("DELETE FROM dbo.__cohesion_schema WHERE revision = 1")]
    [InlineData("DELETE FROM dbo.__cohesion_schema")]
    public async Task BuildAsync_InvalidHistory_ShouldFailClosed(string tamper)
    {
        // Arrange
        var first = Padded(3072);
        var desired = Padded(3073);
        await using (var seed = await ApplyAsync(first)) { }
        await using (var seed = await ApplyAsync(desired)) { await ExecuteAsync(seed, tamper); }
        var builder = Builder().AddDatabase("app", db =>
        {
            db.Script("earlier", "CREATE TABLE earlier (Id INT)");
            db.Schema(desired);
        });

        // Act
        var refusal = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync());

        // Assert
        refusal.Diagnostics[0].Code.ShouldBe("CS03201");
        refusal.Message.ShouldContain("__cohesion_schema");
        await using var reopened = await Builder().BuildAsync();
        (await ValuesAsync(reopened, tables)).ShouldNotContain("earlier");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Unexplained history tables and reserved receipts are refused")]
    [InlineData("adhoc", "CREATE TABLE dbo.__cohesion_schema (n INT)")]
    [InlineData("cl1.log", "SELECT 1")]
    [InlineData("cs1.0.-.fake", "SELECT 1")]
    [InlineData("cs1.0.-.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "SELECT 1")]
    public async Task BuildAsync_UnexplainedHistory_ShouldRefuseBootstrap(string name, string sql)
    {
        // Arrange
        await using (var seed = await Builder().AddDatabase("app", db => db.Script(name, sql)).BuildAsync()) { }

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(() => ApplyAsync(Padded(3072)));

        // Assert
        failure.Diagnostics[0].Code.ShouldBe("CS03201");
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - BuildAsync: Should explain how to free the change table name for either supplier")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BuildAsync_UnownedChangesTable_ShouldExplainHowToProceed(bool fromScript, bool withLog)
    {
        // Arrange
        const string create = "CREATE TABLE dbo.__cohesion_changes (n INT)";
        var setup = Builder().AddDatabase("app", db =>
        {
            if (fromScript) { db.Script("adhoc", create); }
        });
        await using (var seed = await setup.BuildAsync(CancellationToken.None))
        {
            if (!fromScript) { await ExecuteAsync(seed, create); }
        }
        var schema = SqlSchema.Create("app", db => db.Schema(s => s.Table("T", t => t.Column("Id").IntType())));
        var builder = Builder().AddDatabase("app", db =>
        {
            if (withLog) { db.ChangeLog(log => log.ChangeSet("t").Sql("CREATE TABLE T (Id INT)")); }
            else { db.Schema(schema); }
        });

        // Act
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await builder.BuildAsync(CancellationToken.None));

        // Assert
        const string reason = "This library did not create table 'dbo.__cohesion_changes'. Rename or drop the table before starting again.";
        string context = withLog ? "change log" : $"schema - to {schema.Compile().Hash}";
        failure.Diagnostics[0].Code.ShouldBe("CS03201");
        failure.Diagnostics[0].Message.ShouldBe(reason);
        failure.Message.ShouldBe($"SQL engine 'migrations', database 'app', {context}. " + reason);
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Schema.Migrations] - Compile: Should change only the revision in the change ID across repeated transitions")]
    public void Compile_SameDocuments_ShouldUseRevisionInTheChangeId()
    {
        // Arrange
        var source = Padded(3072).Compile();
        var desired = Padded(3100).Compile();
        var original = CultureInfo.CurrentCulture;
        try
        {
            // Act
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ar-EG");
            var first = SqlSchemaSupplier.Compile(new(1, source.Hash, desired.Hash), source, desired, CancellationToken.None, out _);
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var retry = SqlSchemaSupplier.Compile(new(1, source.Hash, desired.Hash),
                SqlCompiledSchemaSerializer.Deserialize(source.CanonicalDocument),
                SqlCompiledSchemaSerializer.Deserialize(desired.CanonicalDocument), CancellationToken.None, out _);
            var second = SqlSchemaSupplier.Compile(new(3, source.Hash, desired.Hash), source, desired, CancellationToken.None, out _);

            // Assert
            first.Name.ShouldStartWith("cs1.1.");
            first.Name.Length.ShouldBeLessThanOrEqualTo(128);
            SqlSchemaTransition.Parse(first.Name).ShouldBe(new SqlSchemaTransition(1, source.Hash, desired.Hash));
            retry.ShouldBe(first);
            second.Name.ShouldNotBe(first.Name);
            first.Sql.ShouldContain("'schema:2'", Case.Sensitive);
            second.Sql.ShouldBe(first.Sql.Replace("'schema:2'", "'schema:4'"));
            first.Sql.ShouldNotContain("\r");
            first.Sql.ShouldEndWith(";\n");
            first.Sql.ShouldContain("COALESCE(MAX(revision), 0) + 1");
        }
        finally { CultureInfo.CurrentCulture = original; }
    }

    private static SqlSchema Padded(int size)
    {
        static SqlSchema Make(int padding) => SqlSchema.Create("app", db => db.Schema(s => s.Table("items", t =>
        {
            t.Column("Id").IntType().NotNull();
            t.Constraint("PK_items").PrimaryKey("Id");
            t.Constraint("valid_id").Check("Id > 0" + new string(' ', padding));
        })));
        return Make(size - Encoding.UTF8.GetByteCount(Make(0).Compile().CanonicalDocument));
    }
}
