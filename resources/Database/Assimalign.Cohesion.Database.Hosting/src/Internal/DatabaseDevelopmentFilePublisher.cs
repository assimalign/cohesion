using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Database.Hosting.Internal;

[DebuggerDisplay("DatabaseDevelopmentFilePublisher")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class DatabaseDevelopmentFilePublisher : DevelopmentFilePublisher<DatabaseApplicationContext>
{
    private static long _lastSequence = -1;

    internal DatabaseDevelopmentFilePublisher(string root)
        : base(root, "database", Interlocked.Increment(ref _lastSequence))
    {
    }

    protected override Lock Gate { get; } = new();

    protected override string DirectoryLinkMessage => ErrorMessages.DevelopmentDirectoryLink;

    protected override string FileTooLargeMessage => ErrorMessages.DevelopmentFileTooLarge;

    protected override (string? Environment, DevelopmentFile[] Files) Collect(DatabaseApplicationContext context)
    {
        var engines = new List<DatabaseEngineEntry>();
        foreach (DatabaseEngine engine in context.Engines)
        {
            string[] endpoints = [.. engine.Servers.Select(server => server.EndPoint).OfType<IPEndPoint>()
                .Select(endpoint => DevelopmentFileFormat.FormatEndpoint("cohesion-db", endpoint))];
            if (endpoints.Length > 0)
            {
                engines.Add(new DatabaseEngineEntry(engine.Name, engine.Model.ToString(), endpoints,
                    [.. engine.OpenDatabases.Select(database => database.Name.ToString())]));
            }
        }
        if (engines.Count == 0) { return (null, []); }

        var database = new DatabaseDevelopmentFile([.. engines]);
        byte[] content = database.Serialize();
        if (!DatabaseDevelopmentFile.TryParse(content, out _)) { throw new IOException(FileTooLargeMessage); }
        return (context.Environment.Name, [new DevelopmentFile(DatabaseDevelopmentFile.FileName, content)]);
    }

    protected override void Published(DirectoryInfo folder, int fileCount)
        => DatabaseHostingEventSource.Log.DevelopmentFilesPublished(folder, fileCount);

    protected override void Removed(DirectoryInfo folder)
        => DatabaseHostingEventSource.Log.DevelopmentFilesRemoved(folder);

    protected override void Failed(string operation, Exception exception, string root)
        => DatabaseHostingEventSource.Log.DevelopmentFilesFailed(operation, exception, root);

    private sealed class DebugView
    {
        public DebugView(DatabaseDevelopmentFilePublisher value) { _ = value; }
    }
}
