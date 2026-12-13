namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes the latest progress of one command, independent of the transport.
/// </summary>
/// <param name="Completed">Cumulative units completed, in bytes for file transfers.</param>
/// <param name="Total">Expected units, when known.</param>
/// <param name="Text">Short description of the ongoing work.</param>
public sealed record ToolProgress(long Completed, long? Total = null, string? Text = null);
