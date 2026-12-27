# Database TCP composition

Import `Assimalign.Cohesion.Database` to call `server.Listen(endpoint)` for plain TCP or
`server.Listen(endpoint, tlsOptions)` for TLS. Both methods return the same concrete server
options on SQL, Documents, Graph, Blob and KeyValuePair. The Database SDK supplies
`Database.Tcp` and `Connections.Security`.

Use an absolute URI with an explicit positive port. Both methods accept `localhost`
and IP literals, including `0.0.0.0` and `[::]`. They reject DNS names and port zero.
Outside loopback, set `server.Authenticator` before server creation or it fails with `CK07103`.
A server that listens over TLS can set `server.AcceptPasswords` instead. Over plain TCP that works
on loopback only (`CK07109`).
The server owns the listener and disposes it on stop. Give each listener its own address.
A duplicate bind fails startup with `AddressAlreadyInUse` and the host rolls back the first bind.

## Serve an inherited socket

Reference `Assimalign.Cohesion.Connections.Tcp` and import its namespace and `System.Net`.
Pass the `ulong` handle of a listening TCP or Unix domain socket to the listener.
The listener takes ownership at bind. A non-loopback IP address, including `0.0.0.0`
or `[::]`, requires an explicit authenticator, or passwords and TLS. The server checks the adopted
address before it accepts a connection.

```csharp
server.Authenticator = authenticator;
server.Listener = TcpConnectionListener.Create(tcp =>
    tcp.EndPoint = new FileHandleEndPoint(handle, FileHandleType.Tcp));
```

## Listen over TLS

Import `Assimalign.Cohesion.Connections.Security` for the TLS options. Give the server a
certificate with its private key and keep it available for the lifetime of the listener.
Here `sql` is the engine builder and `serverCertificate` is an `X509Certificate2`.

```csharp
var endpoint = new Uri("cohesion-db://127.0.0.1:5740");
var tlsOptions = new TlsServerOptions
{
    AuthenticationOptions = { ServerCertificate = serverCertificate },
};
sql.AddServer(server => server.Listen(endpoint, tlsOptions));
```

Use TLS on the client too. Reference `Assimalign.Cohesion.Connections.Tcp` for
`TcpConnectionFactory`. Set `TargetHost` to the DNS name on the certificate, even when
dialing an IP address. For a private issuer, give the client the issuer's public certificate.
For a self-signed server, use its public certificate as `trustedRoot`. Omit
`CertificateChainPolicy` to use the system trust store.

A chain policy checks revocation online by default. The client then refuses a certificate
whose issuer publishes no revocation list. Set `RevocationMode` to `NoCheck` for such an
issuer and leave it out for any other.

```csharp
var clientOptions = new TlsClientOptions
{
    AuthenticationOptions =
    {
        TargetHost = "db.example.com",
        CertificateChainPolicy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            CustomTrustStore = { trustedRoot },
            RevocationMode = X509RevocationMode.NoCheck,
        },
    },
};
var factory = new TcpConnectionFactory().UseTls(clientOptions);
var options = new DatabaseClientOptions
{
    Settings = DatabaseConnectionSettings.For(endpoint, "app"),
    ConnectionFactory = factory,
    Family = SqlProtocol.Family,
};
await using var client = DatabaseClient.Create(options);
```

See [listener composition](DESIGN.md#listener-composition) for certificate selection,
handshake limits and the distinction between TLS and database authentication.

## Delivery and acceptance (#1391)

The Linux NativeAOT sample authenticates and checks Ping on all five models over plain TCP
and TLS. The [SDK fixture](../../Assimalign.Cohesion.Database.Testing/fixtures/Assimalign.Cohesion.Database.TcpSdkHost/README.md)
exercises both methods with only the SDK's compiler references.

## Native function dispatch canary

After the five-model handshake/Ping checks, the TCP NativeAOT sample registers a typed delegate
and a protected-core key-value function on an engine builder. A real TCP connection invokes both
through parameterized CALL over the existing Execute/result frames and checks each Int64 result
and its metadata. This covers application callback dispatch in a trimmed native server without
adding a wire message, protocol version or project reference.
