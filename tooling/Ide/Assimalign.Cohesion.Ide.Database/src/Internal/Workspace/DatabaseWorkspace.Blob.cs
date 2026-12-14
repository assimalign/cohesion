using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class DatabaseWorkspace
{
    private readonly Dictionary<ToolNodeId, ToolNode> _openedContainers = [];
    private readonly Dictionary<ToolNodeId, ToolNode> _listedContainers = [];

    private async ValueTask<IReadOnlyList<ToolNode>> GetBlobChildrenAsync(CancellationToken cancellationToken = default)
    {
        var children = new List<ToolNode>();
        try
        {
            var connection = await _session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
            await foreach (var container in connection.GetContainersAsync(cancellationToken).ConfigureAwait(false))
            {
                children.Add(CreateContainerNode(container.Name, Properties(
                    ("Owner", container.Owner), ("Owning schema", container.OwningSchema ?? "None"))));
            }
        }
        catch (BlobClientException exception) when (IsContainerListingUnsupported(exception))
        {
            return [.. _openedContainers.Values];
        }

        // A listing can fail after yielding rows. Register targets only after completion.
        foreach (var child in children)
        {
            _listedContainers[child.Id] = child;
        }
        children.AddRange(GetUnlistedOpenedContainers());
        return children;
    }

    // The client exposes neither the negotiated capabilities nor a distinct error code for this refusal.
    internal static bool IsContainerListingUnsupported(BlobClientException exception)
        => exception.Code == ProtocolErrorCode.ExecutionFailure && exception.Message.StartsWith("CB07001", StringComparison.Ordinal);

    private ToolNode? FindContainer(ToolNodeId node)
        => _listedContainers.GetValueOrDefault(node) ?? _openedContainers.GetValueOrDefault(node);

    private IEnumerable<ToolNode> GetUnlistedOpenedContainers()
        => _openedContainers.Values.Where(container => !_listedContainers.ContainsKey(container.Id))
            .Select(container => container with { Description = "Opened by name" });

    private ToolNode CreateContainerNode(string name, IReadOnlyList<ToolProperty>? properties = null)
        => new($"{_database.Id}/containers/{Uri.EscapeDataString(name)}", name, "container", false, "container",
            [new("database.blob.browse", "Browse blobs", "blob", true),
                new(BlobBrowser.UploadFilesCommand, "Upload files...", "upload", InvokesCommand: true, AcceptsFiles: true)],
            Properties: properties);
}
