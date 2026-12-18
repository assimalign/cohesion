using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide.Host.Tests;

internal class FakeTool : IQueryTool
{
    private readonly Channel<ToolNodeId?> _changes = Channel.CreateUnbounded<ToolNodeId?>();

    internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal bool Cancelled { get; private set; }
    internal bool CancelledBeforeDisposal { get; private set; }
    internal int Disposals { get; private set; }
    internal JsonElement Settings { get; private set; }
    internal IProgress<ToolProgress>? Reporter { get; private set; }

    public ToolDescriptor Descriptor { get; } = new("fake", "Fake", "folder");
    public virtual IReadOnlyList<QueryLanguage> Languages { get; } = [new QueryLanguage("fake", "Test", "Sample")];

    public void Configure(JsonElement settings) => Settings = settings;

    public async ValueTask<IReadOnlyList<ToolNode>> GetChildrenAsync(ToolNodeId? parent,
        CancellationToken cancellationToken = default)
    {
        switch (parent?.Value)
        {
            case "missing":
                throw ToolException.Create(ToolErrorCode.UnknownNode, parent.Value.Value);
            case "fault":
                throw new InvalidOperationException();
            case "slow":
                Started.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                finally
                {
                    Cancelled = cancellationToken.IsCancellationRequested;
                }
                break;
        }
        return [new ToolNode("root", "Root", "folder", false, "test", [])];
    }

    public async ValueTask<TreeBranch> GetBranchAsync(ToolNodeId? parent, CancellationToken cancellationToken = default)
        => new(await GetChildrenAsync(parent, cancellationToken).ConfigureAwait(false));

    public ValueTask<ToolPanel> OpenPanelAsync(ToolNodeId node, ToolActionId action,
        CancellationToken cancellationToken = default) => ValueTask.FromResult(Panel(10_001));

    public ValueTask<ToolCommandResult> InvokeAsync(ToolCommand command, IProgress<ToolProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (command.CommandId.Value == "progress")
        {
            Reporter = progress;
            for (int completed = 0; completed <= 1000; completed++)
            {
                progress?.Report(new ToolProgress(completed, 1000, "Uploading sample.bin"));
            }
        }
        else if (command.CommandId.Value == "fail")
        {
            progress?.Report(new ToolProgress(42));
            progress?.Report(new ToolProgress(42));
            throw new InvalidOperationException();
        }
        return ValueTask.FromResult(new ToolCommandResult(Panel(3)));
    }

    public ValueTask<ToolPanel> ExecuteAsync(QueryRequest request, CancellationToken cancellationToken = default)
        => ValueTask.FromResult(Panel(201, request.TargetNodeId.Value));

    private static ToolPanel Panel(int count, string id = "panel")
    {
        string[][] rows = [.. Enumerable.Range(0, count).Select(index => new[] { index.ToString(CultureInfo.InvariantCulture) })];
        return new ToolPanel(id, "Results",
        [
            new TableView("table", [new TableColumn("index", "Int32")], rows, count),
            new MessagesView([new ToolMessage(ToolMessageSeverity.Info, "complete")])
        ]);
    }

    internal void Change(ToolNodeId? node) => _changes.Writer.TryWrite(node);

    public IAsyncEnumerable<ToolNodeId?> WatchChangesAsync(CancellationToken cancellationToken = default) =>
        _changes.Reader.ReadAllAsync(cancellationToken);

    public ValueTask DisposeAsync()
    {
        Disposals++;
        CancelledBeforeDisposal = Cancelled;
        return ValueTask.CompletedTask;
    }
}
