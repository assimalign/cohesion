using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Schema;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

public sealed class SqlConstraintTimingCatalogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "cohesion-fk-timing-" + Guid.NewGuid().ToString("N"));

    [Theory(DisplayName = "Cohesion Test [Sql] - Format 39 clean and crash images refuse before any writable recovery")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpenDatabaseAsync_Format39_ShouldPreserveBothFileSets(bool clean)
    {
        // The archived format-39 engine produced both complete file sets. The crash image
        // has uncommitted full-page images in both journals and their uncommitted bytes on disk.
        if (OperatingSystem.IsWindows()) { Directory.CreateDirectory(_directory); }
        else { Directory.CreateDirectory(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        ZipFile.ExtractToDirectory(Fixture(clean), _directory);
        if (!clean) { FormatProbeCrash.AssertUncommittedImages(_directory); }
        var before = FormatProbeCrash.Snapshot(_directory);
        before.Count.ShouldBe(8);
        foreach (string role in new[] { "catalog", "sql" })
        {
            foreach (string extension in new[] { "dat", "log", "bak", "page" })
            {
                before.ShouldContainKey(Path.Combine(_directory, "probe", role + "." + extension));
            }
        }
        var modified = before.Keys.ToDictionary(path => path, File.GetLastWriteTimeUtc);

        await using (var engine = SqlDatabaseEngine.Create("format39-probe", new() { RootPath = _directory }))
        {
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await engine.OpenDatabaseAsync("probe"));

            failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS06041");
            failure.Message.ShouldContain("uses data-storage format 39", Case.Sensitive);
            failure.Message.ShouldContain("supports only format 41", Case.Sensitive);
        }
        FormatProbeCrash.AssertUnchanged(_directory, before);
        foreach (var (path, timestamp) in modified) { File.GetLastWriteTimeUtc(path).ShouldBe(timestamp, path); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Stored foreign key timing survives reopen and drives the transaction's initial mode")]
    public async Task OpenDatabaseAsync_ForeignKeyTiming_ShouldRestoreDeclarations()
    {
        await using (var engine = SqlDatabaseEngine.Create("timing", new() { RootPath = _directory }))
        {
            var database = await engine.CreateDatabaseAsync("app");
            await using var session = await database.CreateSessionAsync();
            await session.ExecuteAsync("CREATE TABLE p(id INT PRIMARY KEY)");
            await session.ExecuteAsync("CREATE TABLE c (a INT CONSTRAINT fk_a REFERENCES p(id), b INT, c INT)");
            await session.ExecuteAsync("ALTER TABLE c ADD CONSTRAINT fk_b FOREIGN KEY(b) REFERENCES p(id) DEFERRABLE");
            await session.ExecuteAsync("ALTER TABLE c ADD CONSTRAINT fk_c FOREIGN KEY(c) REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED");
        }

        await using var reopened = SqlDatabaseEngine.Create("timing", new() { RootPath = _directory });
        var opened = await reopened.OpenDatabaseAsync("app");
        await using var writer = await opened.CreateSessionAsync();
        var rows = await SqlPredicateExecutionTests.RowsAsync(writer,
            "SELECT CONSTRAINT_NAME, IS_DEFERRABLE, INITIALLY_DEFERRED FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS WHERE TABLE_NAME='c' ORDER BY CONSTRAINT_NAME");
        rows.ToArray().ShouldBe([["fk_a", "NO", "NO"], ["fk_b", "YES", "NO"], ["fk_c", "YES", "YES"]]);
        await writer.ExecuteAsync("BEGIN");
        await writer.ExecuteAsync("INSERT INTO c(c) VALUES(77)");
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await writer.ExecuteAsync("COMMIT"));
        failure.Diagnostics.ShouldContain(error => error.Code == "CS03039");
        failure.Message.ShouldContain("fk_c");
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Typed catalog reconstruction locates a deferrable SQL foreign key and refuses lossy lowering")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplySchemaAsync_DeferrableCatalogConstraint_ShouldLocateUnrepresentableObject(bool initiallyDeferred)
    {
        var schema = new SqlCompiledSchema(SqlCompiledSchema.CurrentFormat, "app", false, [],
            [new("child", "Child", [new("pid", DatabaseType.Int32, true)], null, [],
                [new("fk", CompiledSchemaConstraintKind.Reference, ["pid"], "parent", ["id"])]),
             new("parent", "Parent", [new("id", DatabaseType.Int32, false)], new("pk_parent", ["id"]), [], [])], []);
        await using var engine = SqlDatabaseEngine.Create("timing", new());
        var database = await engine.CreateDatabaseAsync("app");
        await database.ApplySchemaAsync(schema);
        // Schema-owned tables reject session DDL. Replace the live constraint through
        // the catalog fixture seam so its sole difference from the declaration is timing.
        await database.Catalog.DropConstraintAsync("dbo", "child", "fk");
        await database.Catalog.AddConstraintAsync("dbo", "child",
            new SqlCatalogConstraint("fk", SqlCatalogConstraintKind.Reference, ["pid"], true, initiallyDeferred,
                "dbo", "parent", ["id"]), CancellationToken.None);
        var before = database.Catalog.DdlGeneration;

        var drift = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await database.VerifySchemaAsync(schema, CancellationToken.None));
        var failure = await Should.ThrowAsync<SqlSchemaMigrationException>(async () => await database.ApplySchemaAsync(schema));

        drift.Message.ShouldContain("table 'child': constraint 'fk' differs from its declaration", Case.Sensitive);
        failure.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CS03105" &&
            diagnostic.Message!.Contains("dbo.child.fk", StringComparison.Ordinal));
        database.Catalog.DdlGeneration.ShouldBe(before);
    }

    private static string Fixture(bool clean, [CallerFilePath] string source = "")
        => Path.Combine(Path.GetDirectoryName(source)!, "TestObjects", clean ? "SqlFormat39Clean.zip" : "SqlFormat39Unclean.zip");

    public void Dispose()
    {
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, recursive: true); }
    }
}
