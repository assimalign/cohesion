using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;

using Microsoft.VisualStudio.Extensibility.UI;

using Assimalign.Cohesion.Ide;

namespace Assimalign.Cohesion.VisualStudio.Internal;

[DataContract]
internal sealed class TreeNodeModel : NotifyPropertyChangedObject
{
    private readonly Func<Task>? _expand;

    // The hidden root and transient loading rows have no host id or executable actions.
    internal TreeNodeModel() { }

    public TreeNodeModel(TreeModel tree, TreeTool tool, ToolNode node, bool expanded, ModelAccent? parentAccent = null)
    {
        Id = node.Id;
        Label = node.Label;
        Icon = node.Icon;
        Accent = ModelAccent.FromIcon(node.Icon) ?? parentAccent;
        ReloadOnExpand = node.ReloadOnExpand;
        UpdateDetails(node);
        Actions = node.Actions.Select(action => new TreeAction(action.Title, action.Icon, action.IsDefault,
            new AsyncCommand((_, _, token) => tree.InvokeAsync(tool, this, action, token)))).ToArray();
        DefaultAction = Actions.FirstOrDefault(action => action.IsDefault)?.Command;

        if (node.HasChildren)
        {
            // WPF shows the expander only when an item has children.
            Children.Add(new TreeNodeModel());
            Expanded = expanded;
            _expand = () => tree.ExpandAsync(tool, this);
        }
    }

    internal ToolNodeId? Id { get; }

    internal object? Pending { get; set; }

    internal bool Loaded { get; set; }

    internal bool NeedsLoad => !Loaded && Pending is null;

    internal bool ReloadOnExpand { get; }

    [DataMember]
    public string Label { get; init; } = "Loading…";

    [DataMember]
    public string? Description { get; private set => SetProperty(ref field, value); }

    [DataMember]
    public TreeProperty[] Details { get; private set => SetProperty(ref field, value); } = [];

    [DataMember]
    public string Icon { get; } = "info";

    [DataMember]
    public ModelAccent? Accent { get; }

    [DataMember]
    public bool Expanded
    {
        get;
        set
        {
            if (SetProperty(ref field, value) && value && _expand is not null)
            {
                // WPF's two-way expansion binding is synchronous. The session tracks and reports this operation.
                _ = _expand();
            }
        }
    }

    [DataMember]
    public ObservableList<TreeNodeModel> Children { get; } = new();

    [DataMember]
    public TreeAction[] Actions { get; } = [];

    [DataMember]
    public bool HasActions => Actions.Length != 0;

    [DataMember]
    public AsyncCommand? DefaultAction { get; }

    internal void UpdateDetails(ToolNode node)
    {
        Description = node.Description;
        Details = [new("Name", node.Label), new("Type", node.Context),
            .. (node.Properties ?? []).Select(property => new TreeProperty(property.Name, property.Value))];
    }

    internal IEnumerable<TreeNodeModel> Descendants()
    {
        foreach (TreeNodeModel child in Children)
        {
            if (child.Id.HasValue)
            {
                yield return child;
                foreach (TreeNodeModel descendant in child.Descendants())
                {
                    yield return descendant;
                }
            }
        }
    }
}

[DataContract]
internal sealed record TreeProperty(
    [property: DataMember] string Name,
    [property: DataMember] string Value);

[DataContract]
internal sealed record TreeAction(
    [property: DataMember] string Title,
    [property: DataMember] string Icon,
    [property: DataMember] bool IsDefault,
    [property: DataMember] AsyncCommand Command);
