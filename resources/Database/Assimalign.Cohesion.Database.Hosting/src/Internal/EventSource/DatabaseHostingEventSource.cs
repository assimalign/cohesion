using System;
using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.IO;

using Assimalign.Cohesion.Database.Storage;

namespace Assimalign.Cohesion.Database.Hosting.Internal;

/// <summary>
/// Reports the application lifecycle, local connection files, the admin endpoint, health
/// transitions and each attempt to reopen a database its engine reports offline.
/// </summary>
/// <remarks>
/// Internal by the repository's EventSource convention (<c>.claude/rules/event-source.md</c>): a
/// library describes its own behavior through an event source, never a logging dependency. Tools
/// enable it by its assembly name, <c>Assimalign.Cohesion.Database.Hosting</c>; applications
/// forward it into their logging with <c>Assimalign.Cohesion.Logging.EventSource</c>, under the
/// same category name. The engine's own events (a worker's failures, the database it took
/// offline) are on the <c>Assimalign.Cohesion.Database</c> source.
/// </remarks>
[EventSource(Name = "Assimalign.Cohesion.Database.Hosting")]
internal sealed class DatabaseHostingEventSource : EventSource
{
    public static readonly DatabaseHostingEventSource Log = new();

    private DatabaseHostingEventSource()
    {
    }

