using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Database.Hosting.Internal;

[DebuggerDisplay("ConnectionFilePublisher")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class ConnectionFilePublisher : RunFilePublisher<DatabaseApplicationContext>
{
    private static long _lastSequence = -1;

    internal ConnectionFilePublisher(string directory)
        : base(directory, "database", Interlocked.Increment(ref _lastSequence))
    {
    }

    protected override Lock Gate { get; } = new();
    protected override string DirectoryLinkMessage => ErrorMessages.ConnectionDirectoryLink;
    protected override string FileTooLargeMessage => ErrorMessages.ConnectionFileTooLarge;

    protected override (string? Environment, ConnectionResource[] Resources) Capture(DatabaseApplicationContext context)
    {
        var resources = new List<ConnectionResource>();
        foreach (DatabaseEngine engine in context.Engines)
        {
            string[] endpoints = [.. engine.Servers.Select(server => server.EndPoint).OfType<IPEndPoint>()
                .Select(endpoint => ConnectionFile.FormatEndpoint("cohesion-db", endpoint))];
            if (endpoints.Length > 0)
            {
                // The version 1 connection file schema names this model KeyValueStore.
                string model = engine.Model == EngineModel.KeyValuePair ? "KeyValueStore" : engine.Model.ToString();
                resources.Add(new DatabaseResource(engine.Name, model, endpoints,
                    [.. engine.OpenDatabases.Select(database => database.Name.ToString())]));
            }
        }
        return (context.Environment.Name, [.. resources]);
    }

    protected override void Published(FileInfo file, int resourceCount)
        => DatabaseHostingEventSource.Log.ConnectionFilePublished(file, resourceCount);

    protected override void Removed(FileInfo file)
        => DatabaseHostingEventSource.Log.ConnectionFileRemoved(file);

    protected override void Failed(string operation, Exception exception, string directory)
        => DatabaseHostingEventSource.Log.ConnectionFileFailed(operation, exception, directory);

    private sealed class DebugView
    {
        public DebugView(ConnectionFilePublisher value) { _ = value; }
    }
}
