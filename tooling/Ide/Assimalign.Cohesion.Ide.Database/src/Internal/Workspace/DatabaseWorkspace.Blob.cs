using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Database.Blob.Protocol;
using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Ide.Database.Internal;

internal sealed partial class DatabaseWorkspace
{
    private const string blobStatisticsAction = "database.blob.statistics";
    private const string blobStatisticsTitle = "Container statistics";
    private readonly Dictionary<ToolNodeId, ToolNode> _openedContainers = [];
    private readonly Dictionary<ToolNodeId, ToolNode> _listedContainers = [];
    private ToolNodeId? _blobStatisticsNode;

    private async ValueTask<IReadOnlyList<ToolNode>> GetBlobChildrenAsync(CancellationToken cancellationToken = default)
    {
        var children = new List<ToolNode>();
        var connection = await _session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
        await foreach (var container in connection.GetContainersAsync(cancellationToken).ConfigureAwait(false))
        {
            children.Add(CreateContainerNode(container.Name, Properties(
                ("Owner", container.Owner), ("Owning schema", container.OwningSchema ?? "None"))));
        }

        // A listing can fail after yielding rows. Register targets only after completion.
        foreach (var child in children)
        {
            _listedContainers[child.Id] = child;
        }
        children.AddRange(GetUnlistedOpenedContainers());
        return children;
    }

    private ToolNode BlobStatisticsNode(ToolNodeId system)
    {
        ToolNodeId id = $"{system}/container-statistics";
        _blobStatisticsNode = id;
        return new ToolNode(id, blobStatisticsTitle, "system", false, "statistics",
            [new(blobStatisticsAction, "Show statistics", "table", true)]);
    }

    private async ValueTask<ToolPanel> GetBlobStatisticsAsync(string panelId, CancellationToken cancellationToken = default)
    {
        const int limit = 100;
        var names = new List<string>();
        var rows = new List<string[]>();
        int total = 0;
        var connection = await _session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
        // Drain the listing before starting another exchange. Only the first 100 names
        // need a catalog walk, but the host needs the full count to signal truncation.
        await foreach (var container in connection.GetContainersAsync(cancellationToken).ConfigureAwait(false))
        {
            if (++total <= limit)
            {
                names.Add(container.Name);
            }
        }

        foreach (string name in names)
        {
            BlobContainerStatistics statistics;
            try
            {
                statistics = await connection.GetContainerStatisticsAsync(name, cancellationToken).ConfigureAwait(false);
            }
            catch (BlobClientException exception) when (exception.Code == ProtocolErrorCode.ExecutionFailure && !connection.IsOpen)
            {
                // A missing container closes the rental with the same code as other server
                // errors. Skip it only if a fresh listing confirms it has disappeared.
                connection = await _session.ConnectAsync<BlobConnection>(cancellationToken).ConfigureAwait(false);
                if (await ContainerExistsAsync(connection, name, cancellationToken).ConfigureAwait(false))
                {
                    throw;
                }
                total--;
                continue;
            }

            rows.Add([name, statistics.BlobCount.ToString(CultureInfo.InvariantCulture),
                statistics.TotalBytes.ToString(CultureInfo.InvariantCulture), Bytes.FormatSize(statistics.TotalBytes, binary: true),
                statistics.LastModified?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture) ?? ""]);
        }

        return new ToolPanel(panelId, blobStatisticsTitle,
            [new TableView("containers", [new("Container", "String"), new("Blobs", "Int64", TableColumnAlignment.Right),
                new("Total bytes", "Int64", TableColumnAlignment.Right), new("Size", "String", TableColumnAlignment.Right),
                new("Last modified", "DateTimeOffset")], rows, total)]);
    }

    private static async ValueTask<bool> ContainerExistsAsync(BlobConnection connection, string name,
        CancellationToken cancellationToken = default)
    {
        bool found = false;
        await foreach (var container in connection.GetContainersAsync(cancellationToken).ConfigureAwait(false))
        {
            found |= container.Name == name;
        }
        return found;
    }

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
