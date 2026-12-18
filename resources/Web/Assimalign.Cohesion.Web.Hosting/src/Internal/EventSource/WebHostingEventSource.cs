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
    public void DevelopmentFilesPublished(DirectoryInfo folder, int fileCount)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            DevelopmentFilesPublished(folder.Name, fileCount);
        }
    }

    [NonEvent]
    public void DevelopmentFilesRemoved(DirectoryInfo folder)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            DevelopmentFilesRemoved(folder.Name);
        }
    }

    [NonEvent]
    public void DevelopmentFilesFailed(string operation, Exception exception, string directory)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            DevelopmentFilesFailed(operation, exception.GetType().FullName ?? exception.GetType().Name,
                DevelopmentDirectory.GetFailureMessage(exception, directory));
        }
    }

    [Event(1, Level = EventLevel.Informational, Message = "Published development folder {0} with {1} file(s).")]
    private void DevelopmentFilesPublished(string folderName, int fileCount)
        => WriteEvent(1, folderName, fileCount);

    [Event(2, Level = EventLevel.Informational, Message = "Removed development folder {0}.")]
    private void DevelopmentFilesRemoved(string folderName)
        => WriteEvent(2, folderName);

    [Event(3, Level = EventLevel.Warning, Message = "Development files operation {0} failed: {1}: {2}")]
    private void DevelopmentFilesFailed(string operation, string exceptionType, string exceptionMessage)
        => WriteEvent(3, operation, exceptionType, exceptionMessage);
}
