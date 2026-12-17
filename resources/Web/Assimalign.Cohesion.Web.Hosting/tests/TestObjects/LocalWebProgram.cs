using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Threading;

namespace Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

// Each test has its own environment scope and run directory, even with other programs in process.
internal sealed class LocalWebProgram : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("cohesion-web-run-");
    private readonly IDisposable _scope;

    internal LocalWebProgram(string environment = "Local")
    {
        _scope = AppEnvironment.Enter(AppEnvironmentScope.Create(new Dictionary<string, string>
        {
            [AppEnvironment.Keys.EnvironmentKey] = environment,
        }, CancellationToken.None));
    }

    internal string RunDirectory => Path.Combine(_root.FullName, "run");

    internal WebApplicationBuilder CreateBuilder(params string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
        builder.DevelopmentFilesDirectory = RunDirectory;
        builder.DevelopmentEndPoint = new IPEndPoint(IPAddress.Loopback, 0);
        return builder;
    }

    public void Dispose()
    {
        _scope.Dispose();
        _root.Delete(recursive: true);
    }
}
