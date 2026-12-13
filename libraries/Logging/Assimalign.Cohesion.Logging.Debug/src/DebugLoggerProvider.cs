using System;
using System.Diagnostics;
using System.IO;

using Assimalign.Cohesion.Logging.Internal;

namespace Assimalign.Cohesion.Logging;

/// <summary>
/// <see cref="ILoggerProvider"/> that writes compact text through <see cref="Debugger.Log"/>
/// or delivers structured entries to a caller-supplied writer.
/// </summary>
/// <remarks>
/// The built-in path writes when <see cref="Debugger.IsLogging"/> is true in either build
/// configuration. A configured writer receives enabled entries regardless of debugger attachment.
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DebugLoggerProvider {Name,nq}")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(DebugView))]
public sealed class DebugLoggerProvider : LoggerProvider
{
    private readonly DebugLoggerOptions _options;

    /// <summary>
    /// Initializes a provider with default options.
    /// </summary>
    public DebugLoggerProvider()
        : this(new DebugLoggerOptions())
    {
    }

    /// <summary>
    /// Initializes a provider with the supplied options.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    public DebugLoggerProvider(DebugLoggerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public override string Name => "Debug";

    /// <inheritdoc />
    protected override Logger CreateCore(string category) => new DebugLogger(category, this);

    internal bool IsEnabledFor(LogLevel level)
    {
        if (IsDisposed || level == LogLevel.None)
        {
            return false;
        }

        if (_options.EmitOnlyWhenDebuggerAttached && _options.Writer is null && !Debugger.IsAttached)
        {
            return false;
        }

        return true;
    }

    internal void Write(ILoggerEntry entry)
    {
        if (!IsEnabledFor(entry.Level))
        {
            return;
        }

        if (_options.Writer is { } writer)
        {
            try
            {
                writer(entry);
            }
            catch
            {
                // Isolate callback failures from the logging pipeline.
            }

            return;
        }

        if (Debugger.IsLogging())
        {
            using StringWriter output = new();
            LogEntryTextFormatter.Write(entry, output, _options.IncludeAttributes, _options.IncludeException);
            Debugger.Log(0, entry.Category, output.ToString());
        }
    }

    private sealed class DebugView
    {
        private readonly DebugLoggerProvider _target;

        public DebugView(DebugLoggerProvider value)
        {
            _target = value;
        }

        public string Name => _target.Name;
    }
}
