using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.InMemory;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Security;

namespace Assimalign.Cohesion.Database.Sql.Client.Tests;

public sealed class SqlUserWireTests
{
    private const string password = "a test login with spaces";
    private const string newPassword = "a new login with spaces";
    private const string create = "CREATE USER tester WITH PASSWORD @p ROLE ";
    private const string external = "FROM EXTERNAL PROVIDER ISSUER 'org' SUBJECT 'id'";

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - Each statement enforces its minimum database role")]
    [InlineData(DatabaseRole.Reader)]
    [InlineData(DatabaseRole.Writer)]
    [InlineData(DatabaseRole.Owner)]
    public async Task Execute_StatementMatrix_ShouldRespectLoginRole(DatabaseRole role)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var harness = await PasswordServerAsync();
        await using var setup = await SessionAsync(harness, token);
        await setup.ExecuteAsync(create + role, Password(password), token);
        await setup.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY)", cancellationToken: token);
        await setup.ExecuteAsync("INSERT INTO t VALUES (7)", cancellationToken: token);
        await setup.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);
        await using var connection = await harness.Client.ConnectAsync(token);
        const DatabaseRole read = DatabaseRole.Reader, write = DatabaseRole.Writer, own = DatabaseRole.Owner;
        (string Sql, DatabaseRole Required, string? Error)[] cases =
        [
            ("SELEC 1", read, "CS00002"),
            ("INSERT INTO t VALUES (", read, "CS00003"),
            ("SELECT * FROM t", read, null),
            ("SELECT 1 UNION ALL SELECT 2", read, null),
            ("VALUES (1), (2)", read, null),
            ("COPY t TO STDOUT", read, null),
            ("BEGIN", read, null),
            ("SET TRANSACTION ISOLATION LEVEL READ COMMITTED", read, null),
            ("SET CONSTRAINTS ALL DEFERRED", read, null),
            ("SAVEPOINT here", read, null),
            ("INSERT INTO t VALUES (8)", write, null),
            ("UPDATE t SET id=9 WHERE id=7", write, null),
            ("DELETE FROM t WHERE id=9", write, null),
            ("MERGE INTO t USING t AS s ON t.id=s.id WHEN MATCHED THEN DELETE", write, null),
            ("ROLLBACK TO SAVEPOINT here", read, null),
            ("RELEASE SAVEPOINT here", read, null),
            ("SELECT * FROM t FOR UPDATE", write, null),
            ("SELECT nextval('s')", write, null),
            ("CREATE TABLE denied(id INT)", own, "CS04003"),
            ("SELECT id FROM t", read, null),
            ("COMMIT", read, null),
            ("BEGIN", read, null),
            ("ROLLBACK", read, null),
            ("DISCARD ALL", read, null),
            ("EXPLAIN UPDATE t SET id=8", write, null),
            ("EXPLAIN ANALYZE UPDATE t SET id=8", write, "CS05057"),
            ("EXPLAIN SELECT nextval('s')", read, null),
            ("EXPLAIN ANALYZE SELECT nextval('s')", write, null),
            ("SELECT 's'::regclass", read, null),
            ("SELECT nextval('s')", write, null),
            ("SELECT setval('s',20)", write, null),
            ("SELECT NEXT VALUE FOR s", write, null),
            ("COPY (SELECT nextval('s')) TO STDOUT", write, null),
            ("SELECT currval('s')", read, role == read ? "CS04068" : null),
            ("SELECT lastval()", read, role == read ? "CS04069" : null),
            ("CREATE TABLE extra (id INT)", own, null),
            ("ALTER TABLE extra ADD COLUMN n INT", own, null),
            ("CREATE INDEX ix ON extra(n)", own, null),
            ("DROP INDEX ix ON extra", own, null),
            ("DROP TABLE extra", own, null),
            ("CREATE SCHEMA sales", own, null),
            ("DROP SCHEMA sales", own, null),
            ("CREATE VIEW ids AS SELECT id FROM t", own, null),
            ("DROP VIEW ids", own, null),
            ("CREATE DOMAIN sized AS INT", own, null),
            ("DROP DOMAIN sized", own, null),
            ("CREATE TYPE size AS ENUM ('small')", own, null),
            ("ALTER TYPE size ADD VALUE 'large'", own, null),
            ("DROP TYPE size", own, null),
            ("CREATE FUNCTION inc(n INT) RETURNS INT LANGUAGE SQL IMMUTABLE RETURN n+1", own, null),
            ("DROP FUNCTION inc(INT)", own, null),
            ("CREATE SEQUENCE otherseq", own, null),
            ("ALTER SEQUENCE otherseq RESTART WITH 5", own, null),
            ("DROP SEQUENCE otherseq", own, null),
            ("CREATE TABLE snapshot AS SELECT * FROM t", own, null),
            ("TRUNCATE TABLE t", own, null),
            ("CREATE USER other " + external + " ROLE reader", own, null),
            ("ALTER USER other ROLE writer", own, null),
            ("DROP USER other", own, null),
        ];

        // Act / Assert
        foreach (var (sql, required, error) in cases)
        {
            string? expected = role < required ? "CK07106" : error;
            using var stream = new MemoryStream();
            try
            {
                if (sql.StartsWith("COPY", StringComparison.Ordinal))
                {
                    (await connection.CopyToAsync(sql, stream, token)).ShouldBe(1L, sql);
                }
                else { await connection.ExecuteAsync(sql, cancellationToken: token); }
                expected.ShouldBeNull(sql);
                if (sql == "ALTER USER other ROLE writer")
                {
                    var users = await connection.QueryAsync("SELECT ROLE FROM COHESION_SCHEMA.USERS WHERE USER_NAME='other'",
                        cancellationToken: token);
                    users.Single()[0].ShouldBe("WRITER");
                }
            }
            catch (SqlClientException failure)
            {
                failure.ConnectionUsable.ShouldBeTrue(sql);
                failure.Diagnostics.First().Code.ShouldBe(expected, sql + " " + failure.Message);
                if (expected is "CS00002" or "CS00003") { failure.Code.ShouldBe(ProtocolErrorCode.ParseFailure, sql); }
                if (expected == "CK07106") { failure.Message.ShouldContain($"role {required}"); }
                stream.Length.ShouldBe(0L);
            }
        }
        var rows = await connection.QueryAsync("SELECT id FROM t", cancellationToken: token);
        if (role == own) { rows.ShouldBeEmpty(); }
        else
        {
            rows.Single()[0].ShouldBe(7);
            (await connection.QueryAsync("SELECT TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME IN ('denied','extra','snapshot')",
                cancellationToken: token)).ShouldBeEmpty();
        }
        await using var check = (DatabaseResultSet)await setup.ExecuteAsync("SELECT nextval('s')", cancellationToken: token);
        await foreach (var row in check.GetRowsAsync(token)) { row.GetValue(0).ShouldBe(role == read ? 1L : 23L); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - User scans and sequence writes enforce permissions in every root")]
    [InlineData("SELECT USER_NAME FROM COHESION_SCHEMA.USERS", "SELECT nextval('s')")]
    [InlineData("SELECT u.USER_NAME FROM t CROSS JOIN COHESION_SCHEMA.USERS u", "SELECT nextval('s') FROM t x CROSS JOIN t y")]
    [InlineData("SELECT ROLE, COUNT(*) FROM COHESION_SCHEMA.USERS GROUP BY ROLE", "SELECT nextval('s'), COUNT(*) FROM t GROUP BY id")]
    [InlineData("SELECT ROLE, COUNT(*) FROM COHESION_SCHEMA.USERS GROUP BY GROUPING SETS ((ROLE), ())",
        "SELECT nextval('s'), COUNT(*) FROM t GROUP BY GROUPING SETS ((id), ())")]
    [InlineData("SELECT USER_NAME, ROW_NUMBER() OVER (ORDER BY USER_NAME) FROM COHESION_SCHEMA.USERS",
        "SELECT nextval('s'), ROW_NUMBER() OVER (ORDER BY id) FROM t")]
    [InlineData("SELECT USER_NAME FROM COHESION_SCHEMA.USERS UNION ALL SELECT 'other'", "SELECT nextval('s') UNION ALL SELECT 2")]
    [InlineData("WITH RECURSIVE r(n) AS (SELECT 1 FROM COHESION_SCHEMA.USERS UNION ALL SELECT n+1 FROM r WHERE n<2) SELECT n FROM r",
        "WITH RECURSIVE r(n) AS (SELECT nextval('s') UNION ALL SELECT n+1 FROM r WHERE n<2) SELECT n FROM r")]
    [InlineData("SELECT 1 WHERE EXISTS (SELECT 1 FROM COHESION_SCHEMA.USERS)", "SELECT 1 WHERE EXISTS (SELECT 1 FROM t WHERE nextval('s')>0)")]
    [InlineData("INSERT INTO sink SELECT 1 FROM COHESION_SCHEMA.USERS", "INSERT INTO sink SELECT nextval('s')", true)]
    [InlineData("MERGE INTO sink USING (SELECT 1 AS n FROM COHESION_SCHEMA.USERS) x ON sink.n=x.n WHEN NOT MATCHED THEN INSERT VALUES(x.n)",
        "MERGE INTO sink USING (SELECT nextval('s') AS n) x ON sink.n=x.n WHEN NOT MATCHED THEN INSERT VALUES(x.n)", true)]
    [InlineData("SELECT n FROM names()", "SELECT n FROM echo_value(nextval('s'))")]
    public async Task Execute_ProtectedOperations_ShouldCheckEachRoot(string users, string sequence, bool write = false)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        await using var harness = await PasswordServerAsync();
        await using var setup = await SessionAsync(harness, token);
        await setup.ExecuteAsync(create + "reader", Password(password), token);
        await setup.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);
        await setup.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
        await setup.ExecuteAsync("INSERT INTO t VALUES (1)", cancellationToken: token);
        await setup.ExecuteAsync("CREATE TABLE sink(n BIGINT)", cancellationToken: token);
        if (users.Contains("names()", StringComparison.Ordinal))
        {
            await setup.ExecuteAsync("CREATE FUNCTION names() RETURNS TABLE(n TEXT) LANGUAGE SQL STABLE " +
                "BEGIN ATOMIC SELECT USER_NAME FROM COHESION_SCHEMA.USERS; END", cancellationToken: token);
            await setup.ExecuteAsync("CREATE FUNCTION echo_value(p BIGINT) RETURNS TABLE(n BIGINT) LANGUAGE SQL STABLE " +
                "BEGIN ATOMIC SELECT p; END", cancellationToken: token);
        }

        // Act
        await using var reader = await harness.Client.ConnectAsync(token);
        await reader.ExecuteAsync("BEGIN", cancellationToken: token);
        await DeniedAsync(reader, users, write ? DatabaseRole.Writer : DatabaseRole.Owner);
        await DeniedAsync(reader, sequence, DatabaseRole.Writer);
        await reader.ExecuteAsync("COMMIT", cancellationToken: token);

        // Assert
        (await reader.QueryAsync("SELECT * FROM sink", cancellationToken: token)).ShouldBeEmpty();
        await using var check = (DatabaseResultSet)await setup.ExecuteAsync("SELECT nextval('s')", cancellationToken: token);
        await foreach (var row in check.GetRowsAsync(token)) { row.GetValue(0).ShouldBe(1L); }

        // A reader stops at a DML root. Reach its protected source under a writer login too.
        if (write)
        {
            await setup.ExecuteAsync("ALTER USER tester ROLE writer", cancellationToken: token);
            await using var writer = await harness.Client.ConnectAsync(token);
            await DeniedAsync(writer, users, DatabaseRole.Owner);
            (await writer.ExecuteAsync(sequence, cancellationToken: token)).ShouldBe(1L);
        }

        async Task DeniedAsync(SqlConnection connection, string sql, DatabaseRole required)
        {
            var error = await Should.ThrowAsync<SqlClientException>(async () => await connection.ExecuteAsync(sql, cancellationToken: token));
            error.Diagnostics.First().Code.ShouldBe("CK07106", sql + " " + error.Message);
            error.Message.ShouldContain($"role {required}", Case.Sensitive, sql);
            error.ConnectionUsable.ShouldBeTrue();
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Client] - USERS enforces ownership at every read and preserves a writer's transaction")]
    public async Task Query_ProtectedUserRows_ShouldCheckNestedReads()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        await using var harness = await PasswordServerAsync();
        await using var setup = await SessionAsync(harness, token);
        await setup.ExecuteAsync(create + "writer", Password(password), token);
        await setup.ExecuteAsync("CREATE VIEW names AS SELECT USER_NAME FROM COHESION_SCHEMA.USERS", cancellationToken: token);
        await setup.ExecuteAsync("CREATE TABLE seen(n TEXT)", cancellationToken: token);
        await using var writer = await harness.Client.ConnectAsync(token);
        await writer.ExecuteAsync("BEGIN", cancellationToken: token);
        await writer.ExecuteAsync("INSERT INTO seen VALUES ('prior')", cancellationToken: token);

        // Act / Assert
        foreach (string sql in new[]
        {
            "SELECT * FROM COHESION_SCHEMA.USERS",
            "SELECT * FROM names",
            "SELECT (SELECT USER_NAME FROM COHESION_SCHEMA.USERS)",
            "INSERT INTO seen SELECT USER_NAME FROM COHESION_SCHEMA.USERS",
            "SELECT u.USER_NAME FROM COHESION_SCHEMA.USERS u JOIN seen s ON u.USER_NAME=s.n",
        })
        {
            var failure = await Should.ThrowAsync<SqlClientException>(async () => await writer.ExecuteAsync(sql, cancellationToken: token));
            failure.Diagnostics.First().Code.ShouldBe("CK07106", sql + " " + failure.Message);
        }
        await writer.ExecuteAsync("INSERT INTO seen VALUES ('later')", cancellationToken: token);
        await writer.ExecuteAsync("COMMIT", cancellationToken: token);
        (await writer.QueryAsync("SELECT n FROM seen ORDER BY n", cancellationToken: token))
            .Select(row => row[0]).ShouldBe(["later", "prior"]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql.Client] - A changed password login ends both connections and rolls back")]
    [InlineData("role")]
    [InlineData("password")]
    [InlineData("drop")]
    [InlineData("recreate")]
    public async Task Request_ChangedLogin_ShouldCloseStaleSessions(string change)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var harness = await PasswordServerAsync();
        await using var setup = await SessionAsync(harness, token);
        await setup.ExecuteAsync(create + "writer", Password(password), token);
        await setup.ExecuteAsync("CREATE USER admin WITH PASSWORD @p ROLE owner", Password(password), token);
        await setup.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY)", cancellationToken: token);
        var listener = (InMemoryConnectionListener)harness.Listener;
        await using var client = SqlClient.Create(new SqlClientOptions
        {
            Settings = new DatabaseConnectionSettings
            {
                Database = "app", Principal = "admin", Password = password, EndPoint = listener.EndPoint,
            },
            ConnectionFactory = listener.CreateFactory(),
        });
        await using var admin = await client.ConnectAsync(token);
        await using (var first = await harness.Client.ConnectAsync(token))
        await using (var second = await harness.Client.ConnectAsync(token))
        {
            await first.ExecuteAsync("BEGIN", cancellationToken: token);
            await first.ExecuteAsync("INSERT INTO t VALUES(1)", cancellationToken: token);
            await admin.ExecuteAsync("CREATE USER unrelated " + external + " ROLE reader", cancellationToken: token);
            (await first.QueryAsync("SELECT * FROM t", cancellationToken: token)).Single()[0].ShouldBe(1);
            (await second.QueryAsync("SELECT * FROM t", cancellationToken: token)).ShouldBeEmpty();

            // Act
            string sql = change switch
            {
                "role" => "ALTER USER tester ROLE reader",
                "password" => "ALTER USER tester WITH PASSWORD @p",
                _ => "DROP USER tester",
            };
            await admin.ExecuteAsync(sql, Password(newPassword), token);
            if (change == "recreate") { await admin.ExecuteAsync(create + "writer", Password(password), token); }
            var execute = await Should.ThrowAsync<SqlClientException>(async () => await first.ExecuteAsync("COMMIT", cancellationToken: token));
            var copy = await Should.ThrowAsync<SqlClientException>(async () => await second.CopyToAsync("COPY t TO STDOUT", Stream.Null, token));

            // Assert
            foreach (var failure in new[] { execute, copy })
            {
                failure.Code.ShouldBe(ProtocolErrorCode.NotAuthorized);
                failure.Diagnostics.First().Code.ShouldBe("CK07110");
                failure.Message.ShouldContain("connect again");
                failure.ConnectionUsable.ShouldBeFalse();
            }
        }

        // The old transaction releases its key, and the pool must authenticate a fresh lease.
        await admin.ExecuteAsync("INSERT INTO t VALUES (1)", cancellationToken: token);
        if (change is "password" or "drop")
        {
            var login = await Should.ThrowAsync<SqlClientException>(async () => await harness.Client.ConnectAsync(token));
            login.Code.ShouldBe(ProtocolErrorCode.AuthenticationFailed);
        }
        else
        {
            await using var fresh = await harness.Client.ConnectAsync(token);
            (await fresh.QueryAsync("SELECT * FROM t", cancellationToken: token)).Single()[0].ShouldBe(1);
            if (change == "role")
            {
                var denial = await Should.ThrowAsync<SqlClientException>(async () => await fresh.ExecuteAsync("DELETE FROM t", cancellationToken: token));
                denial.Diagnostics.First().Code.ShouldBe("CK07106");
            }
            else { (await fresh.ExecuteAsync("DELETE FROM t", cancellationToken: token)).ShouldBe(1L); }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Client] - An external caller keeps the highest role until its grants change")]
    public async Task Request_ChangedGroup_ShouldRecheckExternalLogin()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        await using var harness = await SqlClientTestHarness.StartAsync(options => options.Authenticator = new ExternalLogin());
        await using var setup = await SessionAsync(harness, token);
        await setup.ExecuteAsync("CREATE USER person " + external + " ROLE reader", cancellationToken: token);
        await setup.ExecuteAsync("CREATE USER team FROM EXTERNAL PROVIDER ISSUER 'org' GROUP 'g' ROLE owner", cancellationToken: token);
        await using var caller = await harness.Client.ConnectAsync(token);

        // Act
        await setup.ExecuteAsync("ALTER USER person ROLE writer", cancellationToken: token);
        await caller.ExecuteAsync("CREATE TABLE owned(id INT)", cancellationToken: token);
        await setup.ExecuteAsync("DROP USER team", cancellationToken: token);
        var failure = await Should.ThrowAsync<SqlClientException>(async () => await caller.ExecuteAsync("DROP TABLE owned", cancellationToken: token));

        // Assert
        failure.Code.ShouldBe(ProtocolErrorCode.NotAuthorized);
        failure.Diagnostics.First().Code.ShouldBe("CK07110");
    }

    [Fact(DisplayName = "Cohesion Test [Sql.Client] - AllowAll admits user DDL and diagnostics omit passwords")]
    public async Task Execute_AllowAll_ShouldKeepPasswordsOutOfFailures()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        var token = timeout.Token;
        await using var harness = await SqlClientTestHarness.StartAsync();
        await using var connection = await harness.Client.ConnectAsync(token);
        const string secret = "distinctiveSecretText";
        await connection.ExecuteAsync($"CREATE USER app WITH PASSWORD '{secret}' ROLE owner", cancellationToken: token);

        // Act / Assert
        foreach (var text in new[] { secret, "'" + secret, "@" + secret, "'" + secret + "' " + secret })
        {
            var failure = await Should.ThrowAsync<SqlClientException>(async () =>
                await connection.ExecuteAsync("ALTER USER app WITH PASSWORD " + text, cancellationToken: token));
            failure.ToString().ShouldNotContain(secret);
            failure.Diagnostics.ShouldNotContain(d => d.Message!.Contains(secret, StringComparison.Ordinal));
        }

        await connection.ExecuteAsync("DROP USER app", cancellationToken: token);
    }

    private static Task<SqlClientTestHarness> PasswordServerAsync()
        => SqlClientTestHarness.StartAsync(options => options.AcceptPasswords = true, settings =>
        {
            settings.Password = password;
            settings.MaxPoolSize = 2;
        });

    private static Dictionary<string, object?> Password(string text) => new() { ["p"] = text };

    private static async Task<SqlDatabaseSession> SessionAsync(SqlClientTestHarness harness, CancellationToken token)
        => await (await harness.Engine.OpenDatabaseAsync("app", token)).CreateSessionAsync(token);

    private sealed class ExternalLogin : DatabaseAuthenticator
    {
        protected override ValueTask<ClaimsPrincipal?> AuthenticateCoreAsync(string database, string principal,
            ReadOnlyMemory<byte> evidence, CancellationToken cancellationToken)
            => ValueTask.FromResult<ClaimsPrincipal?>(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "id", null, "org"), new Claim("groups", "g", null, "org")], "Test")));
    }
}
