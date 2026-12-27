using System;

using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Database.Internal;

namespace Assimalign.Cohesion.Database;

/// <summary>
/// Provides resource-endpoint binding for database servers.
/// </summary>
public static partial class DatabaseServerOptionsExtensions
{
    extension<TOptions>(TOptions options) where TOptions : DatabaseServerOptions
    {
        /// <summary>
        /// Configures the server to listen on a resolved Cohesion endpoint.
        /// </summary>
        /// <param name="endpoint">The resolved database endpoint.</param>
        /// <returns><paramref name="options"/> for fluent composition.</returns>
        /// <exception cref="ArgumentNullException">
        /// Thrown when <paramref name="options"/> or <paramref name="endpoint"/> is <see langword="null"/>.
        /// </exception>
        /// <exception cref="ArgumentException">Thrown when <paramref name="endpoint"/> is not an endpoint URI.</exception>
        /// <exception cref="InvalidOperationException">
        /// Thrown when the endpoint host is not a literal IP address or <c>localhost</c>.
        /// </exception>
        /// <remarks>
        /// The socket-facing host uses <see cref="Uri.IdnHost"/> by convention, which removes IPv6
        /// brackets and converts internationalized domain names to their ASCII-compatible form.
        /// </remarks>
        public TOptions Listen(Uri endpoint)
        {
            ArgumentNullException.ThrowIfNull(options);
            Uri.ThrowIfNotEndpoint(endpoint);

            options.Listener = DatabaseTcpEndpoint.CreateListener(endpoint);
            return options;
        }

        /// <summary>
        /// Configures the server to accept TLS connections on a resolved TCP endpoint.
        /// </summary>
        /// <param name="endpoint">The resolved database endpoint.</param>
        /// <param name="tlsOptions">The server certificate and TLS handshake policy.</param>
        /// <returns>The same <paramref name="options"/> instance.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="options"/>, <paramref name="endpoint"/> or <paramref name="tlsOptions"/> is null.
        /// </exception>
        /// <exception cref="ArgumentException">
        /// The URI is not an endpoint or the TLS options supply no server certificate (CK07104).
        /// </exception>
        /// <exception cref="InvalidOperationException">
        /// The host is not a literal IP address or <c>localhost</c>.
        /// </exception>
        /// <remarks>
        /// Clients must also use TLS. <see cref="TlsServerOptions.HandshakeTimeout"/> and
        /// <see cref="TlsServerOptions.MaxConcurrentHandshakes"/> limit the TLS handshake.
        /// <see cref="DatabaseServerOptions.AuthenticationTimeout"/> and
        /// <see cref="DatabaseServerOptions.MaxSessions"/> apply only after it succeeds.
        /// TLS does not establish a database principal. Outside loopback, set
        /// <see cref="DatabaseServerOptions.Authenticator"/> or
        /// <see cref="DatabaseServerOptions.AcceptPasswords"/> explicitly. The TLS options
        /// validate any requested client certificate. The authenticator does not receive it.
        /// </remarks>
        public TOptions Listen(Uri endpoint, TlsServerOptions tlsOptions)
        {
            ArgumentNullException.ThrowIfNull(options);
            Uri.ThrowIfNotEndpoint(endpoint);
            ArgumentNullException.ThrowIfNull(tlsOptions);
            if (tlsOptions.AuthenticationOptions is null or
                { ServerCertificate: null, ServerCertificateContext: null, ServerCertificateSelectionCallback: null })
            {
                throw new ArgumentException(ErrorMessages.ServerCertificateRequired, nameof(tlsOptions));
            }

            options.Listener = DatabaseTcpEndpoint.CreateListener(endpoint).UseTls(tlsOptions);
            return options;
        }
    }
}
