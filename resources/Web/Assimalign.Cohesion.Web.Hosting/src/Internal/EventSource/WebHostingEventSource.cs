using System;
using System.Diagnostics.Tracing;
using System.IO;

using Assimalign.Cohesion.Hosting.Internal;

namespace Assimalign.Cohesion.Web.Hosting.Internal;

[EventSource(Name = "Assimalign.Cohesion.Web.Hosting")]
internal sealed class WebHostingEventSource : EventSource
{
    public static readonly WebHostingEventSource Log = new();

    private WebHostingEventSource()
    {
    }

    [NonEvent]
    public void ConnectionFilePublished(FileInfo file, int resourceCount)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ConnectionFilePublished(file.Name, resourceCount);
        }
    }

    [NonEvent]
    public void ConnectionFileRemoved(FileInfo file)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ConnectionFileRemoved(file.Name);
        }
    }

    [NonEvent]
    public void ConnectionFileFailed(string operation, Exception exception, string directory)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            ConnectionFileFailed(operation, exception.GetType().FullName ?? exception.GetType().Name,
                ConnectionFile.GetFailureMessage(exception, directory));
        }
    }

    [Event(1, Level = EventLevel.Informational, Message = "Published local connection file {0} with {1} resource(s).")]
    private void ConnectionFilePublished(string fileName, int resourceCount)
        => WriteEvent(1, fileName, resourceCount);

    [Event(2, Level = EventLevel.Informational, Message = "Removed local connection file {0}.")]
    private void ConnectionFileRemoved(string fileName)
        => WriteEvent(2, fileName);

    [Event(3, Level = EventLevel.Warning, Message = "Local connection file operation {0} failed: {1}: {2}")]
    private void ConnectionFileFailed(string operation, string exceptionType, string exceptionMessage)
        => WriteEvent(3, operation, exceptionType, exceptionMessage);
}
