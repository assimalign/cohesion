using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

// Deviates from the RootNamespace rule: shared source keeps its owning namespace in each consumer.
namespace Assimalign.Cohesion.Logging.Internal;

internal static class LogEntryTextFormatter
{
    private const string categoryPrefix = "Assimalign.Cohesion.";
    private const string continuationIndent = "                   ";

    internal static void Write(
        ILoggerEntry entry,
        TextWriter writer,
        bool includeAttributes,
        bool includeException,
        bool includeParentId = false)
    {
        writer.Write(entry.Timestamp.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture));
        writer.Write(' ');
        writer.Write(FormatLevel(entry.Level));
        writer.Write(' ');

        string category = entry.Category;
        if (category.Length > categoryPrefix.Length && category.StartsWith(categoryPrefix, StringComparison.Ordinal))
        {
            writer.Write(category.AsSpan(categoryPrefix.Length));
        }
        else
        {
            writer.Write(category);
        }

        writer.Write(": ");
        writer.WriteLine(entry.Message);

        WriteDetails(writer, includeAttributes ? entry.Attributes : null, includeParentId ? entry.ParentId : null);

        if (includeException && entry.Exception is { } exception)
        {
            using StringReader lines = new(exception.ToString());
            while (lines.ReadLine() is { } line)
            {
                writer.Write(continuationIndent);
                writer.WriteLine(line);
            }
        }
    }

    private static void WriteDetails(TextWriter writer, IReadOnlyDictionary<string, object?>? attributes, LogId? parentId)
    {
        if (attributes is not { Count: > 0 } && parentId is null)
        {
            return;
        }

        string separator = continuationIndent;
        if (attributes is not null)
        {
            foreach (var pair in attributes)
            {
                writer.Write(separator);
                writer.Write(pair.Key);
                writer.Write('=');
                writer.Write(pair.Value is null ? "null" : pair.Value.ToString());
                separator = ", ";
            }
        }

        if (parentId is { } id)
        {
            writer.Write(separator);
            writer.Write("parentId=");
            writer.Write(id.ToString());
        }

        writer.WriteLine();
    }

    private static string FormatLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO ",
        LogLevel.Warning => "WARN ",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRIT ",
        LogLevel.Event => "EVENT",
        LogLevel.None => "NONE ",
        _ => level.ToString().ToUpperInvariant().PadRight(5),
    };
}
