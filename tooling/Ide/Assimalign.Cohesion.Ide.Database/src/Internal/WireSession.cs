using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// A workspace serializes access to this client and keeps its rental across requests.
// BEGIN and COMMIT may arrive in separate documents or selections.
internal sealed class WireSession : IAsyncDisposable
{
    private readonly DatabaseConnectionSettings _settings;
    private IAsyncDisposable? _client;
    private IAsyncDisposable? _connection;

    public WireSession(CommandArguments fields)
    {
        string endpoint = fields.Required("endpoint").Trim();
        string address = endpoint.Contains("://", StringComparison.Ordinal) ? endpoint : "cohesion-db://" + endpoint;
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || uri.Scheme != "cohesion-db"
            || uri.Host.Length == 0 || uri.Port == 0 || uri.UserInfo.Length != 0
            || uri.AbsolutePath is not ("" or "/") || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.EndpointInvalid);
        }

        Model = fields.Required("model") switch
        {
            "Sql" => DatabaseModel.Sql,
            "Documents" => DatabaseModel.Documents,
            "Graph" => DatabaseModel.Graph,
            "KeyValue" => DatabaseModel.KeyValue,
            "Blob" => DatabaseModel.Blob,
            _ => throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ModelInvalid),
        };

        string? principal = fields.Text("principal");
        var server = new DnsEndPoint(uri.IdnHost, uri.Port < 0 ? DatabaseConnectionSettings.DefaultPort : uri.Port);
        _settings = new DatabaseConnectionSettings
        {
            Database = fields.Required("database").Trim(),
            Principal = string.IsNullOrWhiteSpace(principal) ? "anonymous" : principal.Trim(),
            EndPoint = server,
            MaxPoolSize = 1,
        };
        TargetId = $"{Model}/{Uri.EscapeDataString(server.Host)}:{server.Port}/{Uri.EscapeDataString(Database)}/{Uri.EscapeDataString(_settings.Principal)}";
    }

    public DatabaseModel Model { get; }

    public string TargetId { get; }

    public string Database => _settings.Database!;

    public async ValueTask<T> ConnectAsync<T>(CancellationToken cancellationToken = default) where T : class, IAsyncDisposable
    {
        if (_connection is SqlConnection { IsOpen: true } or DocumentConnection { IsOpen: true }
            or GraphConnection { IsOpen: true } or KeyValueConnection { IsOpen: true } or BlobConnection { IsOpen: true })
        {
            return (T)_connection;
        }

        if (_connection is not null)
        {
            await _connection.DisposeAsync().ConfigureAwait(false);
            _connection = null;
        }

        _client ??= CreateClient();
        _connection = _client switch
        {
            SqlClient sql => await sql.ConnectAsync(cancellationToken).ConfigureAwait(false),
            DocumentClient documents => await documents.ConnectAsync(cancellationToken).ConfigureAwait(false),
            GraphClient graph => await graph.ConnectAsync(cancellationToken).ConfigureAwait(false),
            KeyValueClient keys => await keys.ConnectAsync(cancellationToken).ConfigureAwait(false),
            BlobClient blobs => await blobs.ConnectAsync(cancellationToken).ConfigureAwait(false),
            _ => throw new InvalidOperationException(ErrorMessages.ModelInvalid),
        };
        return (T)_connection;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_connection is not null)
            {
                await _connection.DisposeAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            if (_client is not null)
            {
                await _client.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    public static bool IsFailure(Exception exception) => exception is SqlClientException or DocumentClientException
        or GraphClientException or KeyValueClientException or BlobClientException or DatabaseClientException or ProtocolException;

    public static string Describe(Exception exception) => exception switch
    {
        SqlClientException sql => Describe(sql.Kind.ToString(), sql.Code.ToString(), sql.Message),
        DocumentClientException document => $"{document.Code}: {document.Message}",
        GraphClientException graph => $"{graph.Code}: {graph.Message}",
        KeyValueClientException key => Describe(key.Kind.ToString(), key.Code.ToString(), key.Message),
        BlobClientException blob => $"{blob.Code}: {blob.Message}",
        DatabaseClientException client => $"{client.Code}: {client.Message}",
        _ => exception.Message,
    };

    private static string Describe(string kind, string code, string message)
        => kind == code ? $"{kind}: {message}" : $"{kind}/{code}: {message}";

    private IAsyncDisposable CreateClient()
    {
        var factory = new TcpConnectionFactory();
        return Model switch
        {
            DatabaseModel.Sql => SqlClient.Create(new() { Settings = _settings, ConnectionFactory = factory }),
            DatabaseModel.Documents => DocumentClient.Create(new() { Settings = _settings, ConnectionFactory = factory }),
            DatabaseModel.Graph => GraphClient.Create(new() { Settings = _settings, ConnectionFactory = factory }),
            DatabaseModel.KeyValue => KeyValueClient.Create(new() { Settings = _settings, ConnectionFactory = factory }),
            DatabaseModel.Blob => BlobClient.Create(new() { Settings = _settings, ConnectionFactory = factory }),
            _ => throw new InvalidOperationException(ErrorMessages.ModelInvalid),
        };
    }
}

internal enum DatabaseModel
{
    Sql,
    Documents,
    Graph,
    KeyValue,
    Blob,
}
