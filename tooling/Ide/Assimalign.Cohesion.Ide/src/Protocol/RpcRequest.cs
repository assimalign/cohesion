using System.Text.Json;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Carries a JSON-RPC request or notification in either direction.
/// </summary>
/// <param name="Jsonrpc">JSON-RPC version, always 2.0.</param>
/// <param name="Method">Method name.</param>
/// <param name="Id">Request identifier, undefined for notifications.</param>
/// <param name="Params">Method parameters, undefined if omitted.</param>
public sealed record RpcRequest(
    string Jsonrpc,
    string Method,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Id = default,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] JsonElement Params = default)
{
    /// <summary>
    /// Current Cohesion IDE contract version negotiated during initialization.
    /// </summary>
    public const int ContractVersion = 1;
}
