using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Transactions;

using static Assimalign.Cohesion.Database.Sql.Tests.SqlPartialIndexTests;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Checks the position, snapshot and retained matches of the inner index in a flat join.
/// </summary>
[Collection(nameof(SqlDatabaseEventSourceCollection))]
public sealed class SqlIndexLoopContinuationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Index loops walk nearby entries and stop walking after repeated distant probes")]
    [InlineData("CREATE CLUSTERED INDEX ix ON b(k,n DESC)", false)]
    [InlineData("CREATE INDEX ix ON b(k,n DESC) INCLUDE(v)", false)]
    [InlineData("CREATE INDEX ix ON b(k,n DESC)", false)]
    [InlineData("CREATE INDEX ix ON b(k,n DESC)", true)]
    public async Task ExecuteAsync_ChangingPrefixes_ShouldDescendOnlyForDistantKeys(string index, bool clusteredBase)
    {
        // Arrange. The order of the driver is independent of its join key.
        await using var engine = SqlDatabaseEngine.Create("prefix-loop", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(g INT,id INT,k INT, PRIMARY KEY CLUSTERED(g,id))");
        await Execute(session, "CREATE TABLE b(k INT,n INT,v INT" + (clusteredBase ? ",pk INT PRIMARY KEY CLUSTERED" : "") + ")");
        await Execute(session, index);
        await Execute(session, "INSERT INTO b SELECT 1+(i-1)/2, MOD(i-1,2), i" +
            (clusteredBase ? ",8193-i" : "") + " FROM GENERATE_SERIES(1,8192) s(i)");
        var random = new Random(6182);
        int[] shuffled = new int[128];
        for (int i = 0; i < shuffled.Length; i++)
        {
            do { shuffled[i] = random.Next(1, 4097); }
            while (i > 0 && Math.Abs(shuffled[i] - shuffled[i - 1]) < 100);
        }

        (Func<int, int> Key, int Descents)[] cases =
        [
            (i => i + 1, 1),
            (i => i * 17 + 1, 1),
            (i => 17, 1),
            // Each run is read once and replayed once, without the rows of the run before it.
            (i => i / 2 + 1, 1),
            (i => 4096 - i, 128),
            (i => shuffled[i], 128),
            // One long jump followed by neighbours retains the new position.
            (i => i < 64 ? i + 1 : i + 1024, 2),
            // After repeated long jumps even the adjacent suffix uses bounded probes.
            (i => i < 12 ? 200 * i + 1 : 2201 + i - 11, 128),
        ];
        for (int g = 0; g < cases.Length; g++)
        {
            var (key, descents) = cases[g];
            await Execute(session, "INSERT INTO a VALUES " +
                string.Join(',', Enumerable.Range(0, 128).Select(i => $"({g},{i},{key(i)})")));
            string sql = $"SELECT a.id,b.n,b.v FROM a LEFT JOIN b ON b.k=a.k WHERE a.g={g} ORDER BY a.id,b.n";

            // Act
            var rows = await Rows(session, sql);

            // Assert
            CheckLoop(session, descents, sql);
            session.LastStatementMetrics!.JoinCandidatePairs.ShouldBe(256L, sql);
            rows.Length.ShouldBe(256);
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i][0].ShouldBeOfType<int>().ShouldBe(i / 2);
                rows[i][1].ShouldBeOfType<int>().ShouldBe(i % 2);
                rows[i][2].ShouldBeOfType<int>().ShouldBe(2 * key(i / 2) - 1 + i % 2);
            }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - Index loops replay only complete runs and detach binary results")]
    [InlineData(64, 1)]
    [InlineData(65, 2)]
    public async Task ExecuteAsync_RepeatedPrefix_ShouldCheckEachOuterResidual(int matches, int descents)
    {
        // Arrange. The second outer row admits a match the first rejects.
        await using var engine = SqlDatabaseEngine.Create("repeat-loop", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY CLUSTERED,k INT)");
        await Execute(session, "INSERT INTO a VALUES (1,1),(2,1)");
        await Execute(session, "INSERT INTO a SELECT i,i-1 FROM GENERATE_SERIES(3,128) s(i)");
        await Execute(session, "CREATE TABLE b(k INT,n INT,payload BINARY)");
        await Execute(session, "CREATE CLUSTERED INDEX ix ON b(k,n)");
        await Execute(session, $"INSERT INTO b SELECT 1,i,X'00FF' FROM GENERATE_SERIES(1,{matches}) s(i)");
        await Execute(session, "INSERT INTO b SELECT i,1,X'00FF' FROM GENERATE_SERIES(2,4096) s(i)");
        string sql = $"SELECT a.id,b.n,b.payload FROM a LEFT JOIN b ON b.k=a.k AND b.n<={matches}-2+a.id ORDER BY a.id,b.n";

        // Act
        var rows = await Rows(session, sql);

        // Assert
        CheckLoop(session, descents, sql);
        int position = 0;
        for (int id = 1; id <= 128; id++)
        {
            int count = id == 1 ? matches - 1 : id == 2 ? matches : 1;
            for (int n = 1; n <= count; n++)
            {
                var row = rows[position++];
                row[0].ShouldBeOfType<int>().ShouldBe(id);
                row[1].ShouldBeOfType<int>().ShouldBe(n);
                var payload = row[2].ShouldBeOfType<byte[]>();
                payload.ShouldBe(new byte[] { 0, 255 });
                payload[0] = 42;
            }
        }
        position.ShouldBe(rows.Length);
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A descending partial loop skips NULL, rounded and out-of-range probes")]
    public async Task ExecuteAsync_ConvertedKeys_ShouldKeepMissingRowsAndPosition()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("converted-loop", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY CLUSTERED,k DECIMAL)");
        await Execute(session, "INSERT INTO a VALUES (1,150),(2,149.5),(3,149.00),(4,2147483648),(5,NULL),(6,-2147483649)");
        await Execute(session, "INSERT INTO a SELECT i,155-i FROM GENERATE_SERIES(7,128) s(i)");
        await Execute(session, "CREATE TABLE b(k INT,v INT,active BOOLEAN)");
        await Execute(session, "CREATE INDEX ix ON b(k DESC NULLS LAST) INCLUDE(v) WHERE active");
        await Execute(session, "INSERT INTO b SELECT i,-i,MOD(i,3)<>0 FROM GENERATE_SERIES(1,4096) s(i)");
        await Execute(session, "INSERT INTO b VALUES (NULL,1,TRUE)");
        const string sql = "SELECT a.id,b.v FROM a LEFT JOIN b ON b.k=a.k AND b.active ORDER BY a.id";

        // Act
        var rows = await Rows(session, sql);

        // Assert
        CheckLoop(session, 1, sql);
        rows.Length.ShouldBe(128);
        for (int id = 1; id <= 128; id++)
        {
            rows[id - 1][0].ShouldBeOfType<int>().ShouldBe(id);
            int key = id switch { 1 => 150, 3 => 149, < 7 => 0, _ => 155 - id };
            if (key % 3 == 0) { rows[id - 1][1].ShouldBeNull(); }
            else { rows[id - 1][1].ShouldBeOfType<int>().ShouldBe(-key); }
        }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A continued index loop uses its statement snapshot across deletes and replacements")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ExecuteAsync_OlderSnapshot_ShouldReadEachVisibleVersionOnce(bool files, bool clustered)
    {
        // Arrange
        string? root = files ? Path.Combine(AppContext.BaseDirectory, "loop-snapshot-" + Guid.NewGuid().ToString("N")) : null;
        try
        {
            var options = new SqlDatabaseEngineOptions();
            if (root is not null) { options.RootPath = root; }
            await using var engine = SqlDatabaseEngine.Create("snapshot-loop", options);
            var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var reader = await db.CreateSessionAsync(CancellationToken.None);
            await using var writer = await db.CreateSessionAsync(CancellationToken.None);
            await Execute(writer, "CREATE TABLE a(id INT PRIMARY KEY CLUSTERED)");
            await Execute(writer, "INSERT INTO a SELECT i FROM GENERATE_SERIES(1,128) s(i)");
            await Execute(writer, "CREATE TABLE b(k INT NOT NULL,v INT)");
            await Execute(writer, clustered ? "CREATE UNIQUE CLUSTERED INDEX ix ON b(k)" : "CREATE UNIQUE INDEX ix ON b(k)");
            await Execute(writer, "INSERT INTO b SELECT i,i FROM GENERATE_SERIES(1,4096) s(i)");
            const string sql = "SELECT a.id,b.v FROM a LEFT JOIN b ON b.k=a.id ORDER BY a.id";
            await using var older = await reader.BeginTransactionAsync(IsolationLevel.Snapshot, CancellationToken.None);

            // Act
            await Execute(writer, "DELETE FROM b WHERE k IN (40,60)");
            await Execute(writer, "UPDATE b SET v=-50 WHERE k=50");
            await Execute(writer, "INSERT INTO b VALUES (60,-60)");
            var before = await Rows(reader, sql);
            var after = await Rows(writer, sql);

            // Assert
            CheckLoop(reader, 1, sql);
            CheckLoop(writer, 1, sql);
            before.Length.ShouldBe(128);
            after.Length.ShouldBe(128);
            for (int id = 1; id <= 128; id++)
            {
                before[id - 1][0].ShouldBeOfType<int>().ShouldBe(id);
                before[id - 1][1].ShouldBeOfType<int>().ShouldBe(id);
                after[id - 1][0].ShouldBeOfType<int>().ShouldBe(id);
                if (id == 40) { after[id - 1][1].ShouldBeNull(); }
                else { after[id - 1][1].ShouldBeOfType<int>().ShouldBe(id is 50 or 60 ? -id : id); }
            }
            await older.RollbackAsync(CancellationToken.None);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Fact(DisplayName = "Cohesion Test [Sql] - A page and a failed projection release each index loop")]
    public async Task ExecuteAsync_EarlyExit_ShouldReleaseBothSteps()
    {
        // Arrange
        await using var engine = SqlDatabaseEngine.Create("early-loop", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY CLUSTERED)");
        await Execute(session, "INSERT INTO a SELECT i FROM GENERATE_SERIES(1,128) s(i)");
        await Execute(session, "CREATE TABLE b(k INT,v INT)");
        await Execute(session, "CREATE UNIQUE CLUSTERED INDEX ix ON b(k)");
        await Execute(session, "INSERT INTO b SELECT i,i FROM GENERATE_SERIES(1,4096) s(i)");
        const string join = " FROM a LEFT JOIN b ON b.k=a.id LEFT JOIN b c ON c.k=b.v ORDER BY a.id";
        const string page = "SELECT a.id,c.v,10/(2-a.id)" + join + " LIMIT ";

        // Act / Assert
        var first = (await Rows(session, page + "1")).ShouldHaveSingleItem();
        first[0].ShouldBeOfType<int>().ShouldBe(1);
        first[1].ShouldBeOfType<int>().ShouldBe(1);
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(3);
        CheckLoop(session, 2, page, 2);
        await Refuses(session, page + "2", "CS02001");
        session.LastStatementMetrics!.RecordsExamined.ShouldBe(6);
        CheckLoop(session, 2, page, 2);
        var all = await Rows(session, "SELECT c.v" + join);
        all.Select(row => row[0].ShouldBeOfType<int>()).ShouldBe(Enumerable.Range(1, 128));
        CheckLoop(session, 2, join, 2);
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - An index loop gives up its kept rows during a replay and delivers each match once")]
    [InlineData(196608)]
    [InlineData(327680)]
    [InlineData(393216)]
    [InlineData(458752)]
    public async Task ExecuteAsync_SortTakesKeptRows_ShouldDeliverEachMatchOnce(int budget)
    {
        // Arrange. Eight outer rows in a row share each key, so most matches are kept rows.
        // The sort holds every row and takes their memory when its own part is used up.
        var root = Directory.CreateTempSubdirectory("loop-room-");
        try
        {
            await using var engine = SqlDatabaseEngine.Create("loop-room", new()
            {
                StatementMemoryBudget = budget,
                TempDirectory = root.FullName,
                StatementTempSpaceQuota = 67108864,
            });
            var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
            await using var session = await db.CreateSessionAsync(CancellationToken.None);
            await Execute(session, "CREATE TABLE a(id INT PRIMARY KEY CLUSTERED,k INT)");
            await Execute(session, "CREATE TABLE b(k INT,n INT,v TEXT)");
            await Execute(session, "CREATE UNIQUE CLUSTERED INDEX ix ON b(k,n)");
            await Execute(session, "INSERT INTO a SELECT i,(i-1)/8+1 FROM GENERATE_SERIES(1,40) s(i)");
            await Execute(session, "INSERT INTO b SELECT (i-1)/40+1,MOD(i-1,40),RPAD('v',100+MOD(i*7,13),'x')" +
                " FROM GENERATE_SERIES(1,200) s(i)");
            await Execute(session, "INSERT INTO b SELECT 1000+i,0,'y' FROM GENERATE_SERIES(1,8000) s(i)");
            const string sql = "SELECT a.id,b.n,b.v FROM a LEFT JOIN b ON b.k=a.k ORDER BY b.v,a.id,b.n";
            var expected = Enumerable.Range(1, 40).SelectMany(id => Enumerable.Range(0, 40).Select(n =>
                (Id: id, N: n, Text: "v".PadRight(100 + ((id - 1) / 8 * 40 + n + 1) * 7 % 13, 'x'))))
                .OrderBy(row => row.Text.Length).ThenBy(row => row.Id).ThenBy(row => row.N).ToArray();

            // Act
            var rows = await Rows(session, sql);

            // Assert. Only a loop that lost its rows opens the range of a repeated key again.
            session.LastStatementMetrics!.JoinAccessPaths.ShouldBe(["join-seek:ix"]);
            session.LastStatementMetrics.IndexLoopDescents.ShouldBeGreaterThan(1L);
            rows.Select(row => ((int)row[0]!, (int)row[1]!, (string)row[2]!)).ShouldBe(expected);
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory(DisplayName = "Cohesion Test [Sql] - A driver in the order of the join key walks the other index instead of hashing it")]
    [InlineData("l")]
    [InlineData("h")]
    public async Task ExecuteAsync_DriverInKeyOrder_ShouldWalkTheOtherIndex(string table)
    {
        // Arrange. Each order has one line. The column d holds the same keys in another order.
        const int count = 8000;
        await using var engine = SqlDatabaseEngine.Create("walk-choice", new());
        var db = await engine.CreateDatabaseAsync("db", CancellationToken.None);
        await using var session = await db.CreateSessionAsync(CancellationToken.None);
        await Execute(session, "CREATE TABLE o(id INT PRIMARY KEY CLUSTERED,d INT NOT NULL)");
        await Execute(session, $"CREATE TABLE {table}(oid INT NOT NULL,q INT NOT NULL,pad TEXT)");
        await Execute(session, table == "l" ? "CREATE CLUSTERED INDEX ix ON l(oid)" : "CREATE INDEX ix ON h(oid) INCLUDE (q)");
        await Execute(session, $"INSERT INTO o SELECT i,1+MOD(i*7919,{count}) FROM GENERATE_SERIES(1,{count}) s(i)");
        await Execute(session, $"INSERT INTO {table} SELECT i,MOD(i,50),RPAD('x',40,'x') FROM GENERATE_SERIES(1,{count}) s(i)");

        foreach (var (columns, on, rest, walks, length) in new[]
        {
            ("COUNT(*)", "o.id", "", true, 1),
            ("o.id,SUM(t.q)", "o.id", " GROUP BY o.id", true, count),
            ("o.id,t.q", "o.id", " ORDER BY o.id", true, count),
            ("COUNT(*)", "o.d", "", false, 1),
        })
        {
            string sql = $"SELECT {columns} FROM o JOIN {table} t ON t.oid={on}{rest}";

            // Act
            var plan = await Rows(session, "EXPLAIN " + sql);
            var rows = await Rows(session, sql);

            // Assert
            string step = plan.Single(row => Equals(row[2], "JoinStep"))[5].ShouldBeOfType<string>();
            step.ShouldContain(walks ? "IndexNestedLoop" : "HashJoin", Case.Sensitive, sql);
            session.LastStatementMetrics!.IndexLoopDescents.ShouldBe(walks ? 1L : 0L, sql);
            rows.Length.ShouldBe(length, sql);
            if (length == 1) { rows[0][0].ShouldBe((long)count, sql); }
            else
            {
                rows.Select(row => (int)row[0]!).Order().ShouldBe(Enumerable.Range(1, count), sql);
                rows.ShouldAllBe(row => Convert.ToInt64(row[1]) == (int)row[0]! % 50);
            }
        }
    }

    private static void CheckLoop(SqlDatabaseSession session, long descents, string sql, int steps = 1)
    {
        var metrics = session.LastStatementMetrics.ShouldNotBeNull();
        metrics.JoinAccessPaths.ShouldBe(Enumerable.Repeat("join-seek:ix", steps), sql);
        metrics.IndexLoopDescents.ShouldBe(descents, sql);
        metrics.HashMemoryBytes.ShouldBe(0L, sql);
        metrics.PlainSelectMemoryBytes.ShouldBe(0L, sql);
    }
}
