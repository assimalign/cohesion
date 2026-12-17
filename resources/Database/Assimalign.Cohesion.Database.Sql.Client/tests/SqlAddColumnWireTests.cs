using System;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

/// <summary>Verifies ADD COLUMN defaults and atomic errors through the SQL server and typed client.</summary>
public sealed class SqlAddColumnWireTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Sql.Client] - Delete actions and clock defaults: effects and TIMESTAMP types cross connections")]
    public async Task ExecuteAsync_SetNullAndClockDefault_ShouldRoundTripAcrossConnections()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var writer = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await using var reader = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await ExecuteAsync(writer, "CREATE TABLE p (id INT PRIMARY KEY)");
        await ExecuteAsync(writer, "CREATE TABLE c (pid INT REFERENCES p(id) ON DELETE SET NULL, stamp TIMESTAMP DEFAULT CURRENT_TIMESTAMP)");
        await ExecuteAsync(writer, "INSERT INTO p VALUES (1)");
        await ExecuteAsync(writer, "INSERT INTO c (pid) VALUES (1)");

        // Act
        await ExecuteAsync(writer, "DELETE FROM p");

        // Assert
        var rows = await QueryAsync(reader, "SELECT pid, stamp FROM c");
        rows.ShouldHaveSingleItem()[0].ShouldBeNull();
        rows.Columns[1].Type.ShouldBe(DatabaseType.DateTime);
        rows[0][1].ShouldBeOfType<DateTime>().Kind.ShouldBe(DateTimeKind.Unspecified);
    }

    /// <summary>Existing rows and omitted-column inserts receive the same typed default.</summary>
    /// <param name="notNull">Whether the added column rejects explicit null values.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: old and new rows receive literal defaults over the wire")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_LiteralDefault_ShouldBackfillOldRowsAndDefaultOmittedInserts(bool notNull)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act
        await ExecuteAsync(connection, $"ALTER TABLE additions ADD COLUMN extra INT {(notNull ? "NOT NULL " : "")}DEFAULT 7");

        // Assert: the two original rows must already expose the default before any insert or rewrite.
        var oldRows = await QueryAsync(connection, "SELECT * FROM additions ORDER BY id");
        oldRows.Columns.Select(column => column.Name).ShouldBe(["id", "label", "extra"]);
        oldRows.Columns[2].Type.ShouldBe(DatabaseType.Int32);
        oldRows.Select(row => row["id"]).ShouldBe(new object?[] { 1, 2 });
        oldRows.Select(row => row["label"]).ShouldBe(new object?[] { "original", null });
        oldRows.Select(row => row["extra"]).ShouldBe(new object?[] { 7, 7 });

        await ExecuteAsync(connection, "INSERT INTO additions (id, label) VALUES (3, 'omitted')");
        (await QueryAsync(connection, "SELECT extra FROM additions WHERE id = 3")).ShouldHaveSingleItem()[0].ShouldBe(7);

        if (notNull)
        {
            var error = await Should.ThrowAsync<SqlClientException>(() => ExecuteAsync(connection,
                "INSERT INTO additions (id, label, extra) VALUES (4, 'explicit null', NULL)"));
            error.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
            error.ConnectionUsable.ShouldBeTrue();
            (await QueryAsync(connection, "SELECT id FROM additions WHERE id = 4")).ShouldBeEmpty();
        }
        else
        {
            await ExecuteAsync(connection, "INSERT INTO additions (id, label, extra) VALUES (4, 'explicit null', NULL)");
            (await QueryAsync(connection, "SELECT extra FROM additions WHERE id = 4")).ShouldHaveSingleItem()[0].ShouldBeNull();
        }

        // Materializing an update must preserve the synthesized trailing value too.
        await ExecuteAsync(connection, "UPDATE additions SET label = 'updated' WHERE id = 1");
        var updated = await QueryAsync(connection, "SELECT label, extra FROM additions WHERE id = 1");
        updated.ShouldHaveSingleItem()[0].ShouldBe("updated");
        updated[0][1].ShouldBe(7);
    }

    /// <summary>An expression default backfills old rows and supplies omitted inserts.</summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: expression defaults execute over the wire")]
    public async Task ExecuteAsync_NonliteralDefault_ShouldBackfillAndInsert()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act
        await ExecuteAsync(connection, "ALTER TABLE additions ADD COLUMN extra INT DEFAULT (1 + 2)");
        await ExecuteAsync(connection, "INSERT INTO additions (id, label) VALUES (3, 'new')");

        // Assert
        (await QueryAsync(connection, "SELECT extra FROM additions ORDER BY id"))
            .Select(row => row[0]).ShouldBe(new object?[] { 3, 3, 3 });
    }

    /// <summary>Invalid literal conversions reject atomically rather than publishing unusable metadata.</summary>
    /// <param name="definition">The invalid column type and literal default.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: invalid literal defaults preserve the populated table")]
    [InlineData("INT DEFAULT 2147483648")]
    [InlineData("INT DEFAULT 'not-an-integer'")]
    [InlineData("VARCHAR(2) DEFAULT 'long'")]
    [InlineData("DECIMAL(3, 1) DEFAULT 99.95")]
    [InlineData("DECIMAL(3, 1) DEFAULT 123.4")]
    [InlineData("DECIMAL DEFAULT 0.00000000000000000000000000001")]
    [InlineData("REAL DEFAULT 1e1000")]
    public async Task ExecuteAsync_InvalidLiteralDefault_ShouldRejectAndLeaveTableUnchanged(string definition)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act / Assert
        var error = await Should.ThrowAsync<SqlClientException>(() => ExecuteAsync(connection,
            $"ALTER TABLE additions ADD COLUMN extra {definition}"));
        error.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        error.Message.ShouldContain("DEFAULT", Case.Sensitive);
        error.Message.ShouldContain("extra", Case.Sensitive);
        error.ConnectionUsable.ShouldBeTrue();
        await AssertUnchangedAsync(connection);
    }

    /// <summary>Numeric defaults round before backfill and precision overflow reaches the client with its evaluation code.</summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: numeric defaults round and precision overflow carries its code")]
    public async Task ExecuteAsync_NumericDefaultBounds_ShouldRoundAndCodePrecisionOverflow()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act
        var error = await Should.ThrowAsync<SqlClientException>(() => ExecuteAsync(connection,
            "ALTER TABLE additions ADD COLUMN extra DECIMAL(3, 1) DEFAULT 99.95"));
        await ExecuteAsync(connection, "ALTER TABLE additions ADD COLUMN extra DECIMAL(3, 1) DEFAULT 12.34");
        await ExecuteAsync(connection, "INSERT INTO additions (id) VALUES (3)");

        // Assert
        error.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        error.Diagnostics.ShouldContain(item => item.Code == "CS02002");
        error.Message.ShouldNotContain("CS02002:", Case.Sensitive);
        error.ConnectionUsable.ShouldBeTrue();
        (await QueryAsync(connection, "SELECT extra FROM additions ORDER BY id"))
            .Select(row => row[0]).ShouldBe(new object?[] { 12.3m, 12.3m, 12.3m });
    }

    /// <summary>A later row's constraint failure leaves both the column and its backing objects unpublished.</summary>
    /// <param name="constraint">A constraint that the second old row violates.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: failed old-row constraints publish no partial change")]
    [InlineData("DEFAULT 7 UNIQUE")]
    [InlineData("DEFAULT 1 CHECK (extra >= id)")]
    public async Task ExecuteAsync_DefaultViolatesConstraint_ShouldRejectAndLeaveTableUnchanged(string constraint)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act / Assert
        var error = await Should.ThrowAsync<SqlClientException>(() => ExecuteAsync(connection,
            $"ALTER TABLE additions ADD COLUMN extra INT {constraint}"));
        error.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(constraint == "DEFAULT 7 UNIQUE" ? "CS03037" : "CS03038");
        error.ConnectionUsable.ShouldBeTrue();
        await AssertUnchangedAsync(connection);

        await ExecuteAsync(connection, "ALTER TABLE additions ADD COLUMN extra INT DEFAULT 7");
        (await QueryAsync(connection, "SELECT extra FROM additions ORDER BY id"))
            .Select(row => row[0]).ShouldBe(new object?[] { 7, 7 });
    }

    /// <summary>Required columns cannot be added to live rows without a nonnull default.</summary>
    /// <param name="defaultClause">The absent or null default.</param>
    [Theory(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: NOT NULL without a usable default rejects atomically")]
    [InlineData("")]
    [InlineData(" DEFAULT NULL")]
    public async Task ExecuteAsync_NotNullWithoutUsableDefault_ShouldRejectAndLeaveTableUnchanged(string defaultClause)
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act / Assert
        var error = await Should.ThrowAsync<SqlClientException>(() => ExecuteAsync(connection,
            $"ALTER TABLE additions ADD COLUMN extra INT NOT NULL{defaultClause}"));
        error.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        error.Message.ShouldContain("extra", Case.Sensitive);
        error.ConnectionUsable.ShouldBeTrue();
        await AssertUnchangedAsync(connection);
    }

    /// <summary>Nullable additions without a value retain null semantics alongside a backfilled sibling.</summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: nullable missing values remain NULL beside literal defaults")]
    public async Task ExecuteAsync_NullableWithoutDefault_ShouldPreserveNullAlongsideBackfilledValue()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act
        await ExecuteAsync(connection, "ALTER TABLE additions ADD COLUMN absent INT");
        await ExecuteAsync(connection, "ALTER TABLE additions ADD COLUMN extra INT DEFAULT 7");
        await ExecuteAsync(connection, "INSERT INTO additions (id) VALUES (3)");

        // Assert
        var rows = await QueryAsync(connection, "SELECT id, label, absent, extra FROM additions ORDER BY id");
        rows.Select(row => row["id"]).ShouldBe(new object?[] { 1, 2, 3 });
        rows.Select(row => row["label"]).ShouldBe(new object?[] { "original", null, null });
        rows.Select(row => row["absent"]).ShouldBe(new object?[] { null, null, null });
        rows.Select(row => row["extra"]).ShouldBe(new object?[] { 7, 7, 7 });
    }

    /// <summary>Backfilled strings retain their text and use the declared collation for scans and index probes.</summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: collated defaults compare consistently before and after indexing")]
    public async Task ExecuteAsync_CollatedStringDefault_ShouldPreserveTextAndCollationOverWire()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);

        // Act
        await ExecuteAsync(connection,
            "ALTER TABLE additions ADD COLUMN extra TEXT COLLATE case_accent_insensitive NOT NULL DEFAULT 'CAFÉ'");
        await ExecuteAsync(connection, "INSERT INTO additions (id, label) VALUES (3, 'new')");

        // Assert: matching is folded, but returned text is not normalized.
        var rows = await QueryAsync(connection, "SELECT id, label, extra FROM additions WHERE extra = 'cafe' ORDER BY id");
        rows.Select(row => row["id"]).ShouldBe(new object?[] { 1, 2, 3 });
        rows.Select(row => row["label"]).ShouldBe(new object?[] { "original", null, "new" });
        rows.Select(row => row["extra"]).ShouldBe(new object?[] { "CAFÉ", "CAFÉ", "CAFÉ" });
        (await QueryAsync(connection, "SELECT id FROM additions WHERE extra = 'cafe' COLLATE binary")).ShouldBeEmpty();

        await ExecuteAsync(connection, "CREATE INDEX ix_additions_extra ON additions (extra)");
        (await QueryAsync(connection, "SELECT id FROM additions WHERE extra = 'cafe' ORDER BY id"))
            .Select(row => row[0]).ShouldBe(new object?[] { 1, 2, 3 });
    }

    /// <summary>ADD COLUMN remains forbidden inside an explicit transaction and rollback preserves the prior table.</summary>
    [Fact(DisplayName = "Cohesion Test [Database.Sql.Client] - ADD COLUMN: explicit transaction restriction preserves schema and rollback")]
    public async Task ExecuteAsync_InsideExplicitTransaction_ShouldRejectWithoutPublishingColumn()
    {
        // Arrange
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(SqlClientTestHarness.Timeout());
        await SeedAsync(connection);
        await ExecuteAsync(connection, "BEGIN");
        await ExecuteAsync(connection, "UPDATE additions SET label = 'uncommitted' WHERE id = 1");

        // Act / Assert
        var error = await Should.ThrowAsync<SqlClientException>(() => ExecuteAsync(connection,
            "ALTER TABLE additions ADD COLUMN extra INT DEFAULT 7"));
        error.Kind.ShouldBe(SqlClientErrorKind.ExecutionFailure);
        error.Diagnostics.ShouldContain(item => item.Code == "CS04003");
        error.Message.ShouldNotContain("CS04003:", Case.Sensitive);
        error.ConnectionUsable.ShouldBeTrue();
        await ExecuteAsync(connection, "ROLLBACK");
        await AssertUnchangedAsync(connection);
        await ExecuteAsync(connection, "ALTER TABLE additions ADD COLUMN extra INT DEFAULT 7");
        (await QueryAsync(connection, "SELECT extra FROM additions ORDER BY id"))
            .Select(row => row[0]).ShouldBe(new object?[] { 7, 7 });
    }

    private static async Task SeedAsync(SqlConnection connection)
    {
        await ExecuteAsync(connection, "CREATE TABLE additions (id INT PRIMARY KEY, label TEXT)");
        await ExecuteAsync(connection, "INSERT INTO additions VALUES (1, 'original'), (2, NULL)");
    }

    private static async Task AssertUnchangedAsync(SqlConnection connection)
    {
        var rows = await QueryAsync(connection, "SELECT * FROM additions ORDER BY id");
        rows.Columns.Select(column => column.Name).ShouldBe(["id", "label"]);
        rows.Select(row => row["id"]).ShouldBe(new object?[] { 1, 2 });
        rows.Select(row => row["label"]).ShouldBe(new object?[] { "original", null });
    }

    private static Task<long> ExecuteAsync(SqlConnection connection, string sql)
        => connection.ExecuteAsync(sql, cancellationToken: SqlClientTestHarness.Timeout()).AsTask();

    private static Task<SqlResultSet> QueryAsync(SqlConnection connection, string sql)
        => connection.QueryAsync(sql, cancellationToken: SqlClientTestHarness.Timeout()).AsTask();
}
