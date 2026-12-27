using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

using Assimalign.Cohesion.Database.Protocol;

namespace Assimalign.Cohesion.Database.Client;

/// <summary>
/// Connection settings for a database client: the database to bind to, the
/// principal to claim and its password, the server endpoint, and the pool size.
/// </summary>
/// <remarks>
/// Settings parse from a <c>key=value;</c> connection string
/// (<see cref="Parse(string)"/>) or compose directly as a typed object. The
/// transport driver itself is never named in the string — drivers are composed
/// statically (an <c>IDuplexConnectionFactory</c> on <see cref="DatabaseClientOptions"/>)
/// so no runtime plugin loading is needed; the string only carries endpoint
/// <em>identity</em>. Non-network endpoints (the in-memory transport's named
/// endpoints, socket files) are typed objects — set <see cref="EndPoint"/>
/// directly for those.
/// </remarks>
public sealed class DatabaseConnectionSettings
{
    /// <summary>
    /// The default size of the connection pool.
    /// </summary>
    public const int DefaultMaxPoolSize = 8;

    /// <summary>
    /// Gets or sets the name of the database sessions bind to.
    /// </summary>
    public string? Database { get; set; }

    /// <summary>
    /// Gets or sets the principal name the client claims during authentication.
    /// </summary>
    public string Principal { get; set; } = "anonymous";

    /// <summary>
    /// Gets or sets the password of the principal, or null to log in without one.
    /// </summary>
    /// <remarks>
    /// The client proves the password and never sends it, and the server proves that it knows it
    /// too. With a password a login fails when the server does not ask for one. Without a password
    /// it fails when the server takes nothing else.
    /// </remarks>
    /// <exception cref="ArgumentException">The password is empty or invalid UTF-16. The message does not show it.</exception>
    [DebuggerBrowsable(DebuggerBrowsableState.Never)]
    public string? Password
    {
        get;
        set
        {
            if (value is not null && !IsPassword(value))
            {
                throw new ArgumentException(ErrorMessages.PasswordInvalid, nameof(value));
            }

            field = value;
        }
    }

    /// <summary>
    /// Gets or sets the server endpoint handed to the connection factory. Parsed
    /// connection strings produce a <see cref="DnsEndPoint"/> from the
    /// <c>Endpoint=host[:port]</c> key. Resource endpoint URIs also produce a
    /// <see cref="DnsEndPoint"/> using their socket-facing <see cref="Uri.IdnHost"/> value;
    /// transports with non-network addressing take a typed endpoint here instead.
    /// </summary>
    public EndPoint? EndPoint { get; set; }

    /// <summary>
    /// Gets or sets the maximum number of pooled connections per client.
    /// </summary>
    public int MaxPoolSize { get; set; } = DefaultMaxPoolSize;

    /// <summary>
    /// The default port assumed when a connection string endpoint omits one.
    /// </summary>
    public const int DefaultPort = 5740;

    /// <summary>
    /// Creates client settings for a Database wire endpoint supplied by application configuration.
    /// </summary>
    /// <param name="endpoint">The resolved endpoint URI.</param>
    /// <param name="database">The optional database to bind to.</param>
    /// <param name="principal">The principal to claim during authentication.</param>
    /// <returns>Connection settings that target <paramref name="endpoint"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="endpoint"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="endpoint"/> is not an endpoint URI or
    /// <paramref name="principal"/> is null or whitespace, or a supplied database name is invalid.
    /// </exception>
    /// <remarks>
    /// The socket-facing host uses <see cref="Uri.IdnHost"/> by convention, which removes IPv6
    /// brackets and converts internationalized domain names to their ASCII-compatible form.
    /// </remarks>
    public static DatabaseConnectionSettings For(
        Uri endpoint,
        string? database = null,
        string principal = "anonymous")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(principal);
        Uri.ThrowIfNotEndpoint(endpoint);
        if (database is not null) { DatabaseFileNames.ThrowIfInvalid(database, nameof(database)); }

        EndPoint endPoint = new DnsEndPoint(endpoint.IdnHost, endpoint.Port);

