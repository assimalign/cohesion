using System;

namespace Assimalign.Cohesion.Logging;

/// <summary>
/// Configuration shape for <see cref="DebugLoggerProvider"/>.
/// </summary>
public sealed class DebugLoggerOptions
{
    /// <summary>
    /// When <see langword="true"/>, the provider checks for an attached debugger when deciding
    /// whether an entry is enabled. Defaults to <see langword="true"/>.
    /// </summary>
    /// <remarks>
    /// This option applies to the default debugger path, which writes when debugger logging is
    /// available. A configured <see cref="Writer"/> receives enabled entries regardless of debugger attachment.
    /// </remarks>
    public bool EmitOnlyWhenDebuggerAttached { get; set; } = true;

    /// <summary>
    /// When <see langword="true"/>, the built-in formatter writes structured attributes on
    /// an indented continuation line. Defaults to <see langword="false"/>.
    /// </summary>
    public bool IncludeAttributes { get; set; }

    /// <summary>
    /// When <see langword="true"/>, the built-in formatter writes the entry's exception on
    /// indented continuation lines. Defaults to <see langword="true"/>.
    /// </summary>
    public bool IncludeException { get; set; } = true;

    /// <summary>
    /// Optional callback that receives each enabled <see cref="ILoggerEntry"/> directly.
    /// </summary>
    /// <remarks>
    /// The callback receives the original entry and controls how to render it.
    /// <see cref="IncludeAttributes"/> and <see cref="IncludeException"/> apply only to text
    /// sent to the debugger.
    /// </remarks>
    public Action<ILoggerEntry>? Writer { get; set; }
}
