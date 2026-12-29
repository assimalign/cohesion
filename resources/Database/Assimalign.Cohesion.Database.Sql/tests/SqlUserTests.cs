using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Language;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(SqlTimingCollection.Name)]
public sealed class SqlUserTests
{
    private const string password = "the first test password";
    private const string nextPassword = "the second test password";
    private const string subject = " FROM EXTERNAL PROVIDER ISSUER 'org' SUBJECT 'id' ROLE reader";
    private const string group = " FROM EXTERNAL PROVIDER ISSUER 'org' GROUP 'id' ROLE writer";

    [Fact(DisplayName = "Cohesion Test [Sql] - Every concrete statement has a reviewed role")]
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Test-only enumeration of the complete grammar assembly.")]
    [UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Test-only root type checks need no constructor or members.")]
    public void Of_AllStatementTypes_ShouldHaveReviewedRoles()
    {
        // Arrange
        Type[] readers = [typeof(SqlSelectExpression), typeof(SqlSetOperationExpression), typeof(SqlCopyToExpression), typeof(SqlTransactionExpression)];
        Type[] writers = [typeof(SqlInsertExpression), typeof(SqlUpdateExpression), typeof(SqlDeleteExpression), typeof(SqlMergeExpression)];
        Type[] owners =
        [
            typeof(SqlQueryExpression), typeof(SqlTruncateExpression), typeof(SqlCreateTableAsExpression),
            typeof(SqlCreateTableExpression), typeof(SqlAlterTableExpression), typeof(SqlDropTableExpression),
            typeof(SqlCreateIndexExpression), typeof(SqlDropIndexExpression), typeof(SqlCreateSchemaExpression),
            typeof(SqlDropSchemaExpression), typeof(SqlCreateFunctionExpression), typeof(SqlDropFunctionExpression),
            typeof(SqlCreateDomainExpression), typeof(SqlDropDomainExpression), typeof(SqlCreateEnumExpression),
            typeof(SqlAlterEnumExpression), typeof(SqlDropTypeExpression), typeof(SqlCreateViewExpression),
            typeof(SqlDropViewExpression), typeof(SqlCreateSequenceExpression), typeof(SqlAlterSequenceExpression),
            typeof(SqlDropSequenceExpression), typeof(SqlCreateUserExpression), typeof(SqlAlterUserExpression), typeof(SqlDropUserExpression),
        ];

        // Act / Assert
        var root = typeof(SqlQueryExpression);
        var actual = root.Assembly.GetTypes().Where(type => root.IsAssignableFrom(type) && !type.IsAbstract);
        actual.ShouldBe([.. readers, .. writers, .. owners, typeof(SqlExplainExpression)], ignoreOrder: true);
        foreach (var type in actual)
        {
            var statement = type == typeof(SqlExplainExpression) ? SqlQueryRequest.FromSql("EXPLAIN SELECT 1").Statement.SqlExpression
                : (SqlQueryExpression)RuntimeHelpers.GetUninitializedObject(type);
            var expected = readers.Contains(type) || type == typeof(SqlExplainExpression) ? DatabaseRole.Reader
                : writers.Contains(type) ? DatabaseRole.Writer : DatabaseRole.Owner;
            SqlStatementRole.Of(statement).ShouldBe(expected, type.Name);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Typed execution checks the role before touching the transaction")]
    public async Task Execute_TypedRequest_ShouldCheckBeforeEffects()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("typed", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE TABLE t(id INT)", cancellationToken: token);
        await session.ExecuteAsync("BEGIN", cancellationToken: token);
        session.RequireRole = role =>
        {
            if (role > DatabaseRole.Reader) { throw new UnauthorizedAccessException(); }
        };

        // Act
        var request = SqlQueryRequest.FromSql("INSERT INTO t VALUES(1)");
        await Should.ThrowAsync<UnauthorizedAccessException>(async () => await session.ExecuteAsync(request, token));

        // Assert
        (await session.ExecuteAsync("SET TRANSACTION ISOLATION LEVEL READ COMMITTED", cancellationToken: token))
            .Status.ShouldBe(DatabaseResultStatus.Success);
        (await RowsAsync(session, "SELECT id FROM t", token)).ShouldBeEmpty();
        await session.ExecuteAsync("COMMIT", cancellationToken: token);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A typed parse error precedes permission checks")]
    [InlineData("SELEC 1", "CS00002")]
    [InlineData("INSERT INTO t VALUES (", "CS00003")]
    public async Task Execute_InvalidTypedRequest_ShouldKeepParseError(string sql, string code)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("invalid-typed", new());
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        var checks = new List<DatabaseRole>();
        session.RequireRole = checks.Add;
        var request = new SqlQueryRequest((SqlQueryStatement)new SqlQueryParser().Parse(sql));

        // Act
        var error = await Should.ThrowAsync<DatabaseParseException>(async () => await session.ExecuteAsync(request, token));

        // Assert
        error.Diagnostics.First().Code.ShouldBe(code);
        checks.ShouldBeEmpty();
        (await RowsAsync(session, "SELECT 1", token)).Single()[0].ShouldBe(1);
        checks.ShouldBe([DatabaseRole.Reader]);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A protected operation requires a session even when called below the session API")]
    [InlineData("SELECT USER_NAME FROM COHESION_SCHEMA.USERS")]
    [InlineData("SELECT nextval('s')")]
    public async Task Execute_NoSession_ShouldRefuseProtectedOperations(string sql)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("missing-session", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE SEQUENCE s", cancellationToken: token);
        await using var transaction = await session.BeginTransactionAsync(token);
        var executor = new SqlQueryExecutor(database.DataStorage, database.Catalog, database.IndexManager, database.Definitions);
        var scope = new SqlStatementContext(transaction.Context, database.Coordinator);

        // Act
        var failure = await Should.ThrowAsync<DatabaseException>(() => executor.ExecuteAsync(SqlQueryRequest.FromSql(sql), scope, token));

        // Assert
        failure.Diagnostics.First().Code.ShouldBe("CS05060");
        failure.Diagnostics.First().Message!.ShouldContain("database session");
        await transaction.RollbackAsync(token);
        (await RowsAsync(session, "SELECT nextval('s')", token)).Single()[0].ShouldBe(1L);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Authorization preserves membership spill eligibility for each operator")]
    public async Task Execute_MembershipInView_ShouldKeepSpillEligibility()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var builder = SqlDatabaseEngine.CreateBuilder("membership-roles");
            builder.Options.RootPath = root;
            builder.Options.StatementMemoryBudget = 1024 * 1024;
            builder.Options.StatementTempSpaceQuota = 64 * 1024 * 1024;
            await using var engine = await builder.BuildAsync(token);
            engine.TempSpace.ShouldNotBeNull();
            await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
            await session.ExecuteAsync("CREATE TABLE t(id INT, a INT, s TEXT)", cancellationToken: token);
            await session.ExecuteAsync("CREATE TABLE n(id INT PRIMARY KEY)", cancellationToken: token);
            await session.ExecuteAsync("INSERT INTO n VALUES (1)", cancellationToken: token);
            for (int start = 0; start < 20000; start += 500)
            {
                var rows = Enumerable.Range(start, 500).Select(i => $"({i},{i % 2},'s{i}')");
                await session.ExecuteAsync("INSERT INTO t VALUES " + string.Join(',', rows), cancellationToken: token);
            }
            const string body = "SELECT id, a FROM t WHERE s IN (SELECT s FROM t) AND id < 4";
            await session.ExecuteAsync("CREATE VIEW v AS " + body, cancellationToken: token);
            var checks = new List<DatabaseRole>();
            session.RequireRole = checks.Add;

            // Act
            var accepted = new List<string>();
            foreach (var source in new[] { "v", "(" + body + ") AS v" })
            {
                foreach (string sql in new[]
                {
                    $"SELECT a, COUNT(*) FROM {source} GROUP BY GROUPING SETS ((a), ())",
                    $"SELECT a, COUNT(*) FROM {source} GROUP BY CUBE(a)",
                    $"SELECT n.id FROM n JOIN {source} ON v.id=n.id FOR UPDATE OF n",
                })
                {
                    try
                    {
                        var rows = await RowsAsync(session, sql, token);
                        rows.ShouldHaveSingleItem().ShouldBe([1]);
                        accepted.Add(sql);
                    }
                    catch (DatabaseException error) { error.Diagnostics.First().Code.ShouldBe("CS05067", sql); }
                }
            }

            // Assert
            // LockRows permits the same membership runs as its input SELECT.
            accepted.ShouldBe(["SELECT n.id FROM n JOIN v ON v.id=n.id FOR UPDATE OF n",
                $"SELECT n.id FROM n JOIN ({body}) AS v ON v.id=n.id FOR UPDATE OF n"]);
            checks.ShouldBe([DatabaseRole.Reader, DatabaseRole.Reader, DatabaseRole.Writer,
                DatabaseRole.Reader, DatabaseRole.Reader, DatabaseRole.Writer]);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - User DDL respects guards and name casing and returns ordered public metadata")]
    public async Task Execute_UserChanges_ShouldExposeOnlyPublicMetadata()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("users", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        const string create = "CREATE USER \"Case Name\" WITH PASSWORD @Secret ROLE writer";
        var values = new Dictionary<string, object?> { ["Secret"] = password };

        // Act
        await session.ExecuteAsync(SqlQueryRequest.FromSql(create, values), token);
        await session.ExecuteAsync("CREATE USER IF NOT EXISTS \"CASE NAME\"" + subject, cancellationToken: token);
        await session.ExecuteAsync("CREATE USER a" + subject, cancellationToken: token);
        await session.ExecuteAsync("CREATE USER b" + group, cancellationToken: token);
        await session.ExecuteAsync("CREATE USER c FROM EXTERNAL PROVIDER ISSUER 'Org' GROUP 'id' ROLE owner", cancellationToken: token);
        await session.ExecuteAsync("DROP USER C", cancellationToken: token);
        await session.ExecuteAsync("DROP USER IF EXISTS c", cancellationToken: token);
        await session.ExecuteAsync("ALTER USER a ROLE owner", cancellationToken: token);

        // Assert
        var users = await RowsAsync(session, "SELECT * FROM COHESION_SCHEMA.USERS", token);
        users.Select(row => row[0]).ShouldBe(["a", "b", "Case Name"]);
        users.ShouldContain(row => row.SequenceEqual(new object?[] { "Case Name", "WRITER", "PASSWORD", null, null, null, "NO" }));
        users.ShouldContain(row => row.SequenceEqual(new object?[] { "a", "OWNER", "SUBJECT", "org", "id", null, "NO" }));
        users.ShouldContain(row => row.SequenceEqual(new object?[] { "b", "WRITER", "GROUP", "org", null, "id", "NO" }));
        database.Principals.Current.Find("case name")!.Password!.Matches(password).ShouldBeTrue();
        values["Secret"] = nextPassword;
        await session.ExecuteAsync("ALTER USER \"case name\" WITH PASSWORD @Secret ROLE reader", values, token);
        var changed = database.Principals.Current.Find("case name")!;
        changed.Password!.Matches(nextPassword).ShouldBeTrue();
        changed.Role.ShouldBe(DatabaseRole.Reader);
    }

    public static TheoryData<string, string, string> Refusals => new()
    {
        { "CREATE USER \" \"" + subject, "CS03091", "128" },
        { "ALTER USER \"" + new string('x', 129) + "\" ROLE owner", "CS03091", "128" },
        { "DROP USER \" \"", "CS03091", "128" },
        { "CREATE USER tiny WITH PASSWORD 'short' ROLE owner", "CS03091", "15" },
        { "ALTER USER b WITH PASSWORD 'short'", "CS03091", "15" },
        { "CREATE USER c FROM EXTERNAL PROVIDER ISSUER '' GROUP 'g' ROLE reader", "CS03091", "issuer" },
        { "CREATE USER c FROM EXTERNAL PROVIDER ISSUER 'org' SUBJECT ' ' ROLE reader", "CS03091", "subject" },
        { "CREATE USER c FROM EXTERNAL PROVIDER ISSUER 'org' GROUP '' ROLE reader", "CS03091", "group" },
        { "CREATE USER A" + group, "CS03092", "'A'" },
        { "CREATE USER c" + group, "CS03093", "'c'" },
        { "CREATE USER IF NOT EXISTS c" + subject, "CS03093", "'c'" },
        { "ALTER USER absent ROLE owner", "CS03094", "'absent'" },
        { "DROP USER absent", "CS03094", "'absent'" },
        { "ALTER USER a WITH PASSWORD @p", "CS03096", "'a'" },
        { "ALTER USER b WITH PASSWORD @p ROLE reader", "CS03096", "'b'" },
    };

    [Theory(DisplayName = "Cohesion Test [Sql] - Refused user DDL identifies the broken rule or the user")]
    [MemberData(nameof(Refusals))]
    public async Task Execute_RefusedUserChange_ShouldIdentifyRuleOrName(string sql, string code, string detail)
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("user-errors", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE USER a" + subject, cancellationToken: token);
        await session.ExecuteAsync("CREATE USER b" + group, cancellationToken: token);
        var before = database.Principals.Current;
        var values = new Dictionary<string, object?> { ["p"] = password };

        // Act
        var message = await RefusedAsync(session, sql, code, token, values);

        // Assert
        message.ShouldContain(detail, Case.Sensitive);
        database.Principals.Current.ShouldBeSameAs(before);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - User DDL refuses explicit transactions and declared scripts")]
    public async Task Execute_TransactionOrScript_ShouldRefuseUserChanges()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("boundaries", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        await session.ExecuteAsync("CREATE USER a" + subject, cancellationToken: token);
        await session.ExecuteAsync("BEGIN", cancellationToken: token);

        // Act / Assert
        foreach (string sql in new[] { "CREATE USER b" + group, "ALTER USER a ROLE owner", "DROP USER a" })
        {
            var refused = await session.ExecuteAsync(sql, cancellationToken: token);
            refused.Diagnostics.First().Code.ShouldBe("CS04003");
            var builder = SqlDatabaseEngine.CreateBuilder("script").AddDatabase("db", db => db.Script("users", sql));
            var error = await Should.ThrowAsync<DatabaseException>(async () => await builder.BuildAsync(token));
            error.Diagnostics.First().Code.ShouldBe("CS03204");
        }
        await session.ExecuteAsync("COMMIT", cancellationToken: token);
        database.Principals.Current.Entries.Count.ShouldBe(1);
        database.Principals.Current.Find("a")!.Role.ShouldBe(DatabaseRole.Reader);
        database.DataStorage.TakeOffline(StorageOfflineCause.CheckpointFailures, "Checkpoint failed.", new IOException()).ShouldBeTrue();
        await RefusedAsync(session, "DROP USER a", "CS04004", token);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Invalid passwords, tokens and parameters never reach errors, plans or events")]
    public async Task Execute_PasswordFailures_ShouldOmitSecrets()
    {
        // Arrange
        var token = CancellationToken.None;
        await using var engine = SqlDatabaseEngine.Create("redaction", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var session = await database.CreateSessionAsync(token);
        using var recorder = new EventSourceRecorder(SqlDatabaseEventSource.Log, EventLevel.Verbose);
        const string secret = "NeVerExpose";
        const string digits = "9876543210123456789";
        const string prefix = "CREATE USER app WITH PASSWORD ";

        // Act / Assert
        foreach (string value in new[]
        {
            secret, "'" + secret, "'" + secret + "'", "@" + secret, "\"" + secret + "\"", "@" + secret + " extra",
            digits, digits + "e+", "$" + secret, "'" + secret + "' " + secret, "!" + secret,
        })
        {
            foreach (string sql in new[] { prefix + value + " ROLE owner", "ALTER USER app WITH PASSWORD " + value })
            {
                var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, cancellationToken: token));
                Check(error.ToString());
                foreach (var diagnostic in error.Diagnostics) { Check(diagnostic.Message!); }
            }
        }
        foreach (var (sql, op) in new[]
        {
            (prefix + "'" + password + "' ROLE reader", "CreateUser"),
            ("ALTER USER app WITH PASSWORD @missing ROLE owner", "AlterUser"), ("DROP USER app", "DropUser"),
        })
        {
            var row = (await RowsAsync(session, "EXPLAIN " + sql, token)).ShouldHaveSingleItem();
            row[2].ShouldBe(op);
            row[3].ShouldBe("app");
            row[5].ShouldBeNull();
            Check(string.Join(" ", row));
        }
        database.Principals.Current.Entries.ShouldBeEmpty();
        recorder.Events.ShouldNotBeEmpty();
        foreach (var item in recorder.Events.SelectMany(e => e.Payload!).OfType<string>()) { Check(item); }

        static void Check(string value)
        {
            value.ShouldNotContain(secret);
            value.ShouldNotContain(digits);
            value.ShouldNotContain(password);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Only one concurrent creation wins alongside ordinary writers")]
    public async Task Execute_ConcurrentUsersAndData_ShouldSerializeChanges()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        await using var engine = SqlDatabaseEngine.Create("concurrent", new());
        var database = await engine.CreateDatabaseAsync("db", token);
        await using var setup = await database.CreateSessionAsync(token);
        await setup.ExecuteAsync("CREATE TABLE t(id INT PRIMARY KEY)", cancellationToken: token);
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<string> CreateAsync(string origin)
        {
            await using var session = await database.CreateSessionAsync(token);
            await gate.Task.WaitAsync(token);
            try
            {
                await session.ExecuteAsync("CREATE USER same" + origin, cancellationToken: token);
                return "won";
            }
            catch (DatabaseException failure) { return failure.Diagnostics.First().Code!; }
        }
        async Task WriteAsync(int writer)
        {
            await using var session = await database.CreateSessionAsync(token);
            await gate.Task.WaitAsync(token);
            for (int i = 0; i < 40; i++)
            {
                string sql = writer == 0 ? $"INSERT INTO t VALUES ({i})"
                    : $"CREATE USER u{writer}_{i} FROM EXTERNAL PROVIDER ISSUER 'org' GROUP '{writer}_{i}' ROLE reader";
                await session.ExecuteAsync(sql, cancellationToken: token);
            }
        }

        // Act
        var race = Task.WhenAll(CreateAsync(subject), CreateAsync(group));
        var writers = Task.WhenAll(WriteAsync(0), WriteAsync(1), WriteAsync(2));
        gate.SetResult();
        await Task.WhenAll(race, writers);

        // Assert
        (await race).ShouldBe(["won", "CS03092"], ignoreOrder: true);
        await setup.DisposeAsync();
        await database.DisposeAsync();
        await using var reopened = await (await engine.OpenDatabaseAsync("db", token)).CreateSessionAsync(token);
        (await RowsAsync(reopened, "SELECT * FROM COHESION_SCHEMA.USERS", token)).Count.ShouldBe(81);
        (await RowsAsync(reopened, "SELECT id FROM t", token)).Count.ShouldBe(40);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Declarations protect their users in both modes and SQL can take over retired names")]
    public async Task Build_StoredUsers_ShouldHonorCurrentDeclarations()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        string root = Directory.CreateTempSubdirectory().FullName;
        SqlDatabaseEngineBuilder Builder()
        {
            var builder = SqlDatabaseEngine.CreateBuilder("user-restart");
            builder.Options.RootPath = root;
            return builder;
        }
        try
        {
            await using (var seed = await Builder().AddDatabase("db", db =>
            {
                db.AddPrincipal("retired", DatabaseRole.Reader, p => p.FromExternal("org", "retired"));
                db.AddPrincipal("gone", DatabaseRole.Reader, p => p.FromExternal("org", "gone"));
            }).BuildAsync(token))
            {
                await using var session = await (await seed.OpenDatabaseAsync("db", token)).CreateSessionAsync(token);
                await session.ExecuteAsync("CREATE USER app" + subject, cancellationToken: token);
                await session.ExecuteAsync("CREATE USER team" + group, cancellationToken: token);
                await session.ExecuteAsync("CREATE USER login WITH PASSWORD '" + password + "' ROLE writer", cancellationToken: token);
            }
            using var recorder = new EventSourceRecorder(EventSource.GetSources()
                .Single(source => source.Name == "Assimalign.Cohesion.Database"), EventLevel.Warning);

            // Act
            await using (var second = await Builder().AddDatabase("db").BuildAsync(token))
            {
                var database = await second.OpenDatabaseAsync("db", token);
                database.Principals.Current.Find("login")!.Password!.Matches(password).ShouldBeTrue();
                await using var session = await database.CreateSessionAsync(token);
                await session.ExecuteAsync("ALTER USER retired ROLE writer", cancellationToken: token);
                await session.ExecuteAsync("DROP USER gone", cancellationToken: token);
            }
            foreach (var mode in new[] { SqlProvisioningMode.Apply, SqlProvisioningMode.Verify })
            {
                await using var engine = await Builder().AddDatabase("db", db =>
                {
                    db.Provisioning = mode;
                    db.AddPrincipal("app", DatabaseRole.Reader, p => p.FromExternal("org", "id"));
                    db.AddPrincipal("newTeam", DatabaseRole.Owner, p => p.FromExternalGroup("org", "id"));
                }).BuildAsync(token);
                var original = await engine.OpenDatabaseAsync("db", token);
                await original.DisposeAsync();
                var reopened = await engine.OpenDatabaseAsync("db", token);
                await using var session = await reopened.CreateSessionAsync(token);

                // Assert
                reopened.Principals.Current.Find("app")!.ManagedAtRuntime.ShouldBeFalse();
                reopened.Principals.Current.Find("team").ShouldBeNull();
                reopened.Principals.Current.Find("retired")!.ManagedAtRuntime.ShouldBeTrue();
                var rows = await RowsAsync(session, "SELECT USER_NAME FROM COHESION_SCHEMA.USERS WHERE IS_DECLARED='YES'", token);
                rows.Select(row => row[0]).ShouldBe(["app", "newTeam"], ignoreOrder: true);
                (await RefusedAsync(session, "ALTER USER APP ROLE owner", "CS03095", token)).ShouldContain("'APP'", Case.Sensitive);
                (await RefusedAsync(session, "DROP USER IF EXISTS newTeam", "CS03095", token)).ShouldContain("'newTeam'", Case.Sensitive);
            }
            recorder.Events.Where(e => e.EventId == 37 && e.Payload![0] is "user-restart")
                .Select(e => e.Payload![3]).ShouldBe(["retired", "gone"], ignoreOrder: true);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - Crash at each user write recovers a complete old or new principal")]
    public async Task Execute_CrashAtEachWrite_ShouldRecoverWholeUsers()
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var storage = new CrashCaptureSqlStorageStrategy();
        await using var engine = Open(storage);
        await using var session = await (await engine.CreateDatabaseAsync("db", token)).CreateSessionAsync(token);
        DatabasePrincipal? previous = null;

        foreach (string sql in new[] { "CREATE USER app WITH PASSWORD '" + password + "' ROLE reader",
            "ALTER USER app WITH PASSWORD '" + nextPassword + "' ROLE writer", "DROP USER app" })
        {
            // Act
            using var points = storage.RecordCrashPoints();
            await session.ExecuteAsync(sql, cancellationToken: token);
            points.Dispose();
            var current = session.Database.Principals.Current.Find("app");
            var seen = new HashSet<DatabaseRole?>();

            // Assert
            for (int i = 0; i < points.Count; i++)
            {
                await using var reopened = Open(points.Open(i));
                var database = await reopened.OpenDatabaseAsync("db", token);
                var found = database.Principals.Current.Find("app");
                seen.Add(found?.Role);
                var expected = found?.Role == previous?.Role ? previous : current;
                (found?.Role).ShouldBe(expected?.Role);
                if (found is null) { continue; }
                found.ManagedAtRuntime.ShouldBeTrue();
                found.Password!.Salt.ShouldBe(expected!.Password!.Salt);
                found.Password.StoredKey.ShouldBe(expected.Password.StoredKey);
                found.Password.ServerKey.ShouldBe(expected.Password.ServerKey);
            }
            seen.ShouldBe([previous?.Role, current?.Role], ignoreOrder: true);
            previous = current;
        }

        static SqlDatabaseEngine Open(CrashCaptureSqlStorageStrategy strategy)
            => SqlDatabaseEngine.Create("crash-users", new() { StorageStrategy = strategy, Durability = strategy.Durability });
    }

    private static async Task<string> RefusedAsync(SqlDatabaseSession session, string sql, string code, CancellationToken token,
        IReadOnlyDictionary<string, object?>? values = null)
    {
        var error = await Should.ThrowAsync<DatabaseException>(async () => await session.ExecuteAsync(sql, values, token));
        var diagnostic = error.Diagnostics.First();
        diagnostic.Code.ShouldBe(code, sql);
        return diagnostic.Message!;
    }

    private static async Task<List<object?[]>> RowsAsync(SqlDatabaseSession session, string sql, CancellationToken token)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(sql, cancellationToken: token);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(token))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows;
    }
}
