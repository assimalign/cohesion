# HTTP Transport Examples

This directory contains runnable localhost examples for the rebuilt HTTP transport layer:

- `Assimalign.Cohesion.Http.Connections.Examples.Http1`
- `Assimalign.Cohesion.Http.Connections.Examples.Http2`
- `Assimalign.Cohesion.Http.Connections.Examples.Http3`

Each example:

1. Awaits `HttpConnectionListener.BindAsync` and reads the assigned loopback port before starting the accept loop.
2. Uses `HttpClient` to send a real request to `localhost`.
3. Prints the negotiated protocol version and response payload.

## Run

```powershell
dotnet run --project .\examples\Assimalign.Cohesion.Http.Connections.Examples.Http1\Assimalign.Cohesion.Http.Connections.Examples.Http1.csproj
dotnet run --project .\examples\Assimalign.Cohesion.Http.Connections.Examples.Http2\Assimalign.Cohesion.Http.Connections.Examples.Http2.csproj
dotnet run --project .\examples\Assimalign.Cohesion.Http.Connections.Examples.Http3\Assimalign.Cohesion.Http.Connections.Examples.Http3.csproj
```

## Notes

- The HTTP/2 example uses TLS with a self-signed loopback certificate and negotiates `h2` through ALPN.
- The HTTP/3 example uses QUIC and requires a QUIC-capable platform and runtime.
- If the HTTP/3 sample fails during the QUIC/TLS handshake, verify local QUIC support and certificate handling on the host machine before debugging the HTTP/3 frame layer.
- All examples are single-request samples intended to demonstrate real end-to-end protocol flow on localhost.
- The incremental **response-streaming** write path these transports expose (chunked / DATA-frame streaming) is demonstrated end-to-end by the Server-Sent Events sample under `libraries/Http/Assimalign.Cohesion.Http.ServerSentEvents/examples`, which composes this transport with the SSE feature package.
