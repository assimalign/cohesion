using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Hosting.Internal;
using Assimalign.Cohesion.Ide.Web.Internal;

namespace Assimalign.Cohesion.Ide.Web;

/// <summary>
/// Discovers local Web applications, browses their routes or OpenAPI operations and runs bound HTTP requests.
/// </summary>
public sealed class WebTool : ILanguageTool
{
    private readonly LocalWebTree _local;

    /// <summary>
    /// Creates a tool that scans the current user's run directory when Running locally is expanded.
    /// </summary>
    public WebTool() : this(DevelopmentDirectory.DefaultRoot, TimeSpan.FromSeconds(2))
    {
    }

    internal WebTool(string? directory, TimeSpan scanInterval)
    {
        _local = new LocalWebTree(directory, scanInterval);
    }

    /// <inheritdoc />
    public ToolDescriptor Descriptor { get; } = new("cohesion.web", "Web APIs", "connection");

    /// <inheritdoc />
    public IReadOnlyList<QueryLanguage> Languages { get; } = [new("http", "HTTP request", "Web")];

    /// <inheritdoc />
    public void Configure(JsonElement settings) { }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<ToolNode>> GetChildrenAsync(ToolNodeId? parent, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (parent is null) { return ValueTask.FromResult<IReadOnlyList<ToolNode>>([LocalWebTree.Root]); }
        if (parent == LocalWebTree.Root.Id) { return ValueTask.FromResult(_local.Expand(cancellationToken)); }
        return Find(parent.Value).ChildrenAsync(parent.Value, cancellationToken);
    }

    /// <inheritdoc />
    /// <exception cref="ObjectDisposedException">The local application list was requested after disposal.</exception>
    public async ValueTask<TreeBranch> GetBranchAsync(ToolNodeId? parent, CancellationToken cancellationToken = default)
        => new(await GetChildrenAsync(parent, cancellationToken).ConfigureAwait(false));

    /// <inheritdoc />
    public ValueTask<ToolPanel> OpenPanelAsync(ToolNodeId node, ToolActionId action, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException">The command is null.</exception>
    public ValueTask<ToolCommandResult> InvokeAsync(ToolCommand command, IProgress<ToolProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        cancellationToken.ThrowIfCancellationRequested();
        if (command.ToolId == Descriptor.Id && command.CommandId != default && command.NodeId is { } node)
        {
            if (command.CommandId.Value == "web.local.refresh" && node == LocalWebTree.Root.Id)
            {
                _local.Scan(notify: true, cancellationToken);
                return ValueTask.FromResult(new ToolCommandResult(ChangedNodes: [node]));
            }
            if (command.CommandId.Value == "web.request.new")
            {
                return ValueTask.FromResult(new ToolCommandResult(OpenDocument: Find(node).Open(node)));
            }
        }
        throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ActionInvalid);
    }

    /// <inheritdoc />
    /// <exception cref="ArgumentNullException">The request or its text is null.</exception>
    public ValueTask<ToolPanel> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(request.Text);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Language != "http" || request.SelectionStart.HasValue != request.SelectionEnd.HasValue
            || request.SelectionStart < 0 || request.SelectionStart > request.SelectionEnd || request.SelectionEnd > request.Text.Length)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.RequestInvalid);
        }
        _local.Scan(notify: true, cancellationToken);
        var program = Find(request.TargetNodeId);
        if (program.Node.Id != request.TargetNodeId)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.RequestInvalid);
        }
        return RequestRunner.RunAsync(request, program.File.Endpoints, cancellationToken);
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<LanguageToken>> ClassifyAsync(LanguageDocument document,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(HttpLanguage.Classify(new HttpDocument(document.Text, cancellationToken), cancellationToken));

    /// <inheritdoc />
    public ValueTask<LanguageCompletionList> CompleteAsync(LanguageDocument document, int offset,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(HttpLanguage.Complete(new HttpDocument(document.Text, cancellationToken), offset,
            CurrentPaths(document.TargetNodeId, cancellationToken)));

    // Only path completion enumerates this sequence. A restart can happen between timer ticks.
    private IEnumerable<string> CurrentPaths(ToolNodeId? target, CancellationToken cancellationToken)
    {
        if (target is not { } id) { yield break; }
        _local.Scan(notify: true, cancellationToken);
        if (_local.Find(id) is { } program)
        {
            foreach (string path in program.Paths) { yield return path; }
        }
    }

    /// <inheritdoc />
    public ValueTask<IReadOnlyList<LanguageDiagnostic>> AnalyzeAsync(LanguageDocument document,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult<IReadOnlyList<LanguageDiagnostic>>([]);

    /// <inheritdoc />
    public ValueTask<LanguageHover?> HoverAsync(LanguageDocument document, int offset, CancellationToken cancellationToken = default)
        => ValueTask.FromResult<LanguageHover?>(null);

    /// <inheritdoc />
    public IAsyncEnumerable<ToolNodeId?> WatchChangesAsync(CancellationToken cancellationToken = default)
        => _local.WatchChangesAsync(cancellationToken);

    /// <inheritdoc />
    public ValueTask DisposeAsync() => _local.DisposeAsync();

    private WebProgram Find(ToolNodeId node)
        => _local.Find(node) ?? throw ToolException.Create(ToolErrorCode.UnknownNode, ErrorMessages.NodeUnknown);
}
