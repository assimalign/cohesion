using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Supplies the source-generated wire metadata shared by the host and its clients.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(IReadOnlyList<ToolNode>), TypeInfoPropertyName = "ToolNodeList")]
[JsonSerializable(typeof(ToolView))]
[JsonSerializable(typeof(ChoiceView))]
[JsonSerializable(typeof(ToolChoice))]
[JsonSerializable(typeof(ToolDescriptor))]
[JsonSerializable(typeof(ToolPanel))]
[JsonSerializable(typeof(ToolCommandResult))]
[JsonSerializable(typeof(ToolCommand))]
[JsonSerializable(typeof(QueryRequest))]
[JsonSerializable(typeof(LanguageDocument))]
[JsonSerializable(typeof(IReadOnlyList<LanguageToken>), TypeInfoPropertyName = "LanguageTokenList")]
[JsonSerializable(typeof(RpcRequest))]
[JsonSerializable(typeof(RpcResponse))]
[JsonSerializable(typeof(RpcFailure))]
[JsonSerializable(typeof(RpcError))]
[JsonSerializable(typeof(InitializeRequest))]
[JsonSerializable(typeof(InitializeResult))]
[JsonSerializable(typeof(DocumentBind))]
[JsonSerializable(typeof(DocumentUnbind))]
[JsonSerializable(typeof(TreeChildren))]
[JsonSerializable(typeof(TreeBranch))]
[JsonSerializable(typeof(TreeChanged))]
[JsonSerializable(typeof(ProgressNotification))]
[JsonSerializable(typeof(PanelOpen))]
[JsonSerializable(typeof(PanelRows))]
[JsonSerializable(typeof(PanelClose))]
[JsonSerializable(typeof(RowPage))]
[JsonSerializable(typeof(CancelRequest))]
public sealed partial class IdeJsonContext : JsonSerializerContext;
