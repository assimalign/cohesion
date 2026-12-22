using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Database;
using Assimalign.Cohesion.Database.Blob.Client;
using Assimalign.Cohesion.Database.Client;
using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Graph.Client;
using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Database.Protocol;
using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Ide.Database.Internal;

// A workspace serializes access to this client and keeps its rental across requests.
// BEGIN and COMMIT may arrive in separate documents or selections.
internal sealed class WireSession : IAsyncDisposable
{
    private readonly DatabaseConnectionSettings _settings;
    private IAsyncDisposable? _client;
    private IAsyncDisposable? _connection;

    public WireSession(CommandArguments fields)
        : this(ParseEndPoint(fields), ParseModel(fields), fields.Required("database").Trim(), fields.Text("principal"))
    {
    }

    public WireSession(DnsEndPoint server, DatabaseModel model, string database, string? principal = null)
    {
        Model = model;
        _settings = new DatabaseConnectionSettings
        {
            Database = database,
            Principal = string.IsNullOrWhiteSpace(principal) ? "anonymous" : principal.Trim(),
            EndPoint = server,
            MaxPoolSize = 1,
        };
    }

    public DatabaseModel Model { get; }

    public DnsEndPoint EndPoint => (DnsEndPoint)_settings.EndPoint!;

    public string TargetId => $"{Model}/{Uri.EscapeDataString(EndPoint.Host)}:{EndPoint.Port}/{Uri.EscapeDataString(Database)}/{Uri.EscapeDataString(_settings.Principal)}";

    public string Database => _settings.Database!;

    internal string? NameRefusal => DatabaseFileNames.GetRefusalMessage(Database);

    private static DnsEndPoint ParseEndPoint(CommandArguments fields)
    {
        string endpoint = fields.Required("endpoint").Trim();
        string address = endpoint.Contains("://", StringComparison.Ordinal) ? endpoint : "cohesion-db://" + endpoint;
        return ParseEndPoint(address, local: false)
            ?? throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.EndpointInvalid);
    }

    internal static DnsEndPoint? ParseLocalEndPoint(string address) => ParseEndPoint(address, local: true);

    private static DnsEndPoint? ParseEndPoint(string address, bool local)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || uri.Scheme != "cohesion-db"
            || uri.Host.Length == 0 || uri.Port == 0 || uri.UserInfo.Length != 0
            || uri.AbsolutePath is not ("" or "/") || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return null;
        }

        // Only manual entries may use arbitrary DNS names or the default port.
        if (local && (uri.Port < 0 || !uri.IsWellFormedOriginalString() || address.Contains('@')
            || uri.HostNameType is not (UriHostNameType.IPv4 or UriHostNameType.IPv6)
                && !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return new DnsEndPoint(uri.IdnHost, uri.Port < 0 ? DatabaseConnectionSettings.DefaultPort : uri.Port);
    }

    private static DatabaseModel ParseModel(CommandArguments fields) => fields.Required("model") switch
    {
        "Sql" => DatabaseModel.Sql,
        "Documents" => DatabaseModel.Documents,
        "Graph" => DatabaseModel.Graph,
        "KeyValue" => DatabaseModel.KeyValue,
        "Blob" => DatabaseModel.Blob,
        _ => throw ToolException.Create(ToolErrorCode.InvalidParams, ErrorMessages.ModelInvalid),
    };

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

        // Saved connections and discovered targets can predate validation at the add command.
        if (_client is null && NameRefusal is { } refusal)
        {
            throw new DatabaseClientException(ProtocolErrorCode.DatabaseNotFound, refusal);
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

    // The transport can close after ConnectAsync checks IsOpen but before the Blob client
    // starts the exchange (on the first MoveNextAsync for a listing). Its guard then throws
    // ObjectDisposedException. Only treat that as a wire failure for a closed Blob rental.
    public bool IsFailure(Exception exception) => exception is SqlClientException or DocumentClientException
        or GraphClientException or KeyValueClientException or BlobClientException or DatabaseClientException or ProtocolException
        || exception is ObjectDisposedException && _connection is BlobConnection { IsOpen: false };

    public static string Describe(Exception exception) => exception switch
    {
        SqlClientException sql => Describe(sql.Code, sql.Message, sql.Diagnostics, sql.Kind.ToString()),
        DocumentClientException document => Describe(document.Code, document.Message, document.Diagnostics),
        GraphClientException graph => Describe(graph.Code, graph.Message, graph.Diagnostics),
        KeyValueClientException key => Describe(key.Code, key.Message, key.Diagnostics, key.Kind.ToString()),
        BlobClientException blob => Describe(blob.Code, blob.Message, blob.Diagnostics),
        DatabaseClientException client => Describe(client.Code, client.Message, client.Diagnostics),
        _ => exception.Message,
    };

    private static string Describe(ProtocolErrorCode code, string message, IReadOnlyList<Diagnostic> diagnostics,
        string? kind = null)
    {
        var first = diagnostics.FirstOrDefault(static diagnostic => !string.IsNullOrEmpty(diagnostic.Code));
        if (first is null)
        {
            return kind is not null && kind != code.ToString()
                ? string.Format(CultureInfo.CurrentCulture, Resources.ClientErrorWithKind, kind, code, message)
                : string.Format(CultureInfo.CurrentCulture, Resources.ClientError, code, message);
        }

        string detail = string.IsNullOrEmpty(first.Message) ? message : first.Message;
        return diagnostics.Count == 1
            ? string.Format(CultureInfo.CurrentCulture, Resources.ClientError, first.Code, detail)
            : string.Format(CultureInfo.CurrentCulture, Resources.ClientErrorWithMore, first.Code, detail, diagnostics.Count - 1);
    }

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