        return new DatabaseConnectionSettings
        {
            Database = database,
            Principal = principal,
            EndPoint = endPoint,
        };
    }

    /// <summary>
    /// Parses a <c>key=value;</c> connection string. Supported keys
    /// (case-insensitive): <c>Database</c>, <c>Principal</c>, <c>Password</c>,
    /// <c>Endpoint</c> (<c>host</c> or <c>host:port</c>), <c>MaxPoolSize</c>.
    /// </summary>
    /// <param name="connectionString">The connection string to parse.</param>
    /// <returns>The parsed settings.</returns>
    /// <remarks>
    /// A value ends at the next semicolon, without the space around it. A value in single or double
    /// quotes may have any character, and its own quote twice for each one: <c>Password="a;""b"</c>.
    /// No error shows a password, or an unknown key behind one, because that can be the rest of it.
    /// </remarks>
    /// <exception cref="ArgumentException">Thrown when <paramref name="connectionString"/> is null or whitespace.</exception>
    /// <exception cref="DatabaseClientException">Thrown when the string carries a malformed pair, an unknown key, or an invalid value.</exception>
    public static DatabaseConnectionSettings Parse(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var settings = new DatabaseConnectionSettings();
        var rest = connectionString.AsSpan();
        for (int part = 1; TryReadPart(ref rest, part, out string key, out string value); part++)
        {
            if (value.Length == 0 && !key.Equals("Database", StringComparison.OrdinalIgnoreCase))
            {
                throw Malformed(part);
            }

            switch (key.ToLowerInvariant())
            {
                case "database":
                    if (DatabaseFileNames.GetRefusalMessage(value) is { } refusal)
                    {
                        throw new DatabaseClientException(ProtocolErrorCode.Internal, refusal);
                    }
                    settings.Database = value;
                    break;

                case "principal":
                    settings.Principal = value;
                    break;

                case "password":
                    if (!IsPassword(value))
                    {
                        throw new DatabaseClientException(ProtocolErrorCode.Internal, ErrorMessages.PasswordInvalid);
                    }
                    settings.Password = value;
                    break;

                case "endpoint":
                    settings.EndPoint = ParseEndPoint(value);
                    break;

                case "maxpoolsize":
                    if (!int.TryParse(value, out int poolSize) || poolSize <= 0)
                    {
                        throw new DatabaseClientException(ProtocolErrorCode.Internal, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.ConnectionSettingsParseDatabaseClient2, value));
                    }

                    settings.MaxPoolSize = poolSize;
                    break;

                default:
                    // Behind a password the key may be the end of it, after a semicolon without quotes.
                    throw new DatabaseClientException(ProtocolErrorCode.Internal, settings.Password is null
                        ? string.Format(CultureInfo.CurrentCulture, ErrorMessages.ConnectionSettingsParseDatabaseClient3, key)
                        : string.Format(CultureInfo.CurrentCulture, ErrorMessages.ConnectionStringKeyUnknown, part));
            }
        }

        return settings;
    }

    // The rules for a new password belong to the server. This asks only for a text that has bytes.
    private static bool IsPassword(string text)
    {
        var rest = text.AsSpan();
        while (!rest.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(rest, out _, out int length) != OperationStatus.Done) { return false; }
            rest = rest[length..];
        }

        return text.Length > 0;
    }

    // Reads the next key and its value. False means that only semicolons and space are left.
    private static bool TryReadPart(ref ReadOnlySpan<char> rest, int part, out string key, out string value)
    {
        key = value = string.Empty;
        rest = rest.TrimStart("; \t\r\n");
        if (rest.IsEmpty) { return false; }

        int separator = rest.IndexOfAny('=', ';');
        if (separator <= 0 || rest[separator] == ';') { throw Malformed(part); }

        key = rest[..separator].Trim().ToString();
        rest = rest[(separator + 1)..].TrimStart();
        if (!rest.IsEmpty && rest[0] is '"' or '\'')
        {
            value = ReadQuoted(ref rest, part);
            return true;
        }

        int end = rest.IndexOf(';');
        value = (end < 0 ? rest : rest[..end]).Trim().ToString();
        rest = end < 0 ? default : rest[end..];
        return true;
    }

    private static string ReadQuoted(ref ReadOnlySpan<char> rest, int part)
    {
        char quote = rest[0];
        var value = new StringBuilder();
        rest = rest[1..];
        while (true)
        {
            int end = rest.IndexOf(quote);
            if (end < 0) { throw Malformed(part); }

            value.Append(rest[..end]);
            rest = rest[(end + 1)..];
            if (rest.IsEmpty || rest[0] != quote) { break; }

            value.Append(quote);
            rest = rest[1..];
        }

        rest = rest.TrimStart();
        return rest.IsEmpty || rest[0] == ';' ? value.ToString() : throw Malformed(part);
    }

    private static DatabaseClientException Malformed(int part)
        => new(ProtocolErrorCode.Internal, string.Format(CultureInfo.CurrentCulture, ErrorMessages.ConnectionSettingsParseDatabaseClient, part));

    private static DnsEndPoint ParseEndPoint(string value)
    {
        string host = value;
        int port = DefaultPort;

        // IPv6 literals with ports use [host]:port; a bare colon split would
        // mangle them, so only split on the colon after a closing bracket or in
        // bracket-free values.
        int portSeparator;

        if (value.StartsWith('['))
        {
            int bracketEnd = value.IndexOf("]:", StringComparison.Ordinal);
            portSeparator = bracketEnd >= 0 ? bracketEnd + 1 : -1;
        }
        else
        {
            portSeparator = value.LastIndexOf(':');
        }

        if (portSeparator > 0)
        {
            host = value[..portSeparator].Trim('[', ']');

            if (!int.TryParse(value[(portSeparator + 1)..], out port) || port is <= 0 or > ushort.MaxValue)
            {
                throw new DatabaseClientException(ProtocolErrorCode.Internal, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SettingsParseEndPointDatabaseClient, value));
            }
        }
        else
        {
            host = host.Trim('[', ']');
        }

        if (host.Length == 0)
        {
            throw new DatabaseClientException(ProtocolErrorCode.Internal, string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.SettingsParseEndPointDatabaseClient2, value));
        }

        return new DnsEndPoint(host, port);
    }
}
