using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Web.Hosting.Tests.TestObjects;

// Registered last to observe the boundaries of the server phase in both directions.
internal sealed class ObservingServer : IWebApplicationServer
{
    private readonly string _directory;

    internal ObservingServer(string directory)
    {
        _directory = directory;
    }

    internal bool? VisibleOnStart { get; private set; }
    internal bool? VisibleOnStop { get; private set; }

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        VisibleOnStart = IsPublished();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        VisibleOnStop = IsPublished();
        return Task.CompletedTask;
    }

    private bool IsPublished() => DevelopmentDirectory.EnumerateFolders(_directory)
        .Any(folder => File.Exists(Path.Combine(folder, DevelopmentManifest.FileName)));
}
