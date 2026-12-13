namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes a JSON-RPC failure suitable for display.
/// </summary>
/// <param name="Code">Numeric error code.</param>
/// <param name="Message">Reason for failure.</param>
public sealed record RpcError(int Code, string Message);
