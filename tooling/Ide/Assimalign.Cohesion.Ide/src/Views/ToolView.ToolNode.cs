using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Describes a tree item that a shell can expand or act on.
/// </summary>
/// <param name="Id">Stable node identifier.</param>
/// <param name="Label">Display label.</param>
/// <param name="Icon">Semantic icon identifier.</param>
/// <param name="HasChildren">Whether the item can be expanded.</param>
/// <param name="Context">Value used to select context menus.</param>
/// <param name="Actions">Available actions in display order.</param>
/// <param name="Description">Muted text beside the label.</param>
/// <param name="Properties">Ordered name and value pairs for the selected item's details.</param>
/// <param name="ReloadOnExpand">Whether reopening this item requests a fresh branch, which may update its details.</param>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ToolNode), "node")]
public record ToolNode(
    ToolNodeId Id,
    string Label,
    string Icon,
    bool HasChildren,
    string Context,
    IReadOnlyList<ToolAction> Actions,
    string? Description = null,
    IReadOnlyList<ToolProperty>? Properties = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ReloadOnExpand = false) : ToolView;
