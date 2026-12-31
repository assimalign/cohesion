using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Sql.Internal;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

internal sealed class SqlPositionWindowCase : IAsyncDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "positions-" + Guid.NewGuid().ToString("N"));
    private readonly SqlDatabaseEngine _engine;
    private readonly List<string> _phases = [];
    private SqlDatabaseSession _session = null!;

    internal SqlPositionWindowCase(bool files, long budget = 262144)
    {
        var options = new SqlDatabaseEngineOptions { StatementMemoryBudget = budget };
        if (files) { options.TempDirectory = _directory; }
        _engine = SqlDatabaseEngine.Create("positions", options);
        SqlExecutionBudget.UseDefaultParseLimit(_engine);
    }

    internal SqlStatementMetrics Metrics => _session.LastStatementMetrics!;
    internal IReadOnlyList<string> Phases => _phases;
    internal Action<string>? Observe { get; set; }

    internal async Task SeedAsync(int count)
    {
        var database = await _engine.CreateDatabaseAsync("db", CancellationToken.None);
        _session = await database.CreateSessionAsync(CancellationToken.None);
        database.Catalog.ObserveWindowForTest = phase => { _phases.Add(phase); Observe?.Invoke(phase); };
        await ExecuteAsync("CREATE TABLE t(id INT,p INT,k INT,v INT,pad TEXT)");
        for (int start = 1; start <= count; start += 64)
        {
            await ExecuteAsync($"INSERT INTO t SELECT n,n%7,CASE WHEN n%11=0 THEN NULL ELSE n%5 END," +
                $"CASE WHEN n%4=0 THEN NULL ELSE n-15 END,RPAD('É',230,'Î') || CAST(n%5 AS TEXT) " +
                $"FROM generate_series({start},{Math.Min(count, start + 63)}) g(n)");
        }
    }

    internal async Task ExecuteAsync(string sql) => await _session.ExecuteAsync(sql, cancellationToken: CancellationToken.None);

    internal async Task<Answer> RunAsync(string sql, bool force = false, CancellationToken token = default)
    {
        _session.Database.Catalog.ForceRowWindowsForTest = force;
        _phases.Clear();
        try
        {
            await using var result = (DatabaseResultSet)await _session.ExecuteAsync(sql, cancellationToken: token);
            var rows = new List<object?[]>();
            await foreach (var row in result.GetRowsAsync(token))
            { rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray()); }
            return new(rows, null);
        }
        catch (DatabaseException failure) { return new([], failure.Diagnostics[0].Code); }
        finally
        {
            Metrics.HashMemoryBytes.ShouldBe(0, sql);
            Metrics.PlainSelectMemoryBytes.ShouldBe(0, sql);
            Metrics.PendingWindowOutput.ShouldBeNull();
            if (_engine.TempSpace is { } space && Directory.Exists(space.DirectoryPath))
            { Directory.GetFiles(space.DirectoryPath, "*.ctmp").ShouldBeEmpty(); }
        }
    }

    internal sealed record Answer(List<object?[]> Rows, string? Error)
    {
        internal void ShouldMatch(Answer expected, string sql)
        {
            Error.ShouldBe(expected.Error, sql);
            Rows.Count.ShouldBe(expected.Rows.Count, sql);
            for (int i = 0; i < Rows.Count; i++)
            {
                Rows[i].ShouldBe(expected.Rows[i], sql);
                // ShouldBe takes an INT and a BIGINT of one value as equal.
                Rows[i].Select(Kind).ShouldBe(expected.Rows[i].Select(Kind), sql);
            }

            static Type? Kind(object? value) => value?.GetType();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_session is not null) { await _session.DisposeAsync(); }
        await _engine.DisposeAsync();
        if (Directory.Exists(_directory)) { Directory.Delete(_directory, true); }
    }
}
