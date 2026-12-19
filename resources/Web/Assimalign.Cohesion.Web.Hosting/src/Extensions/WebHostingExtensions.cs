using System;
using System.Collections.Generic;
using System.Net.Security;
using System.Runtime.Versioning;
using System.Security.Authentication;
using System.Threading;

using Assimalign.Cohesion.Configuration;
using Assimalign.Cohesion.Connections;
using Assimalign.Cohesion.Connections.Quic;
using Assimalign.Cohesion.Connections.Security;
using Assimalign.Cohesion.Connections.Tcp;
using Assimalign.Cohesion.Http.Connections;
using Assimalign.Cohesion.Web.Hosting.Internal;

namespace Assimalign.Cohesion.Web.Hosting;

/// <summary>
/// Provides hosting convenience extension members for <see cref="HttpConnectionListenerOptions"/>
/// and <see cref="WebApplicationServerBuilder"/>.
/// </summary>
/// <remarks>
/// <para>
/// The plaintext <see cref="WebHostingExtensions.UseHttp1(HttpConnectionListenerOptions, Action{TcpConnectionListenerOptions})"/>
/// / <see cref="WebHostingExtensions.UseHttp2(HttpConnectionListenerOptions, Action{TcpConnectionListenerOptions})"/>
/// members register a bare TCP listener; the TLS-enabled
/// <see cref="WebHostingExtensions.UseHttp1s(HttpConnectionListenerOptions, Action{TcpConnectionListenerOptions}, TlsServerOptions)"/>
/// / <see cref="WebHostingExtensions.UseHttp2s(HttpConnectionListenerOptions, Action{TcpConnectionListenerOptions}, TlsServerOptions)"/>
/// members compose the security library's <c>UseTls</c> layer onto that TCP listener <em>before</em>
/// registration. TLS is never configured inside <c>Assimalign.Cohesion.Http.Connections</c> — it is a
/// pre-composed transport layer, and the layered listener's
/// <see cref="ConnectionCapabilities.Security"/> is the single source of truth from which the HTTP
/// layer derives the <c>https</c> scheme.
/// </para>
/// <para>
/// <see cref="WebHostingExtensions.UseHttps(HttpConnectionListenerOptions, Action{TcpConnectionListenerOptions}, TlsServerOptions)"/>
/// serves what a client expects of an <c>https</c> origin: one TLS endpoint that offers <c>h2</c> and
/// <c>http/1.1</c> through ALPN (RFC 7301) and serves each connection the protocol its handshake
/// negotiated, HTTP/1.1 when it negotiated none. <c>UseHttp1s</c> and <c>UseHttp2s</c> serve a single
/// protocol over TLS.
/// </para>
/// <para>
/// HTTP/3 is served over QUIC through the callback members
/// <see cref="WebHostingExtensions.UseHttp3(HttpConnectionListenerOptions, Action{QuicConnectionListenerOptions})"/>
/// and
/// <see cref="WebHostingExtensions.UseHttp3(HttpConnectionListenerOptions, Action{QuicConnectionListenerOptions}, TlsServerOptions)"/>.
/// Unlike the stream protocols there is no plaintext form: QUIC's transport security is always-on
/// (TLS 1.3 is inherent to the protocol, RFC 9001), so both members register a secured listener whose
/// <see cref="ConnectionCapabilities.Security"/> is <see cref="ConnectionSecurity.Tls"/> and the HTTP
/// layer derives the <c>https</c> scheme from it, exactly as the <c>UseHttp1s</c>/<c>UseHttp2s</c>
/// members do for TCP.
/// </para>
/// <para>
/// The h1/h2/h3 callbacks all compose synchronous factories for unbound listeners. The default server
/// awaits the aggregate <see cref="IHttpConnectionListener.BindAsync(System.Threading.CancellationToken)"/>
/// operation from its own start lifecycle, so QUIC's asynchronous bind requires no sync-over-async bridge.
/// </para>
/// <para>
/// <c>System.Net.Quic</c> is available only on Windows, Linux, and macOS, and only when the platform
/// ships a usable QUIC implementation (for example libmsquic). The h3 members are therefore annotated
/// <see cref="SupportedOSPlatformAttribute"/> for those operating systems, and when the running platform
/// lacks QUIC support (<c>QuicListener.IsSupported</c> is <see langword="false"/>) awaited binding throws
/// <see cref="PlatformNotSupportedException"/> at start, matching <c>QuicConnectionListener.BindAsync</c>.
/// </para>
/// </remarks>
public static class WebHostingExtensions
{
    extension(WebApplicationServerBuilder builder)
    {
        /// <summary>
        /// Configures the web server's listener endpoints, per-endpoint limits, and connection cap from a
        /// Cohesion <see cref="IConfiguration"/> section. Binding is explicit and AOT-safe (no
        /// reflection) and runs when the default server is created at host start. The bound
        /// <c>Limits</c> section is applied to every endpoint the section registers (the HTTP/1.1 keys
        /// to HTTP/1.1 endpoints; the shared <see cref="HttpConnectionListenerLimits"/> keys and the
        /// <c>Limits:Http2</c> keys to HTTP/2 endpoints; the shared keys to HTTP/3 endpoints), and
        /// <c>Limits:MaxConcurrentConnections</c> caps the default server unless
        /// <see cref="WebApplicationServerBuilder.LimitConcurrentConnections(int)"/> set a cap. See
        /// <c>HttpServerConfiguration</c> for the expected section shape (Kestrel <c>appsettings</c>
        /// parity). <c>AllowAlternateSchemes</c> binds the listener's trusted-gateway opt-out from
        /// rejecting an <c>https</c> scheme on cleartext HTTP/2. <c>AddDateHeader</c> controls automatic
        /// response <c>Date</c> generation and defaults to <see langword="true"/>.
        /// </summary>
        /// <param name="configuration">The configuration to bind from.</param>
        /// <param name="sectionKey">The root section key. Defaults to <c>"Http"</c>.</param>
        /// <returns>The current server builder.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configuration"/> is <see langword="null"/>.</exception>
        /// <exception cref="InvalidOperationException">
        /// The application builder has been consumed, or binding at host start fails to parse a value or load a certificate.
        /// </exception>
        public WebApplicationServerBuilder UseConfiguration(IConfiguration configuration, string sectionKey = HttpServerConfiguration.DefaultSectionKey)
        {
            builder.EnsureMutable();
            ArgumentNullException.ThrowIfNull(configuration);

            return builder.UseServer((_, options) => HttpServerConfiguration.Bind(
                configuration,
                sectionKey,
                options,
                builder.OwnEndpointCertificate,
                builder.ContentRootPath,
                builder.UseConfiguredConnectionLimit));
        }
    }

