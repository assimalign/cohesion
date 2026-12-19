using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.Ide;

/// <summary>
/// Supplies a resource tree, panels and commands for the lifetime of one IDE window.
/// </summary>
public interface ITool : IAsyncDisposable
{
    /// <summary>
    /// Gets the identity and presentation advertised during initialization.
    /// </summary>
    ToolDescriptor Descriptor { get; }

    /// <summary>
    /// Applies the client's settings before any tree or command requests.
    /// </summary>
    /// <param name="settings">The tool's JSON settings, or an undefined element when omitted.</param>
    /// <exception cref="ToolException">The tool rejects the supplied settings.</exception>
    void Configure(JsonElement settings);

    /// <summary>
    /// Lists the immediate children of a tree node.
    /// </summary>
    /// <param name="parent">The parent identifier, or null to request the roots.</param>
    /// <param name="cancellationToken">Cancels enumeration.</param>
    /// <returns>The children in display order.</returns>
    /// <exception cref="ToolException">The parent is unknown.</exception>
    /// <exception cref="OperationCanceledException">Enumeration was cancelled.</exception>
    ValueTask<IReadOnlyList<ToolNode>> GetChildrenAsync(ToolNodeId? parent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the immediate children of a tree node and reports any changes to its descriptor.
    /// </summary>
    /// <param name="parent">The parent identifier, or null to request the roots.</param>
    /// <param name="cancellationToken">Cancels enumeration.</param>
    /// <returns>
    /// A branch containing the children in display order. <see cref="TreeBranch.Parent"/> is the
    /// updated descriptor, or null when the parent is unchanged or the roots were requested.
    /// </returns>
    /// <exception cref="ToolException">The parent is unknown.</exception>
    /// <exception cref="OperationCanceledException">Enumeration was cancelled.</exception>
    ValueTask<TreeBranch> GetBranchAsync(ToolNodeId? parent, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens the panel associated with a tree action.
    /// </summary>
    /// <param name="node">The selected node.</param>
    /// <param name="action">The panel action advertised by the node.</param>
    /// <param name="cancellationToken">Cancels the action.</param>
    /// <returns>The ordered views for the panel.</returns>
    /// <exception cref="ToolException">The node or its action is invalid.</exception>
    /// <exception cref="OperationCanceledException">The action was cancelled.</exception>
    ValueTask<ToolPanel> OpenPanelAsync(ToolNodeId node, ToolActionId action, CancellationToken cancellationToken = default);

    /// <summary>
    /// Executes a command from the tree, a form or a panel.
    /// </summary>
    /// <param name="command">The command, its target and the arguments collected by the shell.</param>
    /// <param name="progress">Optional reporter for cumulative progress during this command.</param>
    /// <param name="cancellationToken">Cancels the command.</param>
    /// <returns>The presentation changes requested by the command.</returns>
    /// <exception cref="ToolException">The command, target or arguments are invalid.</exception>
    /// <exception cref="OperationCanceledException">The command was cancelled.</exception>
    ValueTask<ToolCommandResult> InvokeAsync(ToolCommand command, IProgress<ToolProgress>? progress = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reports tree changes for the host to forward to the shell.
    /// </summary>
    /// <param name="cancellationToken">Ends the subscription.</param>
    /// <returns>Parents to refresh, or null to refresh the whole tree.</returns>
    /// <exception cref="OperationCanceledException">The subscription was cancelled.</exception>
    IAsyncEnumerable<ToolNodeId?> WatchChangesAsync(CancellationToken cancellationToken = default);
}
