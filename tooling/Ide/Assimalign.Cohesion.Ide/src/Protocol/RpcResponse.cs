using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Carries a successful JSON-RPC result.
/// </summary>
/// <param name="Id">Original request identifier.</param>
/// <param name="Result">Method result, including explicit JSON null for shutdown.</param>
/// <param name="Jsonrpc">JSON-RPC version.</param>
public sealed record RpcResponse(
    JsonElement Id,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] JsonElement? Result,
    string Jsonrpc = "2.0");
