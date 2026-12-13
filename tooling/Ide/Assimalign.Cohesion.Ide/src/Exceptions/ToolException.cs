using System;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Reports a failure that the host can present to the shell as a JSON-RPC error.
/// </summary>
public sealed class ToolException : Exception
{
    private ToolException(ToolErrorCode code, string message) : base(message)
    {
        Code = code;
    }

    /// <summary>
    /// Gets the protocol error to return to the client.
    /// </summary>
    public ToolErrorCode Code { get; }

    /// <summary>
    /// Creates a failure with a diagnostic safe to display in the IDE.
    /// </summary>
    /// <param name="code">The protocol error.</param>
    /// <param name="message">The reason for the failure.</param>
    /// <returns>The failure to throw.</returns>
    public static ToolException Create(ToolErrorCode code, string message) => new(code, message);
}