    /// <summary>
    /// Writes that the application found a database offline and will reopen it.
    /// </summary>
    /// <param name="engine">The engine.</param>
    /// <param name="database">The database's name.</param>
    /// <param name="cause">What took it offline, or null when the engine does not say.</param>
    /// <param name="delay">How long the application waits before its first reopen.</param>
    [NonEvent]
    public void OfflineDatabaseFound(DatabaseEngine engine, string database, StorageOfflineCause? cause, TimeSpan delay)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            OfflineDatabaseFound(engine.Name, database, cause?.ToString() ?? "Unknown", (long)delay.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Writes that a reopen attempt starts.
    /// </summary>
    /// <param name="engine">The engine.</param>
    /// <param name="database">The database's name.</param>
    /// <param name="attempt">The attempt's number for this database, from one.</param>
    [NonEvent]
    public void ReopenAttempted(DatabaseEngine engine, string database, int attempt)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ReopenAttempted(engine.Name, database, attempt);
        }
    }

    /// <summary>
    /// Writes that a reopen succeeded: the database is open again.
    /// </summary>
    /// <param name="engine">The engine.</param>
    /// <param name="database">The database's name.</param>
    /// <param name="attempts">How many attempts it took.</param>
    [NonEvent]
    public void ReopenSucceeded(DatabaseEngine engine, string database, int attempts)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ReopenSucceeded(engine.Name, database, attempts);
        }
    }

    /// <summary>
    /// Writes that a reopen attempt failed, and when the next one runs.
    /// </summary>
    /// <param name="engine">The engine.</param>
    /// <param name="database">The database's name.</param>
    /// <param name="attempt">The failed attempt's number.</param>
    /// <param name="exception">The failure.</param>
    /// <param name="retryDelay">How long the application waits before the next attempt.</param>
    [NonEvent]
    public void ReopenFailed(DatabaseEngine engine, string database, int attempt, Exception exception, TimeSpan retryDelay)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            ReopenFailed(
                engine.Name,
                database,
                attempt,
                exception.GetType().FullName ?? exception.GetType().Name,
                exception.Message,
                (long)retryDelay.TotalMilliseconds);
        }
    }

    /// <summary>
    /// Writes that the application stopped reopening a database without reopening it: it was
    /// dropped, closed by its holder or reopened by someone else, or its engine was disposed.
    /// </summary>
    /// <param name="engine">The engine.</param>
    /// <param name="database">The database's name.</param>
    /// <param name="reason">Why.</param>
    [NonEvent]
    public void ReopenAbandoned(DatabaseEngine engine, string database, string reason)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ReopenAbandoned(engine.Name, database, reason);
        }
    }

    /// <summary>
    /// Writes a failure of the reopen loop itself, which goes on after it.
    /// </summary>
    /// <param name="exception">The failure.</param>
    [NonEvent]
    public void ReopenLoopFailed(Exception exception)
    {
        if (IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            ReopenLoopFailed(exception.GetType().FullName ?? exception.GetType().Name, exception.Message);
        }
    }

    [NonEvent]
    public long LifecycleTimestamp()
        => IsEnabled(EventLevel.Informational, EventKeywords.None) ? Stopwatch.GetTimestamp() : 0;

    [NonEvent]
    public void ApplicationBuilt(DatabaseApplicationContext context, int services)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ApplicationBuilt(context.HostId.ToString(), context.Engines.Count, context.Servers.Count, services);
        }
    }

    [NonEvent]
    public void ApplicationStarting(DatabaseApplicationContext context)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ApplicationStarting(context.HostId.ToString());
        }
    }

    [NonEvent]
    public void ApplicationStarted(DatabaseApplicationContext context, long started)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ApplicationStarted(context.HostId.ToString(), Elapsed(started));
        }
    }

    [NonEvent]
    public void ApplicationStartFailed(DatabaseApplicationContext context, Exception exception)
    {
        if (IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            ApplicationStartFailed(context.HostId.ToString(), exception.GetType().FullName ?? exception.GetType().Name, exception.Message);
        }
    }

    [NonEvent]
    public void ApplicationStopped(DatabaseApplicationContext context, long started)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            ApplicationStopped(context.HostId.ToString(), Elapsed(started));
        }
    }

    [NonEvent]
    public void ApplicationDisposeFailed(DatabaseApplicationContext context, int failureCount, Exception exception)
    {
        if (IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            ApplicationDisposeFailed(context.HostId.ToString(), failureCount, exception.GetType().FullName ?? exception.GetType().Name, exception.Message);
        }
    }

    [NonEvent]
    public void AdminEndpointFailed(Uri endpoint, string operation, Exception exception)
    {
        if (IsEnabled(EventLevel.Error, EventKeywords.None))
        {
            AdminEndpointFailed(endpoint.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped), operation,
                exception.GetType().FullName ?? exception.GetType().Name, exception.Message);
        }
    }

    [NonEvent]
    public void HealthDegraded(DatabaseApplicationContext context, DatabaseEngine engine, string database,
        string reason, StorageOfflineCause? cause, DatabaseProvisioningProgress? progress)
    {
        if (IsEnabled(EventLevel.Warning, EventKeywords.None))
        {
            HealthDegraded(context.HostId.ToString(), engine.Name, database, reason, cause?.ToString() ?? string.Empty,
                Bound(progress?.Operation ?? string.Empty), Bound(progress?.ObjectName ?? string.Empty), progress?.Position ?? 0,
                progress?.StepCount ?? 0, progress?.RowsProcessed ?? -1, progress?.TotalRows ?? -1,
                progress?.FailureCode ?? string.Empty, BoundDetail(progress?.Detail ?? string.Empty));
        }
    }

    [NonEvent]
    public void HealthRestored(DatabaseApplicationContext context, DatabaseEngine engine, string database,
        string reason, StorageOfflineCause? cause, DatabaseProvisioningProgress? progress)
    {
        if (IsEnabled(EventLevel.Informational, EventKeywords.None))
        {
            HealthRestored(context.HostId.ToString(), engine.Name, database, reason, cause?.ToString() ?? string.Empty,
                Bound(progress?.Operation ?? string.Empty), Bound(progress?.ObjectName ?? string.Empty), progress?.Position ?? 0,
                progress?.StepCount ?? 0, progress?.RowsProcessed ?? -1, progress?.TotalRows ?? -1,
                progress?.FailureCode ?? string.Empty, BoundDetail(progress?.Detail ?? string.Empty));
        }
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
            // File-system messages can include the user profile or even a failing parent directory.
            string message = exception.Message.Replace(directory + Path.DirectorySeparatorChar, string.Empty, StringComparison.Ordinal)
                .Replace(directory, "run", StringComparison.Ordinal);
            if (message.Contains(Path.DirectorySeparatorChar) || message.Contains(Path.AltDirectorySeparatorChar))
            {
                message = "The local connection file path is unavailable.";
            }
            ConnectionFileFailed(operation, exception.GetType().FullName ?? exception.GetType().Name, message);
        }
    }

    [Event(1, Level = EventLevel.Warning, Message = "Database '{1}' of engine {0} is offline ({2}); the application reopens it in {3} ms, with backoff.")]
    private void OfflineDatabaseFound(string engineName, string database, string cause, long delayMilliseconds)
        => WriteEvent(1, engineName, database, cause, delayMilliseconds);

    [Event(2, Level = EventLevel.Informational, Message = "Reopening database '{1}' of engine {0}: attempt {2}.")]
    private void ReopenAttempted(string engineName, string database, int attempt)
        => WriteEvent(2, engineName, database, attempt);

    [Event(3, Level = EventLevel.Informational, Message = "Database '{1}' of engine {0} is open again after {2} reopen attempt(s).")]
    private void ReopenSucceeded(string engineName, string database, int attempts)
        => WriteEvent(3, engineName, database, attempts);

    [Event(4, Level = EventLevel.Warning, Message = "Reopening database '{1}' of engine {0} failed on attempt {2}: {3}: {4}. The next attempt runs in {5} ms.")]
    private void ReopenFailed(string engineName, string database, int attempt, string exceptionType, string exceptionMessage, long retryMilliseconds)
        => WriteEvent(4, engineName, database, attempt, exceptionType, exceptionMessage, retryMilliseconds);

    [Event(5, Level = EventLevel.Informational, Message = "Database '{1}' of engine {0} is no longer reopened: {2}.")]
    private void ReopenAbandoned(string engineName, string database, string reason)
        => WriteEvent(5, engineName, database, reason);

    [Event(6, Level = EventLevel.Error, Message = "The database reopen loop failed: {0}: {1}. It goes on.")]
    private void ReopenLoopFailed(string exceptionType, string exceptionMessage)
        => WriteEvent(6, exceptionType, exceptionMessage);

    [Event(7, Level = EventLevel.Informational, Message = "Database application {0} built with {1} engine(s), {2} server(s) and {3} service(s).")]
    private void ApplicationBuilt(string hostId, int engines, int servers, int services)
        => WriteEvent(7, hostId, engines, servers, services);

    [Event(8, Level = EventLevel.Informational, Message = "Database application {0} is starting.")]
    private void ApplicationStarting(string hostId)
        => WriteEvent(8, hostId);

    [Event(9, Level = EventLevel.Informational, Message = "Database application {0} started in {1} ms.")]
    private void ApplicationStarted(string hostId, double durationMilliseconds)
        => WriteEvent(9, hostId, durationMilliseconds);

    [Event(10, Level = EventLevel.Error, Message = "Database application {0} failed to start: {1}: {2}")]
    private void ApplicationStartFailed(string hostId, string exceptionType, string exceptionMessage)
        => WriteEvent(10, hostId, exceptionType, exceptionMessage);

    [Event(11, Level = EventLevel.Informational, Message = "Database application {0} stopped in {1} ms.")]
    private void ApplicationStopped(string hostId, double durationMilliseconds)
        => WriteEvent(11, hostId, durationMilliseconds);

    [Event(12, Level = EventLevel.Error, Message = "Database application {0} disposal had {1} failure(s); first: {2}: {3}")]
    private void ApplicationDisposeFailed(string hostId, int failureCount, string exceptionType, string exceptionMessage)
        => WriteEvent(12, hostId, failureCount, exceptionType, exceptionMessage);

    // Ids 13 (ResourceCommandHandled) and 14 (ResourceCommandRejected) stay retired: the resource
    // command handler that raised them was removed with the application-model restart (#1759).

    [Event(15, Level = EventLevel.Error, Message = "Database admin endpoint {0} failed during {1}: {2}: {3}")]
    private void AdminEndpointFailed(string endpoint, string operation, string exceptionType, string exceptionMessage)
        => WriteEvent(15, endpoint, operation, exceptionType, exceptionMessage);

    [Event(16, Level = EventLevel.Warning, Message = "HealthDegraded {1}/{2}: {3} {4}, {5} {6}, step {7} of {8}, {9} of {10} rows. {11} {12}")]
    private void HealthDegraded(string hostId, string engineName, string database, string reason, string cause, string operation, string objectName, int position, int stepCount, long rowsProcessed, long totalRows, string failureCode, string detail)
        => WriteEvent(16, hostId, engineName, database, reason, cause, operation, objectName, position, stepCount, rowsProcessed, totalRows, failureCode, detail);

    [Event(17, Level = EventLevel.Informational, Message = "HealthRestored {1}/{2}: {3} {4}, {5} {6}, step {7} of {8}, {9} of {10} rows. {11} {12}")]
    private void HealthRestored(string hostId, string engineName, string database, string reason, string cause, string operation, string objectName, int position, int stepCount, long rowsProcessed, long totalRows, string failureCode, string detail)
        => WriteEvent(17, hostId, engineName, database, reason, cause, operation, objectName, position, stepCount, rowsProcessed, totalRows, failureCode, detail);

    // Ids 18 (HealthEndpointAssignmentSkipped) and 19 (HealthEndpointOverridden) are retired
    // with implicit health endpoint binding.

    [Event(20, Level = EventLevel.Informational, Message = "Published local connection file {0} with {1} resource(s).")]
    private void ConnectionFilePublished(string fileName, int resourceCount)
        => WriteEvent(20, fileName, resourceCount);

    [Event(21, Level = EventLevel.Informational, Message = "Removed local connection file {0}.")]
    private void ConnectionFileRemoved(string fileName)
        => WriteEvent(21, fileName);

    [Event(22, Level = EventLevel.Warning, Message = "Local connection file operation {0} failed: {1}: {2}")]
    private void ConnectionFileFailed(string operation, string exceptionType, string exceptionMessage)
        => WriteEvent(22, operation, exceptionType, exceptionMessage);

    private static double Elapsed(long started) => started == 0 ? 0 : Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    internal static string BoundDetail(string value) => Bound(value, 4096, 4093);

    private static string Bound(string value, int maxLength = 256, int? prefixLimit = null)
    {
        if (value.Length <= maxLength)
        {
            return value;
        }

        int length = prefixLimit ?? maxLength;
        if (char.IsHighSurrogate(value[length - 1])) { length--; }
        return string.Concat(value.AsSpan(0, length), "...");
    }
}
