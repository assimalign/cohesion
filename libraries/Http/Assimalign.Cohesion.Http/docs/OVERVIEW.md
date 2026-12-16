# Assimalign.Cohesion.Http

The transport-independent HTTP contracts and protocol value objects used by
Cohesion clients, transports, and Web features. The package depends on Core;
feature-specific contracts live in the corresponding Http feature packages.
See [DESIGN](DESIGN.md) for protocol semantics and compatibility decisions.

## Exchange contracts

Every request and response exposes `Trailers`. Check `IsSupported` to distinguish
an empty trailer section from an exchange that cannot carry one. Read request
trailers after the body ends and queue response trailers before completion.

Every `IHttpExchangeControl` reports two independent outcomes. `ClientFaultStatusCode`
is the request fault status or `null`. `ResponseAbortedByClient` is `true` when the
transport ended the response because the client abandoned it or read too slowly.

## Structured fields and forwarding nodes

`StructuredFieldBareItem` factories validate values before retaining them.
Integers accept ±999,999,999,999,999. Decimals must remain within
±999,999,999,999.999 after rounding to three fractional digits with
round-half-to-even; `AsDecimal()` still returns the original input.
`FromDisplayString` accepts Unicode scalar values, including valid UTF-16
surrogate pairs, and rejects unpaired surrogates with `ArgumentException`.
Numeric range failures throw `ArgumentOutOfRangeException`.

`HttpForwardedNode.FromIPAddress(address, port)` accepts no port or a port
from 0 through 65535. Its parser enforces that range for IP nodes; `unknown`
and obfuscated names preserve numeric ports of one through five digits, such
as `unknown:99999`. Obfuscated ports remain supported. See DESIGN for the
earlier validation and stricter IP-node parsing changes from preview.1.

## Status codes

Use a named accessor for a standard response. For example,
`HttpStatusCode.ContentTooLarge` has value `413` and reason phrase `Content Too Large`.

Construct `new HttpStatusCode(299)` or assign `HttpStatusCode status = 299` for
any integer from 100 through 599. Outside that range `IsValid` returns false
and construction throws. Reserved codes `306` and `418` have no named accessor.
Like any code absent from the phrase table, they have an empty `ReasonPhrase`.
`ToString()` preserves the HTTP/1.1 separating space, as in `"299 "`.
HTTP/2 and HTTP/3 send only the digits.
See [DESIGN](DESIGN.md#status-codes-and-reason-phrases-rfc-9110-15) for the
reserved-code and interim-response rules.

## Query values

Parse with `new HttpQuery("?tag=first&tag=&tag=last").Parse()`.
The collection has one key and its `query["tag"]` value contains three ordered
strings: `"first"`, `""`, and `"last"`. Enumerate that value or use its
integer indexer and `Count` to read all occurrences. Its `Value`, `ToString()`,
and typed scalar getters return the first occurrence (decision 31).

`HttpQueryCollection.Add` appends occurrences; assigning its key indexer
replaces all values for that key. `HttpQuery.Create(query)` encodes every
occurrence for a redirect or rewritten URL. Collection `Count` counts keys.
`IHttpQueryCollection.Source` returns the query text a parsed collection came
from until the collection changes; code that passes the query on as the client
sent it, such as a proxy, reads it before falling back to `HttpQuery.Create`.
Its default implementation returns `null`, so an implementation that does not
track its source gets a rebuilt query, never stale text.
These behaviors replace preview.1's last-value parsing; see the compatibility
and caller audit in DESIGN before upgrading code that sends duplicate keys.

Transport integrations distinguish the `IConnection` identity/lifetime root from `IDuplexConnection` byte pipes and `IMultiplexedConnectionStream` streams. Core HTTP request/response and connection-info contracts do not acquire a transport dependency.

## Configured fields

Use `HttpFieldName name = "X-Trace"` and `HttpFieldValue value = "enabled"`
for validated configuration; use `TryCreate` when invalid text is expected. Names
compare without case sensitivity; values preserve case. Nullable string assignments
keep null as absence. A required consumer still refuses `default`.
Values retain all RFC obs-text (`U+0080-U+00FF`), including C1 controls; RFC CTLs
other than internal HTAB and surrounding SP/HTAB are rejected.

`HttpAltService` accepts null/empty same-host values and rejects hosts containing
controls, spaces or tabs before an advertisement can be formatted.

The public media-type/forwarded parameter, cache extension directive and weighted
preference constructors require RFC 9110 token names or values. Invalid non-empty
tokens throw `ArgumentException` immediately. `HttpContentTypes.CreateMap` accepts
bare or dotted single extensions such as `css` and `.css`; empty keys, extra dots
and path separators throw during map creation. These are stricter construction
rules than preview.1; see DESIGN for compatibility details.

## Exchange interceptors

The transport calls `IHttpExchangeInterceptor` hooks during request parsing and response
delivery. Derive from `HttpExchangeInterceptor` to override only the hooks you need.

The transport supplies `CanHaveBody` from request framing and initializes the body-size
limit and both minimum data rates from the listener. A `null` limit disables that check.
Only `HttpExchangeInterceptorRequestContext.Protocol` may be omitted. It defaults to
`null` and accepts an RFC 9110 token such as `websocket` for extended CONNECT.
Invalid values throw during initialization. The transport rejects malformed peer
protocol names before creating the context.

Every response context includes a response body sink and a non-null `Control`. Check the
control's capability probes before requesting an interim write, takeover or tunnel.
