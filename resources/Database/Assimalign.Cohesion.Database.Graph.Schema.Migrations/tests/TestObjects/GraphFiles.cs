using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Execution;
using Assimalign.Cohesion.Database.Graph.Schema.Migrations.Internal;

namespace Assimalign.Cohesion.Database.Graph.Schema.Migrations.Tests.TestObjects;

internal sealed class GraphFiles : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();

    internal string RootPath => _root.FullName;

    internal GraphDatabaseEngineBuilder Builder(string name = "social")
    {
        var builder = GraphDatabaseEngine.CreateBuilder(name);
        builder.Options.RootPath = RootPath;
        return builder;
    }

    internal ValueTask<GraphDatabaseEngine> StartAsync(Action<GraphDatabaseBuilder>? configure = null)
        => Builder().AddDatabase("people", configure).BuildAsync();

    internal static async Task<GraphDatabaseSession> SessionAsync(GraphDatabaseEngine engine)
        => await (await engine.OpenDatabaseAsync("people")).CreateSessionAsync();

    internal static ValueTask<IReadOnlyList<string>> Statements(params string[] statements)
        => ValueTask.FromResult<IReadOnlyList<string>>(statements);

    internal static async Task<IReadOnlyList<object?[]>> RowsAsync(GraphDatabaseSession session, string text)
    {
        await using var result = (DatabaseResultSet)await session.ExecuteAsync(text);
        var rows = new List<object?[]>();
        await foreach (var row in result.GetRowsAsync(CancellationToken.None))
        {
            rows.Add(Enumerable.Range(0, row.FieldCount).Select(row.GetValue).ToArray());
        }
        return rows;
    }

    internal static ValueTask<GraphSchemaState> ReadAsync(GraphDatabaseSession session)
        => GraphSchemaState.ReadAsync(session, CancellationToken.None);

    // Looks at the files of a running engine without opening them, because the engine may hold them
    // alone. A committed statement lengthens the journal.
    internal IReadOnlyList<(string Path, long Length, DateTime Written)> Snapshot()
        => _root.EnumerateFiles("*", SearchOption.AllDirectories)
            .Select(file => new FileInfo(file.FullName))
            .Select(file => (file.FullName, file.Length, file.LastWriteTimeUtc))
            .Order()
            .ToArray();

    public void Dispose() => _root.Delete(recursive: true);
}
