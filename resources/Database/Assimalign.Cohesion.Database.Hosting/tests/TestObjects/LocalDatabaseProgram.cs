using System;
using System.IO;
using System.Net;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Security;
using Assimalign.Cohesion.Database.Sql;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

internal sealed class LocalDatabaseProgram : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("cohesion-database-");

    internal string RunDirectory => Path.Combine(_root.FullName, "run");

    internal DatabaseApplicationBuilder CreateBuilder(string environment = "Local", IPAddress? address = null)
    {
        var builder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions { Environment = environment })
        {
            DevelopmentFilesDirectory = RunDirectory,
        };

        // Supply the listener directly because Listen(Uri) requires a positive port.
        builder.AddSqlEngine("orders", sql =>
        {
            sql.AddDatabase("store");
            sql.AddServer(options =>
            {
                options.Listener = TcpConnectionListener.Create(tcp =>
                    tcp.EndPoint = new IPEndPoint(address ?? IPAddress.Loopback, 0));
                if (address is not null)
                {
                    options.Authenticator = DatabaseAuthenticator.AllowAll;
                }
            });
        });
        return builder;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
