using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility.UI;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

// Host notifications and Remote UI callbacks share the control's non-concurrent context.
// Requests can still finish out of order across awaits.
[DataContract]
internal sealed class TreeModel : NotifyPropertyChangedObject
{
    private readonly Func<TreeChildren, CancellationToken, Task<IReadOnlyList<ToolNode>>> _children;
    private readonly Func<TreeChildren, CancellationToken, Task<TreeBranch>> _branch;
    private readonly Func<string, ToolNodeId, ToolAction, CancellationToken, Task> _invoke;
    private readonly Func<Func<CancellationToken, Task>, CancellationToken, Task> _run;
    private readonly TreeNodeModel _root = new();

    public TreeModel(
        Func<TreeChildren, CancellationToken, Task<IReadOnlyList<ToolNode>>> children,
        Func<string, ToolNodeId, ToolAction, CancellationToken, Task> invoke,
        Func<CancellationToken, Task> restart,
        Action cancel,
        Func<Func<CancellationToken, Task>, CancellationToken, Task> run,
        Func<TreeChildren, CancellationToken, Task<TreeBranch>> branch)
    {
        _children = children;
        _branch = branch;
        _invoke = invoke;
        _run = run;
        Restart = new((_, _, token) => restart(token));
        Cancel = new((_, _, _) =>
        {
            cancel();
            return Task.CompletedTask;
        });
        Reload = new((_, _, token) => SelectedTool is { } tool
            ? run(ct => LoadAsync(tool, _root, null, ct), token)
            : Task.CompletedTask);
        ChooseTool = new((parameter, _, token) =>
            parameter is TreeTool tool && tool != SelectedTool && Tools.Contains(tool)
                ? run(ct => SelectAsync(tool, ct), token)
                : Task.CompletedTask);
    }

    [DataMember]
    public ObservableList<TreeTool> Tools { get; } = new();

    [DataMember]
    public TreeTool? SelectedTool { get; private set => SetProperty(ref field, value); }

    [DataMember]
    public ObservableList<TreeNodeModel> Roots => _root.Children;

    [DataMember]
    public ObservableList<TreeAction> RootActions { get; } = new();

    [DataMember]
    public AsyncCommand ChooseTool { get; }

    [DataMember]
    public AsyncCommand Reload { get; }

    [DataMember]
    public AsyncCommand Restart { get; }

    [DataMember]
    public AsyncCommand Cancel { get; }

    [DataMember]
    public bool CanRestart { get; set => SetProperty(ref field, value); }

    [DataMember]
    public bool CanCancel { get; set => SetProperty(ref field, value); }

    [DataMember]
    public string Status { get; set => SetProperty(ref field, value); } = string.Empty;

    [DataMember]
    public double Progress { get; set => SetProperty(ref field, value); }

    [DataMember]
    public double Total { get; set => SetProperty(ref field, value); }

    public Task InitializeAsync(IReadOnlyList<ToolDescriptor> tools, CancellationToken cancellationToken = default)
    {
        Tools.Clear();
        Tools.AddRange(tools.Select(tool => new TreeTool(tool)));
        return SelectAsync(Tools.FirstOrDefault(), cancellationToken);
    }

    public Task RefreshAsync(TreeChanged change, CancellationToken cancellationToken = default)
    {
        if (SelectedTool is not { } tool || change.ToolId != tool.Id)
        {
            return Task.CompletedTask;
        }

        // Unopened branches have no cache to invalidate. Their first expansion will fetch current data.
        TreeNodeModel? parent = change.NodeId is { } id
            ? _root.Descendants().FirstOrDefault(node => node.Id == id)
            : _root;
        return parent is { NeedsLoad: false } ? LoadAsync(tool, parent, null, cancellationToken) : Task.CompletedTask;
    }

    internal string? GetLabel(string toolId, ToolNodeId id) => SelectedTool?.Id == toolId
        ? _root.Descendants().FirstOrDefault(node => node.Id == id)?.Label
        : null;

    internal Task ExpandAsync(TreeTool tool, TreeNodeModel node, CancellationToken cancellationToken = default)
        => tool == SelectedTool && node.Pending is null && (!node.Loaded || node.ReloadOnExpand) && _root.Descendants().Contains(node)
            ? _run(ct => LoadAsync(tool, node, null, ct), cancellationToken)
            : Task.CompletedTask;

    internal Task InvokeAsync(TreeTool tool, TreeNodeModel node, ToolAction action, CancellationToken cancellationToken = default)
        => tool == SelectedTool && node.Id is { } id && _root.Descendants().Contains(node)
            ? _run(ct => _invoke(tool.Id, id, action, ct), cancellationToken)
            : Task.CompletedTask;

    private Task SelectAsync(TreeTool? tool, CancellationToken cancellationToken = default)
    {
        SelectedTool = tool;
        Roots.Clear();
        RootActions.Clear();
        _root.Pending = null;
        _root.Loaded = false;
        return tool is null ? Task.CompletedTask : LoadAsync(tool, _root, null, cancellationToken);
    }

    private async Task LoadAsync(TreeTool tool, TreeNodeModel parent, HashSet<ToolNodeId>? expanded,
        CancellationToken cancellationToken = default)
    {
        object request = new();
        parent.Pending = request;
        try
        {
            var query = new TreeChildren(tool.Id, parent.Id);
            TreeBranch branch = parent.ReloadOnExpand ? await _branch(query, cancellationToken)
                : new(await _children(query, cancellationToken));
            cancellationToken.ThrowIfCancellationRequested();
            if (tool != SelectedTool || parent.Pending != request)
            {
                return;
            }

            if (branch.Parent is { } updated && updated.Id == parent.Id)
            {
                parent.UpdateDetails(updated);
            }

            // The host may invalidate a database above an open folder. Restore only open paths, by opaque id.
            expanded ??= parent.Descendants().Where(node => node.Expanded).Select(node => node.Id!.Value).ToHashSet();
            var nodes = branch.Children.Select(item => new TreeNodeModel(this, tool, item, expanded.Contains(item.Id), parent.Accent)).ToArray();
            parent.Children.Clear();
            parent.Children.AddRange(nodes);
            if (parent.ReloadOnExpand && nodes.Length == 0)
            {
                // Give an empty lazy branch a way to collapse and reopen after data changes.
                parent.Children.Add(new TreeNodeModel { Label = "No items" });
            }
            if (parent == _root)
            {
                RootActions.Clear();
                RootActions.AddRange(nodes.SelectMany(node => node.Actions));
            }
            parent.Loaded = true;

            foreach (TreeNodeModel node in nodes)
            {
                if (parent.Pending != request || tool != SelectedTool)
                {
                    return;
                }
                if (node.Expanded && node.NeedsLoad)
                {
                    await LoadAsync(tool, node, expanded, cancellationToken);
                }
            }
        }
        finally
        {
            if (parent.Pending == request)
            {
                parent.Pending = null;
                if (!parent.Loaded)
                {
                    parent.Expanded = false;
                }
            }
        }
    }
}

[DataContract]
internal sealed class TreeTool
{
    public TreeTool(ToolDescriptor tool)
    {
        Id = tool.Id;
        Title = tool.Title;
        Icon = tool.Icon;
    }

    internal string Id { get; }

    [DataMember]
    public string Title { get; }

    [DataMember]
    public string Icon { get; }
}