    extension(HttpConnectionListenerOptions options)
    {
        /// <summary>
        /// Serves HTTP/1.1 over a TCP connection listener configured by the supplied callback.
        /// </summary>
        /// <param name="configure">The TCP listener configuration callback.</param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HttpConnectionListenerOptions UseHttp1(Action<TcpConnectionListenerOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            return options.UseHttp1(() => CreateTcpListener(options, configure));
        }

        /// <summary>
        /// Serves prior-knowledge HTTP/2 over a TCP connection listener configured by the supplied callback.
        /// </summary>
        /// <param name="configure">The TCP listener configuration callback.</param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        public HttpConnectionListenerOptions UseHttp2(Action<TcpConnectionListenerOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            return options.UseHttp2(() => CreateTcpListener(options, configure));
        }

        /// <summary>
        /// Serves HTTP/1.1 over TLS by composing the security library's <c>UseTls</c> layer onto a TCP
        /// connection listener configured by the supplied callback, then registering the secured
        /// listener for HTTP/1.1.
        /// </summary>
        /// <param name="configure">The TCP listener configuration callback (endpoint, socket options).</param>
        /// <param name="tlsOptions">
        /// The server TLS options. The caller supplies the server certificate through
        /// <see cref="TlsServerOptions.AuthenticationOptions"/>; certificate sourcing is a Security-area
        /// concern and is intentionally not modeled here. When
        /// <see cref="SslServerAuthenticationOptions.ApplicationProtocols"/> is left unset, it is defaulted
        /// to <see cref="SslApplicationProtocol.Http11"/> (ALPN <c>http/1.1</c>, RFC 7301); a caller-supplied
        /// protocol list is preserved unmodified. Every connection is served HTTP/1.1, so a supplied list
        /// should not offer <c>h2</c>: a client that negotiated it would be sent HTTP/1.1. Use
        /// <see cref="UseHttps(Action{TcpConnectionListenerOptions}, TlsServerOptions)"/> to serve both.
        /// </param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> or <paramref name="tlsOptions"/> is <see langword="null"/>.</exception>
        /// <remarks>
        /// TLS is composed <em>before</em> registration, so the layered listener reports
        /// <see cref="ConnectionCapabilities.Security"/> equal to <see cref="ConnectionSecurity.Tls"/>. The
        /// HTTP layer derives the <c>https</c> scheme from that capability — there is no registration-time
        /// <c>isSecure</c> flag.
        /// </remarks>
        public HttpConnectionListenerOptions UseHttp1s(Action<TcpConnectionListenerOptions> configure, TlsServerOptions tlsOptions)
            => options.UseHttp1s(configure, tlsOptions, null);

        /// <summary>
        /// Serves HTTP/1 over TLS with explicit per-listener protocol options.
        /// </summary>
        /// <param name="configure">The TCP listener configuration.</param>
        /// <param name="tlsOptions">The server TLS options.</param>
        /// <param name="configureHttp">Optional protocol settings, including request limits.</param>
        /// <returns>The current listener options.</returns>
        public HttpConnectionListenerOptions UseHttp1s(Action<TcpConnectionListenerOptions> configure, TlsServerOptions tlsOptions, Action<Http1ConnectionListenerOptions>? configureHttp)
        {
            ArgumentNullException.ThrowIfNull(configure);
            ArgumentNullException.ThrowIfNull(tlsOptions);

            EnsureApplicationProtocols(tlsOptions, SslApplicationProtocol.Http11);

            return options.UseHttp1(() => CreateTcpListener(options, configure, tlsOptions), configureHttp ?? (static _ => { }));
        }

        /// <summary>
        /// Serves HTTP/2 over TLS by composing the security library's <c>UseTls</c> layer onto a TCP
        /// connection listener configured by the supplied callback, then registering the secured
        /// listener for HTTP/2.
        /// </summary>
        /// <param name="configure">The TCP listener configuration callback (endpoint, socket options).</param>
        /// <param name="tlsOptions">
        /// The server TLS options. The caller supplies the server certificate through
        /// <see cref="TlsServerOptions.AuthenticationOptions"/>; certificate sourcing is a Security-area
        /// concern and is intentionally not modeled here. When
        /// <see cref="SslServerAuthenticationOptions.ApplicationProtocols"/> is left unset, it is defaulted
        /// to <see cref="SslApplicationProtocol.Http2"/> (ALPN <c>h2</c>, RFC 7301); a caller-supplied
        /// protocol list is preserved unmodified. Every connection is served HTTP/2, so a supplied list
        /// should not offer <c>http/1.1</c>: a client that negotiated it would be sent HTTP/2. Use
        /// <see cref="UseHttps(Action{TcpConnectionListenerOptions}, TlsServerOptions)"/> to serve both.
        /// </param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> or <paramref name="tlsOptions"/> is <see langword="null"/>.</exception>
        /// <remarks>
        /// TLS is composed <em>before</em> registration, so the layered listener reports
        /// <see cref="ConnectionCapabilities.Security"/> equal to <see cref="ConnectionSecurity.Tls"/>. The
        /// HTTP layer derives the <c>https</c> scheme from that capability — there is no registration-time
        /// <c>isSecure</c> flag. Browsers and the .NET HTTP client negotiate HTTP/2 over TLS via ALPN, so
        /// the defaulted <c>h2</c> protocol id is what makes the secured listener reachable as HTTP/2.
        /// </remarks>
        public HttpConnectionListenerOptions UseHttp2s(Action<TcpConnectionListenerOptions> configure, TlsServerOptions tlsOptions)
            => options.UseHttp2s(configure, tlsOptions, null);

        /// <summary>
        /// Serves HTTP/2 over TLS with explicit per-listener protocol options.
        /// </summary>
        /// <param name="configure">The TCP listener configuration.</param>
        /// <param name="tlsOptions">The server TLS options.</param>
        /// <param name="configureHttp">Optional protocol settings, including request limits.</param>
        /// <returns>The current listener options.</returns>
        public HttpConnectionListenerOptions UseHttp2s(Action<TcpConnectionListenerOptions> configure, TlsServerOptions tlsOptions, Action<Http2ConnectionListenerOptions>? configureHttp)
        {
            ArgumentNullException.ThrowIfNull(configure);
            ArgumentNullException.ThrowIfNull(tlsOptions);

            EnsureApplicationProtocols(tlsOptions, SslApplicationProtocol.Http2);

            return options.UseHttp2(() => CreateTcpListener(options, configure, tlsOptions), configureHttp ?? (static _ => { }));
        }

        /// <summary>
        /// Serves HTTP/2 and HTTP/1.1 on one TLS endpoint by composing the security library's
        /// <c>UseTls</c> layer onto a TCP connection listener configured by the supplied callback, then
        /// registering the secured listener for both protocols: each connection is served the protocol its
        /// TLS handshake negotiated through ALPN (RFC 7301).
        /// </summary>
        /// <param name="configure">The TCP listener configuration callback (endpoint, socket options).</param>
        /// <param name="tlsOptions">
        /// The server TLS options. The caller supplies the server certificate through
        /// <see cref="TlsServerOptions.AuthenticationOptions"/>; certificate sourcing is a Security-area
        /// concern and is intentionally not modeled here. When
        /// <see cref="SslServerAuthenticationOptions.ApplicationProtocols"/> is left unset, it is defaulted
        /// to <see cref="SslApplicationProtocol.Http2"/> then <see cref="SslApplicationProtocol.Http11"/>
        /// (<c>h2</c>, <c>http/1.1</c>), the server's preference order; a caller-supplied protocol list is
        /// preserved unmodified.
        /// </param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> or <paramref name="tlsOptions"/> is <see langword="null"/>.</exception>
        /// <remarks>
        /// <para>
        /// This is the registration an <c>https</c> origin normally wants: a client that offers both
        /// identifiers, as browsers do, gets HTTP/2 (RFC 9113 §3.2), a client that offers only
        /// <c>http/1.1</c> gets it, and a client that sends no ALPN extension gets HTTP/1.1. The choice
        /// is made per connection inside <c>Assimalign.Cohesion.Http.Connections</c>
        /// (<see cref="HttpConnectionListenerOptions.UseHttp1AndHttp2(Func{IDuplexConnectionListener}, Action{Http1ConnectionListenerOptions}, Action{Http2ConnectionListenerOptions})"/>),
        /// so both protocols share the endpoint, the request/response interceptors, and the <c>Alt-Svc</c>
        /// advertisement.
        /// </para>
        /// <para>
        /// TLS is composed <em>before</em> registration, so the layered listener reports
        /// <see cref="ConnectionCapabilities.Security"/> equal to <see cref="ConnectionSecurity.Tls"/> and every
        /// request carries the <c>https</c> scheme.
        /// </para>
        /// </remarks>
        public HttpConnectionListenerOptions UseHttps(Action<TcpConnectionListenerOptions> configure, TlsServerOptions tlsOptions)
            => options.UseHttps(configure, tlsOptions, null, null);

        /// <summary>
        /// Serves HTTP/2 and HTTP/1.1 on one TLS endpoint with explicit per-protocol options; each
        /// connection is served the protocol its TLS handshake negotiated through ALPN (RFC 7301).
        /// </summary>
        /// <param name="configure">The TCP listener configuration callback (endpoint, socket options).</param>
        /// <param name="tlsOptions">
        /// The server TLS options. When <see cref="SslServerAuthenticationOptions.ApplicationProtocols"/> is
        /// left unset, it is defaulted to <c>h2</c> then <c>http/1.1</c>; a caller-supplied protocol list is
        /// preserved unmodified.
        /// </param>
        /// <param name="configureHttp1">Optional settings, including request limits, for the connections served HTTP/1.1.</param>
        /// <param name="configureHttp2">Optional settings, including request limits, for the connections served HTTP/2.</param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> or <paramref name="tlsOptions"/> is <see langword="null"/>.</exception>
        /// <remarks>See <see cref="UseHttps(Action{TcpConnectionListenerOptions}, TlsServerOptions)"/>.</remarks>
        public HttpConnectionListenerOptions UseHttps(
            Action<TcpConnectionListenerOptions> configure,
            TlsServerOptions tlsOptions,
            Action<Http1ConnectionListenerOptions>? configureHttp1,
            Action<Http2ConnectionListenerOptions>? configureHttp2)
        {
            ArgumentNullException.ThrowIfNull(configure);
            ArgumentNullException.ThrowIfNull(tlsOptions);

            EnsureApplicationProtocols(tlsOptions, SslApplicationProtocol.Http2, SslApplicationProtocol.Http11);

            return options.UseHttp1AndHttp2(
                () => CreateTcpListener(options, configure, tlsOptions),
                configureHttp1 ?? (static _ => { }),
                configureHttp2 ?? (static _ => { }));
        }

        /// <summary>
        /// Serves HTTP/3 over a QUIC multiplexed connection listener configured by the supplied
        /// callback, registering a deferred factory that binds the QUIC listener when the server
        /// starts.
        /// </summary>
        /// <param name="configure">
        /// The QUIC listener configuration callback (endpoint, TLS via
        /// <see cref="QuicConnectionListenerOptions.ServerAuthenticationOptions"/>, per-connection
        /// stream limits, handshake timeout, and error codes). The caller supplies the server certificate through
        /// <see cref="SslServerAuthenticationOptions.ServerCertificate"/> (or a selection callback) on
        /// those authentication options — the QUIC-native equivalent of the <c>TlsServerOptions</c>
        /// surface the TCP <c>UseHttp1s</c>/<c>UseHttp2s</c> members use. When the callback leaves the
        /// ALPN application-protocol list unset it is defaulted to <see cref="SslApplicationProtocol.Http3"/>
        /// (ALPN <c>h3</c>) and, when the enabled TLS protocols are unset, to
        /// <see cref="SslProtocols.Tls13"/>, so the listener is reachable as HTTP/3.
        /// </param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> is <see langword="null"/>.</exception>
        /// <remarks>
        /// <para>
        /// The callback runs at materialization, not at registration. It creates an unbound QUIC
        /// listener; binding is awaited by the server's start lifecycle, never at configuration time.
        /// QUIC's transport security is always-on, so the materialized listener
        /// reports <see cref="ConnectionCapabilities.Security"/> equal to
        /// <see cref="ConnectionSecurity.Tls"/> and every served request carries the <c>https</c> scheme.
        /// </para>
        /// <para>
        /// When the running platform lacks QUIC support (<c>QuicListener.IsSupported</c> is
        /// <see langword="false"/>) binding throws <see cref="PlatformNotSupportedException"/> at
        /// start. Registered alongside an HTTP/1.1 or HTTP/2 listener plus
        /// <see cref="HttpConnectionListenerOptions.AdvertiseAltService(Action{HttpAltServiceAdvertisementOptions})"/>,
        /// this listener's bound endpoint is what the server advertises in the RFC 7838 <c>Alt-Svc</c>
        /// header on the stream protocols' responses.
        /// </para>
        /// </remarks>
        [SupportedOSPlatform("windows")]
        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        public HttpConnectionListenerOptions UseHttp3(Action<QuicConnectionListenerOptions> configure)
        {
            ArgumentNullException.ThrowIfNull(configure);

            return options.UseHttp3(() =>
            {
                QuicConnectionListenerOptions quicOptions = new();
                configure(quicOptions);
                EnsureApplicationProtocols(quicOptions.ServerAuthenticationOptions, SslApplicationProtocol.Http3);
                EnsureTls13(quicOptions.ServerAuthenticationOptions);

                return WebDevelopmentListeners.Record(options, new QuicConnectionListener(quicOptions));
            });
        }

        /// <summary>
        /// Serves HTTP/3 over a QUIC multiplexed connection listener whose TLS is supplied through the
        /// same <see cref="TlsServerOptions"/> surface the TCP <c>UseHttp1s</c>/<c>UseHttp2s</c> members
        /// use, registering a deferred factory whose unbound QUIC listener is bound when the server starts.
        /// </summary>
        /// <param name="configure">
        /// The QUIC listener configuration callback (endpoint, per-connection stream limits, and error
        /// codes). Any <see cref="QuicConnectionListenerOptions.ServerAuthenticationOptions"/> or
        /// <see cref="QuicConnectionListenerOptions.HandshakeTimeout"/> set here is superseded by
        /// <paramref name="tlsOptions"/>, which is the authoritative TLS surface for
        /// this overload.
        /// </param>
        /// <param name="tlsOptions">
        /// The server TLS options. The caller supplies the server certificate through
        /// <see cref="TlsServerOptions.AuthenticationOptions"/>; certificate sourcing is a Security-area
        /// concern and is intentionally not modeled here. When
        /// <see cref="SslServerAuthenticationOptions.ApplicationProtocols"/> is left unset it is defaulted
        /// to <see cref="SslApplicationProtocol.Http3"/> (ALPN <c>h3</c>, RFC 7301) and, when the enabled
        /// TLS protocols are unset, to <see cref="SslProtocols.Tls13"/> (QUIC requires TLS 1.3, RFC 9001);
        /// a caller-supplied protocol list is preserved unmodified. <see cref="TlsServerOptions.HandshakeTimeout"/>
        /// also flows to QUIC: the default is 10 seconds, and any non-positive value disables it.
        /// </param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> or <paramref name="tlsOptions"/> is <see langword="null"/>.</exception>
        /// <remarks>
        /// This overload mirrors the ergonomics of <see cref="UseHttp2s(Action{TcpConnectionListenerOptions}, TlsServerOptions)"/>:
        /// the endpoint is configured through the callback while the certificate flows through
        /// <paramref name="tlsOptions"/>. The ALPN/TLS defaults are applied to <paramref name="tlsOptions"/>
        /// eagerly (a mutation, so a subsequent read observes them); the QUIC listener itself is bound by
        /// the awaited server start, never at configuration time. Binding throws
        /// <see cref="PlatformNotSupportedException"/> at start when the platform lacks QUIC support.
        /// </remarks>
        [SupportedOSPlatform("windows")]
        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        public HttpConnectionListenerOptions UseHttp3(Action<QuicConnectionListenerOptions> configure, TlsServerOptions tlsOptions)
            => options.UseHttp3(configure, tlsOptions, null);

        /// <summary>
        /// Serves HTTP/3 over a QUIC multiplexed connection listener whose TLS is supplied through
        /// <see cref="TlsServerOptions"/>, with explicit HTTP/3 options.
        /// </summary>
        /// <param name="configure">
        /// The QUIC listener configuration callback (endpoint, per-connection stream limits, and error
        /// codes). Any <see cref="QuicConnectionListenerOptions.ServerAuthenticationOptions"/> or
        /// <see cref="QuicConnectionListenerOptions.HandshakeTimeout"/> set here is superseded by
        /// <paramref name="tlsOptions"/>.
        /// </param>
        /// <param name="tlsOptions">
        /// The server TLS options. When <see cref="SslServerAuthenticationOptions.ApplicationProtocols"/> is
        /// left unset it is defaulted to <c>h3</c> and, when the enabled TLS protocols are unset, to
        /// <see cref="SslProtocols.Tls13"/>. The handshake timeout defaults to 10 seconds; non-positive
        /// values disable it, as they do for the TCP TLS listeners.
        /// </param>
        /// <param name="configureHttp">Optional HTTP/3 settings, including request limits and QPACK.</param>
        /// <returns>The current options instance.</returns>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="configure"/> or <paramref name="tlsOptions"/> is <see langword="null"/>.</exception>
        /// <remarks>See <see cref="UseHttp3(Action{QuicConnectionListenerOptions}, TlsServerOptions)"/>.</remarks>
        [SupportedOSPlatform("windows")]
        [SupportedOSPlatform("linux")]
        [SupportedOSPlatform("macos")]
        public HttpConnectionListenerOptions UseHttp3(
            Action<QuicConnectionListenerOptions> configure,
            TlsServerOptions tlsOptions,
            Action<Http3ConnectionListenerOptions>? configureHttp)
        {
            ArgumentNullException.ThrowIfNull(configure);
            ArgumentNullException.ThrowIfNull(tlsOptions);

            EnsureApplicationProtocols(tlsOptions, SslApplicationProtocol.Http3);
            EnsureTls13(tlsOptions.AuthenticationOptions);

            return options.UseHttp3(
                () =>
                {
                    QuicConnectionListenerOptions quicOptions = new();
                    configure(quicOptions);
                    quicOptions.ServerAuthenticationOptions = tlsOptions.AuthenticationOptions;
                    quicOptions.HandshakeTimeout = tlsOptions.HandshakeTimeout > TimeSpan.Zero
                        ? tlsOptions.HandshakeTimeout
                        : Timeout.InfiniteTimeSpan;

                    return WebDevelopmentListeners.Record(options, new QuicConnectionListener(quicOptions));
                },
                configureHttp ?? (static _ => { }));
        }
    }

    internal static IDuplexConnectionListener CreateTcpListener(
        HttpConnectionListenerOptions options,
        Action<TcpConnectionListenerOptions> configure,
        TlsServerOptions? tlsOptions = null)
    {
        var tcp = TcpConnectionListener.Create(configure);
        return WebDevelopmentListeners.Record(options, tlsOptions is null ? tcp : tcp.UseTls(tlsOptions));
    }

    /// <summary>
    /// Defaults the ALPN application-protocol list on the supplied TLS options when the caller left it
    /// unset, preserving any caller-supplied list. Mutation is intentional: the default is applied to the
    /// caller's options so a subsequent read observes the negotiated protocol.
    /// </summary>
    /// <param name="tlsOptions">The TLS options whose application protocols are defaulted.</param>
    /// <param name="defaultProtocols">The ALPN protocol ids to install, in the server's preference order, when none was supplied.</param>
    private static void EnsureApplicationProtocols(TlsServerOptions tlsOptions, params ReadOnlySpan<SslApplicationProtocol> defaultProtocols)
    {
        EnsureApplicationProtocols(tlsOptions.AuthenticationOptions, defaultProtocols);
    }

    /// <summary>
    /// Defaults the ALPN application-protocol list on the supplied authentication options when the
    /// caller left it unset, preserving any caller-supplied list. Mutation is intentional so a
    /// subsequent read observes the negotiated protocol.
    /// </summary>
    /// <param name="authentication">The authentication options whose application protocols are defaulted.</param>
    /// <param name="defaultProtocols">The ALPN protocol ids to install, in the server's preference order, when none was supplied.</param>
    private static void EnsureApplicationProtocols(SslServerAuthenticationOptions authentication, params ReadOnlySpan<SslApplicationProtocol> defaultProtocols)
    {
        if (authentication.ApplicationProtocols is null || authentication.ApplicationProtocols.Count == 0)
        {
            authentication.ApplicationProtocols = new List<SslApplicationProtocol>(defaultProtocols.ToArray());
        }
    }

    /// <summary>
    /// Defaults the enabled TLS protocol set to <see cref="SslProtocols.Tls13"/> when the caller left it
    /// unset. QUIC requires TLS 1.3 (RFC 9001); making the default explicit records that requirement and
    /// leaves any deliberate caller choice untouched.
    /// </summary>
    /// <param name="authentication">The authentication options whose enabled TLS protocols are defaulted.</param>
    private static void EnsureTls13(SslServerAuthenticationOptions authentication)
    {
        if (authentication.EnabledSslProtocols == SslProtocols.None)
        {
            authentication.EnabledSslProtocols = SslProtocols.Tls13;
        }
    }

}
