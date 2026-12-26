using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.KeyValuePair;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace LockTableMeasure;

/// <summary>
/// Measures whole transactions of several sessions, each on rows of its own, with one build of the engine, or
/// compares two builds in alternating rounds. The README.md beside this file has the commands.
/// </summary>
internal static class Program
{
    private const int rows = 12_000;

    private static readonly string[] _workloads = ["sql-memory", "sql-durable", "kv-memory", "write50-memory", "lock50-memory", "locks-only"];

    private static async Task<int> Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

        switch (args)
        {
            case ["compare", var old, var changed, var rounds, var sessions]:
                Compare(old, changed, int.Parse(rounds), sessions.Split(',').Select(int.Parse).ToArray());
                return 0;
            case ["run", var workload, var milliseconds, var sessions]:
                await RunAsync(workload, int.Parse(milliseconds), sessions.Split(',').Select(int.Parse).ToArray());
                return 0;
            default:
                Console.Error.WriteLine("compare <old folder> <new folder> <rounds> <sessions,...>\nrun <" + string.Join('|', _workloads) + "> <milliseconds> <sessions,...>");
                return 1;
        }
    }

    // Every measurement is a process of its own, old and new in turns; the order changes from round to round.
    private static void Compare(string old, string changed, int rounds, int[] sessions)
    {
        var started = Stopwatch.StartNew();
        var results = new Dictionary<(string Workload, int Sessions, bool Changed), List<double>>();

        for (int round = 0; round < rounds; round++)
        {
            foreach (string workload in _workloads)
            {
                foreach (bool isChanged in round % 2 == 0 ? new[] { false, true } : [true, false])
                {
                    var start = new ProcessStartInfo("dotnet", [Path.Combine(isChanged ? changed : old, "LockTableMeasure.dll"), "run", workload, "700", string.Join(',', sessions)])
                    {
                        RedirectStandardOutput = true,
                    };
                    start.Environment["DOTNET_TieredCompilation"] = "0";
                    using var process = Process.Start(start)!;
                    string output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit();
                    if (process.ExitCode != 0) { throw new InvalidOperationException($"{workload} ended with {process.ExitCode}: {output}"); }

                    foreach (string line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        string[] parts = line.Split(' ');
                        var key = (workload, int.Parse(parts[0]), isChanged);
                        if (!results.TryGetValue(key, out var list)) { results.Add(key, list = []); }
                        list.Add(double.Parse(parts[1]));
                    }
                }
            }

            Console.Error.WriteLine($"round {round + 1} of {rounds}, {started.Elapsed:mm\\:ss}");
        }

        Console.WriteLine($"{Environment.ProcessorCount} cores, {rounds} rounds, thousand transactions per second: median [least-most], {started.Elapsed:mm\\:ss}\n");
        Console.WriteLine("| Workload | Sessions | One table | Partitions | Change |\n| --- | --- | --- | --- | --- |");
        foreach (string workload in _workloads)
        {
            foreach (int count in sessions)
            {
                var before = results[(workload, count, false)];
                var after = results[(workload, count, true)];
                Console.WriteLine($"| {workload} | {count} | {Show(before)} | {Show(after)} | {Median(after) / Median(before) - 1:+0%;-0%;0%} |");
            }
        }

        static string Show(List<double> values) => $"{Median(values):0.00} [{values.Min():0.00}-{values.Max():0.00}]";
    }

    private static double Median(List<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2;
    }

    private static async Task RunAsync(string workload, int milliseconds, int[] sessions)
    {
        string root = Path.Combine(AppContext.BaseDirectory, "files", Guid.NewGuid().ToString("n"));
        int most = sessions.Max();
        var work = workload switch
        {
            "kv-memory" => await KeyValueAsync(most),
            "locks-only" => LocksOnly(most),
            _ => await SqlAsync(workload, most, root),
        };

        await MeasureAsync(work, Math.Min(2, most), 500);
        foreach (int count in sessions)
        {
            await MeasureAsync(work, count, 200);
            Console.WriteLine($"{count} {await MeasureAsync(work, count, milliseconds) / 1000:0.000}");
        }

        try { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
        catch (IOException) { /* The engine still holds its files. They are below bin. */ }
        Environment.Exit(0);
    }

    // The sessions run as asynchronous loops on the pool. Returns transactions per second.
    private static async Task<double> MeasureAsync(Func<int, Task>[] work, int count, int milliseconds)
    {
        bool stop = false;
        long done = 0;
        long started = Stopwatch.GetTimestamp();
        var loops = Enumerable.Range(0, count).Select(me => Task.Run(async () =>
        {
            var random = new Random(me * 7919 + milliseconds);
            long mine = 0;
            while (!Volatile.Read(ref stop)) { await work[me](random.Next(rows)); mine++; }
            Interlocked.Add(ref done, mine);
        })).ToArray();
        await Task.Delay(milliseconds);
        Volatile.Write(ref stop, true);
        await Task.WhenAll(loops);
        return done / Stopwatch.GetElapsedTime(started).TotalSeconds;
    }

    // Every session has a part of the table for itself.
    private static async Task<Func<int, Task>[]> SqlAsync(string workload, int most, string root)
    {
        bool durable = workload == "sql-durable";
        var options = new SqlDatabaseEngineOptions
        {
            MaintenanceInterval = TimeSpan.FromHours(1),
            BufferPoolCapacity = 256L << 20,
            Durability = durable ? StorageCommitDurability.Synchronous : null,
        };
        if (durable) { Directory.CreateDirectory(root); options.RootPath = root; }
        var engine = SqlDatabaseEngine.Create("measure", options);
        var database = await engine.CreateDatabaseAsync("d");
        var setup = (SqlDatabaseSession)await database.CreateSessionAsync();
        await setup.ExecuteAsync("CREATE TABLE t (id INT PRIMARY KEY, v VARCHAR(40))");
        await setup.ExecuteAsync($"INSERT INTO t SELECT g, 'name-' || CAST(g AS VARCHAR(20)) FROM generate_series(1, {rows}) AS g");

        var work = new Func<int, Task>[most];
        int part = rows / most;
        for (int i = 0; i < most; i++)
        {
            var session = (SqlDatabaseSession)await database.CreateSessionAsync();
            var values = new Dictionary<string, object?>();
            int first = 1 + i * part;
            work[i] = workload switch
            {
                "write50-memory" => async key =>
                {
                    values["a"] = first + key % (part - 50);
                    values["b"] = (int)values["a"]! + 49;
                    await session.ExecuteAsync("UPDATE t SET v = 'x' WHERE id BETWEEN @a AND @b", values);
                },
                "lock50-memory" => async key =>
                {
                    values["a"] = first + key % (part - 50);
                    values["b"] = (int)values["a"]! + 49;
                    await using var transaction = await session.BeginTransactionAsync();
                    await using (var set = (DatabaseResultSet)await session.ExecuteAsync("SELECT v FROM t WHERE id BETWEEN @a AND @b FOR UPDATE", values))
                    {
                        await foreach (var _ in set.GetRowsAsync()) { }
                    }

                    await transaction.CommitAsync();
                },
                _ => async key =>
                {
                    values["a"] = first + key % part;
                    await session.ExecuteAsync("UPDATE t SET v = 'x' WHERE id = @a", values);
                },
            };
        }

        return work;
    }

    private static async Task<Func<int, Task>[]> KeyValueAsync(int most)
    {
        var engine = KeyValueDatabaseEngine.Create("measure", new KeyValueDatabaseEngineOptions
        {
            MaintenanceInterval = TimeSpan.FromHours(1),
            BufferPoolCapacity = 256L << 20,
        });
        var database = await engine.CreateDatabaseAsync("d");
        var setup = (KeyValueDatabaseSession)await database.CreateSessionAsync();
        await using (var transaction = await setup.BeginTransactionAsync())
        {
            for (int i = 0; i < rows; i++) { await setup.ExecuteAsync(new KeyValuePutRequest(BitConverter.GetBytes(i), Encoding.UTF8.GetBytes("name-" + i))); }
            await transaction.CommitAsync();
        }

        var work = new Func<int, Task>[most];
        int part = rows / most;
        for (int i = 0; i < most; i++)
        {
            var session = (KeyValueDatabaseSession)await database.CreateSessionAsync();
            int first = i * part;
            work[i] = async key => await session.ExecuteAsync(new KeyValuePutRequest(BitConverter.GetBytes(first + key % part), "x"u8.ToArray()));
        }

        return work;
    }

    // The lock calls of a transaction with one table and four rows, without anything else. Every session has its own table.
    private static Func<int, Task>[] LocksOnly(int most)
    {
        var locks = new LockManager();
        var work = new Func<int, Task>[most];
        for (int i = 0; i < most; i++)
        {
            uint table = (uint)i + 1;
            ulong last = (ulong)i;
            work[i] = key =>
            {
                last += (ulong)most;
                var owner = new TransactionSequence(last);
                Lock(owner, LockResource.Object(table), LockMode.IntentExclusive);
                for (int row = 0; row < 4; row++) { Lock(owner, LockResource.Entry(table, (ulong)(key + row)), LockMode.Exclusive); }
                locks.ReleaseAll(owner);
                return Task.CompletedTask;
            };
        }

        return work;

        // Nobody else asks for these locks, so the request is granted at once.
        void Lock(TransactionSequence owner, LockResource resource, LockMode mode)
            => locks.AcquireAsync(owner, resource, mode).GetAwaiter().GetResult();
    }
}
