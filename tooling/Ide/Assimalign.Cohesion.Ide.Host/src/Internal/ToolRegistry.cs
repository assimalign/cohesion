using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Internal;

internal sealed class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.Ordinal);
    private readonly Dictionary<string, IQueryTool> _languages = new(StringComparer.Ordinal);
    private readonly PanelStore _panels = new();

    internal InitializeResult Initialize(RpcRequest request, IReadOnlyList<ITool> tools)
    {
        InitializeRequest client = Read(request, IdeJsonContext.Default.InitializeRequest);
        if (client.ContractVersion != RpcRequest.ContractVersion)
        {
            throw ToolException.Create(ToolErrorCode.ContractVersionMismatch, string.Format(
                CultureInfo.CurrentCulture, ErrorMessages.VersionMismatch, RpcRequest.ContractVersion));
        }
        if (string.IsNullOrWhiteSpace(client.ClientName) || string.IsNullOrWhiteSpace(client.ClientVersion))
        {
            throw InvalidParameters(request);
        }

        // A rejected configuration may be corrected and retried before any tools start work.
        _tools.Clear();
        _languages.Clear();
        var descriptors = new List<ToolDescriptor>();
        foreach (ITool tool in tools)
        {
            ToolDescriptor descriptor = tool.Descriptor;
            tool.Configure(client.Settings?.GetValueOrDefault(descriptor.Id) ?? default);
            _tools.Add(descriptor.Id, tool);
            if (tool is IQueryTool query)
            {
                foreach (QueryLanguage language in query.Languages)
                {
                    _languages.Add(language.Id, query);
                }
                descriptor = descriptor with { Languages = query.Languages };
            }
            descriptors.Add(descriptor);
        }

        // The SDK stamps the canonical version, optionally followed by commit metadata.
        string version = typeof(ToolServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+', 2)[0];
        return new InitializeResult(RpcRequest.ContractVersion, version, descriptors);
    }

    internal async ValueTask<JsonElement> DispatchAsync(RpcRequest request, IProgress<ToolProgress> progress,
        CancellationToken cancellationToken = default)
    {
        IdeJsonContext json = IdeJsonContext.Default;
        switch (request.Method)
        {
            case "cohesion/tree/children":
                TreeChildren tree = Read(request, json.TreeChildren);
                var children = await Find(tree.ToolId).GetChildrenAsync(tree.Parent, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(children, json.ToolNodeList);

            case "cohesion/tree/branch":
                TreeChildren expansion = Read(request, json.TreeChildren);
                var branch = await Find(expansion.ToolId).GetBranchAsync(expansion.Parent, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(branch, json.TreeBranch);

            case "cohesion/panel/open":
                PanelOpen open = Read(request, json.PanelOpen);
                if (open.NodeId.Value is null || open.ActionId.Value is null)
                {
                    throw InvalidParameters(request);
                }
                ToolPanel panel = await Find(open.ToolId).OpenPanelAsync(open.NodeId, open.ActionId, cancellationToken)
                    .ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(_panels.Retain(panel), json.ToolPanel);

            case "cohesion/command/invoke":
                ToolCommand command = Read(request, json.ToolCommand);
                if (command.CommandId.Value is null || command.Arguments.ValueKind != JsonValueKind.Object)
                {
                    throw InvalidParameters(request);
                }
                ToolCommandResult result = await Find(command.ToolId).InvokeAsync(command, progress, cancellationToken)
                    .ConfigureAwait(false);
                if (result.Panel is not null)
                {
                    result = result with { Panel = _panels.Retain(result.Panel) };
                }
                return JsonSerializer.SerializeToElement(result, json.ToolCommandResult);

            case "cohesion/language/classify":
                var document = Read(request, json.LanguageDocument);
                if (_languages.GetValueOrDefault(document.Language) is not ILanguageTool language)
                {
                    throw InvalidParameters(request);
                }
                var tokens = await language.ClassifyAsync(document, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(tokens, json.LanguageTokenList);

            case "cohesion/query/execute":
                QueryRequest query = Read(request, json.QueryRequest);
                if (query.TargetNodeId.Value is null)
                {
                    throw InvalidParameters(request);
                }
                if (!_languages.TryGetValue(query.Language, out IQueryTool? tool))
                {
                    throw ToolException.Create(ToolErrorCode.InvalidParams, string.Format(
                        CultureInfo.CurrentCulture, ErrorMessages.UnknownLanguage, query.Language));
                }
                if (query.SelectionStart.HasValue != query.SelectionEnd.HasValue ||
                    query.SelectionStart < 0 || query.SelectionStart > query.SelectionEnd ||
                    query.SelectionEnd > query.Text.Length)
                {
                    throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.InvalidSelection);
                }
                ToolPanel results = await tool.ExecuteAsync(query, cancellationToken).ConfigureAwait(false);
                return JsonSerializer.SerializeToElement(_panels.Retain(results), json.ToolPanel);

            case "cohesion/panel/rows":
                return JsonSerializer.SerializeToElement(_panels.Read(Read(request, json.PanelRows)), json.RowPage);

            default:
                throw ToolException.Create(ToolErrorCode.MethodNotFound, string.Format(
                    CultureInfo.CurrentCulture, ErrorMessages.UnknownMethod, request.Method));
        }
    }

    internal void ClosePanel(RpcRequest request) => _panels.Close(Read(request, IdeJsonContext.Default.PanelClose).PanelId);

    internal void Clear() => _panels.Clear();

    internal static T Read<T>(RpcRequest request, JsonTypeInfo<T> type) where T : class
    {
        if (request.Params.ValueKind != JsonValueKind.Object)
        {
            throw InvalidParameters(request);
        }

        try
        {
            return request.Params.Deserialize(type) ?? throw InvalidParameters(request);
        }
        catch (JsonException)
        {
            throw InvalidParameters(request);
        }
    }

    internal static ToolException InvalidParameters(RpcRequest request) => ToolException.Create(
        ToolErrorCode.InvalidParams, string.Format(CultureInfo.CurrentCulture, ErrorMessages.InvalidParameters, request.Method));

    private ITool Find(string id)
    {
        if (!_tools.TryGetValue(id, out ITool? tool))
        {
            throw ToolException.Create(ToolErrorCode.UnknownTool, string.Format(
                CultureInfo.CurrentCulture, ErrorMessages.UnknownTool, id));
        }
        return tool;
    }
}
