using System.Text.Json;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Associates a progress update with the JSON-RPC request that produced it.
/// </summary>
/// <param name="Id">The original request identifier, preserving its JSON type.</param>
/// <param name="Completed">Cumulative units completed, in bytes for file transfers.</param>
/// <param name="Total">Expected units, when known.</param>
/// <param name="Text">Short description to display with the progress indicator.</param>
public sealed record ProgressNotification(JsonElement Id, long Completed, long? Total = null, string? Text = null);
