# Assimalign.Cohesion.Http — Design

The HTTP protocol core: wire-level request/response/header/field models shared
by every transport, client, and server in the family. This document captures
the design decisions behind the parts of the core that are easy to get wrong;
it grows as areas are touched rather than attempting to re-document the whole
surface at once.

## Configured field grammar (#1476)

`HttpFieldName` and `HttpFieldValue` are generated value objects for composition.
They are base HTTP grammar (decision V2), with no feature-specific contract.
The name is a non-empty RFC 9110 §5.1 token, refuses pseudo-headers, and uses
`OrdinalIgnoreCase` identity while preserving spelling. Values use `Ordinal`
identity, permit empty content and internal HTAB, and reject every other RFC CTL
(`%x00-1F / %x7F`) and boundary SP/HTAB. All RFC 9110 §5.5 obs-text (`%x80-FF`),
including Unicode C1 controls (`U+0080-U+009F`), is preserved as field content,
matching the existing wire normalization rule.
Their `IsValid` methods compose the existing span-based field syntax checks;
`TryCreate` supports non-throwing composition. Nullable string conversions preserve
absence, and consumers reject `default` wherever an actual value is required.

Neither `HttpHeaderKey` nor `HttpHeaderValue` changes, so request parsing does not
acquire configuration validation. Compared with 10.0.0-preview.1 these two types
and their generated constructors, conversion, comparison and JSON surfaces are
additions. Feature packages document the configuration signatures they adopt.

## Field sections, repeated fields, and trailers

### The model

HTTP messages carry two ordered **field sections**: the header section before
the body and an optional **trailer section** after it (RFC 9110 §6.3, §6.5).
The core models them with the same primitive — `IHttpHeaderCollection` /
`HttpHeaderValue` — because a trailer field is structurally a header field; what
differs is the *lifecycle* and the *eligibility rules*, not the representation.

- **Headers** are available as soon as the message head is parsed and live on
  `IHttpRequest.Headers` / `IHttpResponse.Headers`.
- **Trailers** are a separate section modeled with their own collection type,
  `IHttpTrailerCollection : IHttpHeaderCollection`, surfaced directly on
  `IHttpRequest.Trailers` / `IHttpResponse.Trailers`.

### Small header collections and cached fields (#1417)

A parameterless `HttpHeaderCollection` holds its first field in the collection
itself. Subsequent distinct fields use a lazy dictionary, while the first field
remains inline. Seeding a response with a process-cached `Date` therefore allocates
nothing and consumes none of the dictionary capacity needed by application
fields. The core knows no Date policy or clock; this is generic collection
storage, and the transport owns the default field and its lifetime.

The capacity constructor retains a preallocated dictionary. A constructor passed
a dictionary retains that exact live store, including a caller's comparer and
later external mutations. `AsReadOnly` points at the original collection, so a
view created while it is empty follows later inline insertion, dictionary growth,
removal and reuse. Mutations through the view still fail. `Add` retains an empty
value as a present field; assigning an empty value through the indexer removes
it. Enumeration visits the inline field and then the dictionary. Field-name order
after removals and reinsertions is unspecified, as it was for dictionary storage;
repeated values within a field retain their order.

This changes no public contract from 10.0.0-preview.1. It removes the eager empty
dictionary allocation and the first field's bucket/entry allocations. The
collection itself carries the inline key/value and the live-view reference;
larger collections still allocate their ordinary dictionary. The alternative,
putting the first field into that dictionary when the second arrives, would make
a default Date trigger an extra resize at ordinary field capacity boundaries.

### Why trailers belong on the core message interfaces (not behind a feature)

Cookies, sessions, forms, and antiforgery are *layered application* semantics,
so they live behind features and extension members and the core message
interfaces stay free of them. Trailers are different in kind: they are
**wire-level message structure** defined by RFC 9110 §6.5 and carried by every
HTTP version — chunked transfer in HTTP/1.1 (RFC 9112 §7.1.2) and the trailing
HEADERS field section in HTTP/2 (RFC 9113 §8.1) and HTTP/3 (RFC 9114 §4.1).
The principled line the core draws is therefore: *what every HTTP message
structurally has* (`Headers`, `Body`, `Trailers`) belongs on the core
request/response interfaces; *layered semantics* belong in features. Trailers
sit on the former side, beside `Headers`.

`IHttpTrailerCollection : IHttpHeaderCollection` is the natural shape — a
trailer section *is* a field section, so it reuses the entire header surface
(get/set/add/remove/enumerate) and adds only `IsSupported`. A trailer
collection can be passed anywhere a header collection is expected (shared
rendering logic, the `HttpFieldRules` classifier, etc.).

### `IsSupported` and failing loudly

`IsSupported` is a **capability** signal: whether this exchange surfaces a
trailer section. When `false`, `HttpTrailerCollection` is empty and
**mutation throws** `InvalidOperationException`, so a server that adds trailers
to an exchange that physically cannot transmit them fails at the point of
addition rather than silently dropping them on the wire. The shared
`HttpTrailerCollection.Unsupported` singleton is the default.

The `Assimalign.Cohesion.Http.Connections` transports report it per direction
and version (decision 18, `docs/libraries/Http/DECISIONS.md` ADR 2):

| Version | `Request.Trailers` | `Response.Trailers` |
|---|---|---|
| HTTP/1.1 | Supported for a chunked request; unsupported otherwise | Unsupported |
| HTTP/2 | Supported | Supported: sent as a HEADERS frame that ends the stream |
| HTTP/3 | Supported | Supported: sent as a HEADERS frame before the stream's FIN |

A supported request collection is filled once the body has been read to its
end. Every version holds a received trailer section to one rule set: a
connection-specific field or a field in the `IsProhibitedInTrailers` set makes
the request malformed. A supported response collection also refuses, when they
are added, the fields a trailer section cannot carry — pseudo-headers,
connection-specific fields, and the `IsProhibitedInTrailers` set — with
`ArgumentException`. A response to `HEAD` sends no trailers, and a `CONNECT`
exchange reports the response collection unsupported, since its stream becomes
a DATA-only tunnel.

### Interface evolution via a default member

`IHttpRequest.Trailers` / `IHttpResponse.Trailers` are **default interface
members** that return `HttpTrailerCollection.Unsupported`. This let the trailer
section be added to the core message model without breaking the many existing
`IHttpRequest` / `IHttpResponse` implementations (test doubles, adapters): they
inherit the safe unsupported default. The abstract `HttpRequest` / `HttpResponse`
bases override it with a concrete `HttpTrailerCollection` property (and explicit
interface mapping), and the transports override *that* where they actually
surface trailers — HTTP/1.1 for a chunked request, HTTP/2 and HTTP/3 for every
request, each attaching a supported collection it fills from the parsed trailer
section once the body has been read to its end — and where they emit them:
HTTP/2 and HTTP/3 return a supported response collection.

### Repeated fields, combining, and `Set-Cookie`

`HttpHeaderValue` stores either a single string or several, so repeated field
lines are preserved without forcing a lossy early join; the comma-folded
`Value` is computed on demand for the common case where RFC 9110 §5.2 permits
combining a list-valued field into one line.

Combining a field repeated `n` times costs time and allocation linear in `n`.
Every transport combines a repeated line with `HttpHeaderValue.Concat`, one
line at a time. Concat used to copy every value into a new exact array on each
call, which made `n` repeats quadratic. An HTTP/3 request of one-octet QPACK
references reached about 32,000 repeats per request (#1082). Concat now
appends in amortized constant time:

- **Exact arrays up to four values.** The common one-to-four-value field
  allocates exactly what it did before.
- **Geometric growth past four.** The array grows to twice the value count. A
  value past four keeps its array in a small private holder that records how many
  of the array's elements belong to it. Every accessor reads only those
  elements: the indexer, `Count`, `Value`, enumeration, `CopyTo`, `ToArray`,
  equality, and the hash.
- **The struct stays one reference wide.** `_values` is the only field: `null`,
  a string, a caller's array, or the holder. The struct is 8 bytes on 64-bit, so
  a header collection's dictionary entry stays 24 bytes. A count field beside the
  reference would have padded the struct to 16 bytes and every entry to 32, on
  every request, response and trailer collection, to serve fields repeated five
  or more times. One field also cannot be read torn.
- **Atomic slot claims.** The next append writes into the first spare slot,
  claimed with a compare-and-exchange from `null`, and returns a new holder. The
  first append from a given value takes the slot. Any other append from that
  value finds the slot taken and copies, on any thread, so two values appended to
  one original never see each other's. Appended values are never `null`, and only
  a holder's array has spare slots, so a caller's array is never written to.
- **Accepted costs.** Each append past four allocates one 32-byte holder (on
  64-bit), so `n` repeats allocate about `32n` bytes of holders plus the arrays.
  A value can hold its array alive at up to twice the size its values need.

The alternative was to group repeats in every transport before building the
collection. That fixes each caller separately, and any caller that misses it
stays quadratic. Fixing Concat covers HTTP/1.1, HTTP/2, HTTP/3, the trailer
readers, and `AppendValue` in one place. `Cookie` is the exception. Its crumbs
join into one string with `"; "`, and an immutable string cannot grow in place,
so `HttpFieldNormalization.CombineFieldValue` copies the growing value for
every crumb. The HTTP/2 and HTTP/3 transports collect a section's crumbs and
join them once at the end of the section (#1082).

`Set-Cookie` is the field that must **never** be folded: each cookie occupies
its own field line (RFC 9110 §5.3, RFC 6265 §3), and HTTP/2 / HTTP/3 likewise
keep each `Set-Cookie` distinct. The cookie *request* header, conversely, is
coalesced with `"; "` (not `","`) when split across HTTP/2 field lines
(RFC 9113 §8.2.3). These are not ad-hoc checks scattered through the
transports — they are stated once in `HttpFieldRules`.

### `HttpFieldRules` — one source of truth for field classification

`HttpFieldRules` is the version-neutral statement of which fields are special:

- `IsConnectionSpecific` — `Connection`, `Proxy-Connection`, `Keep-Alive`,
  `Transfer-Encoding`, `Upgrade` (RFC 9110 §7.6.1). These apply to one
  connection and must not cross a version boundary; HTTP/2 and HTTP/3 treat
  their presence as malformed.
- `IsSingleton` — fields that must appear at most once because combining them
  changes meaning (`Content-Length`, `Host`, `Content-Type`, …).
- `IsSetCookie` / `ProhibitsCombining` — the no-fold rule.
- `IsProhibitedInTrailers` — the RFC 9110 §6.5.1 exclusion set (framing,
  routing, request modifiers, authentication, content-processing controls, and
  the `Trailer` field itself). Every transport checks it on a received trailer
  section, HTTP/1.1's chunked reader included, and HTTP/2 and HTTP/3 also check
  it on a response trailer collection, so framing/routing fields like
  `Content-Length` never travel in a trailer section: a received trailer section
  carrying one is malformed, and a response trailer collection refuses one when
  it is added.

Keeping these rules in one place is what lets the cross-version normalization
layer (the `.11` work) translate fields between HTTP/1.1, HTTP/2, and HTTP/3
deterministically instead of re-encoding the quirks at every call site.

### AOT posture

No reflection, no runtime code generation. Classification is a set of
case-insensitive `HashSet<string>` lookups; the trailer carriers are plain
dictionaries. Fully AOT/trim safe.

### Non-goals

- **Trailer emission / per-version surfacing.** The core models the trailer
  collection; whether a given transport surfaces or emits it is the transport's
  concern, and `IsSupported` reports the truth per exchange (the table above).
  The HTTP/1.1 (chunked), HTTP/2 (#1314) and HTTP/3 (#1066) transports surface
  request trailers, and HTTP/2 and HTTP/3 send response trailers (#1315).
  HTTP/1.1 response trailers stay out (decision 18): a buffered HTTP/1.1
  response carries `Content-Length`, and HTTP/1.1 clients rarely consume chunked
  trailers. If a consumer appears, the model makes it a drop-in
  (`IsSupported = true` + a populated `HttpTrailerCollection`).
- **Per-field parsers.** `HttpFieldRules` classifies field *names*; it does not
  parse field *values* (dates, cache-control directives, etc.). Value parsing
  belongs to the field-specific consumer, and the shared toolkit those consumers
  build on for RFC 9651 syntax is the structured-fields surface documented below.
  The typed consumers for the timestamp, caching, and validator fields
  (`Date`/`Last-Modified`, `Cache-Control`, `ETag`, and the conditional-request
  fields) are documented under **HTTP caching and validators** below.
  `HttpFieldRules` stays name-classification only.

## Cross-version normalization

`HttpFieldNormalization` is the operational layer over `HttpFieldRules`: where
`HttpFieldRules` classifies field *names*, `HttpFieldNormalization` performs the
*translation operations* a transport applies while turning a wire field section
into an `IHttpRequest` / `IHttpResponse`. It exists so HTTP/1.1, HTTP/2, and
HTTP/3 normalize the shared concepts identically instead of each re-encoding the
quirks.

### What it centralizes

- **Authority resolution** (`ResolveAuthority`) — an explicit authority (the
  HTTP/2 / HTTP/3 `:authority` pseudo-header, or the HTTP/1.1 absolute-form
  target authority) supersedes the `Host` header, then falls back to `Host`,
  then to `HttpHost.Empty` (RFC 9112 §3.2.2, RFC 9113 §8.3.1, RFC 9114 §4.3.1).
  HTTP/2 (`Http2Stream`) and HTTP/3 (`Http3HeaderCodec`) both call it, so a
  request with `:authority` set and a conflicting `Host` resolves the same way
  on both.
- **Connection-specific rejection** (`IsForbiddenInHttp2Or3` +
  `IsTeValueValidInHttp2Or3`) — `Connection`, `Proxy-Connection`, `Keep-Alive`,
  `Transfer-Encoding`, and `Upgrade` are forbidden in HTTP/2 and HTTP/3, and
  `TE` may only be `trailers` (RFC 9113 §8.2.2, RFC 9114 §4.2). The HTTP/2 HPACK
  decoder and the HTTP/3 codec share this rule — closing a real gap where the
  HTTP/3 path previously did not reject these fields.
- **Repeated-field combining** (`CombineFieldValue`) — the request `Cookie`
  field coalesces with `"; "` (RFC 9113 §8.2.3, RFC 9114 §4.2.1); `Set-Cookie`
  is never folded; other list fields combine as distinct values. Previously the
  HTTP/3 path combined cookies with a comma; now it matches HTTP/2.
- **Request-target forms** (`ValidateExtendedConnect`, `ValidateRequestTarget`)
  — the pseudo-header shapes HTTP/2 and HTTP/3 share. An extended CONNECT
  carries a non-empty `:protocol` with `:scheme`, `:path`, and `:authority`
  (RFC 8441 §4, RFC 9220 §3). A classic CONNECT carries the host and port in
  `:authority` and neither `:scheme` nor `:path` (RFC 9113 §8.5, RFC 9114 §4.4),
  and a `:path` that starts with `*` is exactly `*` on an OPTIONS request
  (RFC 9110 §7.1, #1334). `:path`, `:authority`, and every `Host` value hold
  only VCHAR, as HTTP/1.1 holds its request line and `Host` (#1341, #1387):
  HPACK and QPACK decode obs-text as Latin-1, which an ordinary value may
  carry but no request target or host does. `ValidateRequestTarget` also
  holds `:method` to what `HttpMethod` can represent, a token (RFC 9110
  §9.1) of at most 32 characters (`HttpMethod.MaximumLength`, internal), so
  a request that passes can always be built with
  `HttpMethod.GetCanonicalizedValue`, which throws for anything else. Both
  return a violation message rather than throw, and the message never
  quotes the peer's text, so HTTP/2 resets the stream with `PROTOCOL_ERROR` and
  HTTP/3 with `H3_MESSAGE_ERROR`. `ValidateRequestTarget` reuses
  `HttpRequestTarget.TryParse` for the authority-form, so HTTP/1.1, which
  parses its request line through the same type, accepts the same CONNECT and
  asterisk-form targets.
- **Field syntax** (`IsValidFieldName`, `IsValidFieldValue`,
  `IndexOfInvalidControlCharacter`) — the one field rule every reader and
  writer applies, received or sent (#1341; decision 27 of the HTTP/Web
  program). The members take `ReadOnlySpan<char>`, allocate nothing, and
  return a boolean or an index, so each caller raises its own error: a `400`
  on HTTP/1.1, a malformed-request stream error on HTTP/2 and HTTP/3, an
  exception before the first byte on a writer.
  - A **name** is a token, `1*tchar` (RFC 9110 §5.1, §5.6.2). That excludes
    every HTTP/1.1 delimiter (SP, HTAB, `:`, CR, LF), every control character,
    and every non-ASCII character. HTTP/2 and HTTP/3 also require lowercase and
    check that themselves; pseudo-headers are not field names.
  - A **value** has no NUL, CR, or LF, and no SP or HTAB at either end
    (RFC 9110 §5.5, RFC 9113 §8.2.1, RFC 9114 §4.1.2, §10.3). This is the minimum a
    recipient must enforce and a sender must never break: CR and LF end an
    HTTP/1.1 field line, and a hop that strips boundary whitespace changes the
    value.
  - **Other control characters** are a separate, stricter check:
    `IndexOfInvalidControlCharacter` finds any CTL but HTAB (`%x00-08`,
    `%x0A-1F`, `%x7F`), NUL, CR, and LF included. RFC 9110 §5.5 calls such a
    value invalid but lets a recipient keep it, so the check is a separate
    member. HTTP/1.1 applies it to every received value once SP and HTAB are
    trimmed. obs-text (`%x80-FF`, C1 controls included) is a valid octet in
    both rules.
  - The rules judge characters, not octets. Every reader decodes a field
    octet as Latin-1 (HTTP/1.1 since #1341, QPACK, and HPACK since #1387), so
    obs-text reaches the rules as the character of the same value, and a
    character above U+00FF is never produced by a reader; it is left to the
    encoder that writes it.

  Callers: HTTP/1.1's `Http1FieldLine`, for headers and chunked trailers, and
  `Http1ChunkExtensions`, for the tokens and quoted strings of chunk
  extensions. Since #1183 every response head writer applies `IsValidFieldName`
  and `IndexOfInvalidControlCharacter` to each field line as it encodes it, on
  all three versions and in the `Http.ProtocolUpgrade` 101 writer, and refuses
  the head before writing a byte with an `HttpException` whose code is
  `HttpErrorCode.InvalidResponseField`. The one refusal that comes after bytes
  went out is a streamed response's trailer section, which follows its head and
  body; the transport resets that stream. The code is the same in both cases, so
  its documentation tells a caller to check `IHttpExchangeControl.HasResponseStarted`
  before replacing the response, and each public member that throws it
  (`IHttpExchangeControl`'s interim write and tunnel accept, and the interim
  response, extended CONNECT, protocol upgrade, and response streaming features)
  documents what the refusal leaves behind. A sender may not generate a value
  outside `field-content`, so the writers refuse every control character but
  HTAB, not only NUL, CR, and LF. They do not refuse SP and HTAB at a value's
  ends, which split nothing and are not part of the value; the HTTP/2 and
  HTTP/3 encoders, whose versions make such a value malformed, send it without
  them. Since #1376 the HTTP/2 and HTTP/3 decoders
  apply the same rule to every received field line, heads and trailer sections
  alike (`HttpReceivedFieldRules` in the transport): a lowercase token name, and
  a value that passes `IsValidFieldValue` and holds no other control character
  either, so all three versions refuse the same requests. A check in the header
  collection alone would not be enough: any `IHttpHeaderCollection`
  implementation could bypass it, and a value built over an array shares that
  array with its caller.

### Version-specific boundaries that must NOT cross

The normalization layer is deliberately the *only* place these
version-spanning rules live, but some behaviors are intentionally version-local
and must not be normalized away:

- **Framing fields** (`Transfer-Encoding`, `Content-Length`, `Connection`,
  `Keep-Alive`) are HTTP/1.1 connection mechanics. They are rejected — not
  translated — when they appear in HTTP/2 / HTTP/3, because their semantics do
  not exist there.
- **Pseudo-headers** (`:method`, `:scheme`, `:path`, `:authority`) are an
  HTTP/2 / HTTP/3 concept; they are reconciled into the version-neutral
  request shape (method, scheme, path, host) at decode time and never emitted
  as ordinary fields on the HTTP/1.1 side.

### AOT posture

Pure logic over the existing collections — no reflection, no codegen. Fully
AOT/trim safe. The field-syntax checks scan spans with `SearchValues<char>`
and `IndexOfAny`, which vectorize and allocate nothing.

## Host values and allowlist matching

`HttpHost` carries the request's effective authority exactly as the transport
resolved it (`ResolveAuthority` above). On top of that raw value it exposes the
split into normalized host and port components, and `HttpHostMatcher` compiles
a host **allowlist** from patterns. The enforcement middleware lives in the
`Web.HostFiltering` feature package (issue #781); the matching primitives live
here per the typed-protocol-primitives rule — like the caching and range
toolkits, they are value logic every consumer must agree on, not Web behavior.

**Why an abstract class, not an interface.** `HttpHostMatcher` is a public
abstract class carrying its factories (`Create`, `MatchAny`) as static members,
with the compiled pattern matcher as the internal default implementation —
rather than the repo-default `IHttpHostMatcher` + static factory pair. Owner
decision (2026-07-16): one extensible concrete contract reads better than an
interface-per-concept for a primitive with exactly one meaningful default
implementation, and the base class gives derived matchers guided defaults
(`IsMatchAny => false`) an interface cannot. Precedent: the Dns area's
abstract-class contracts (contrast with FileSystem's interfaces). The deviation
is scoped to this type and marked at the declaration.

### The component split (`TryGetComponents`, `Host`, `Port`)

`TryGetComponents` is a span-based structural split of `host[:port]`, exposed
alongside allocating `Host` / `Port` convenience properties:

- A bracketed IPv6 literal is exposed **without** its brackets, so `[::1]` and
  `::1` yield the same component (bracket-insensitive comparison falls out for
  free).
- An unbracketed value containing multiple colons is treated as an IPv6 literal
  tolerated bracket-insensitively — such a value cannot carry a port.
- Malformed shapes return `false`: an unterminated/empty bracket form, junk
  after the closing bracket, a trailing `host:` with no digits, or a port that
  is not a decimal 1–65535. `Host` falls back to the raw value in that case.
- The split is structural, not semantic: host characters are not validated
  against the `reg-name` grammar and IPv6 contents are not parsed as addresses.
- Only SP and HTAB are trimmed from the value before the split (RFC 9110
  §5.6.3, `HttpFieldSyntax.TrimOws`). `string.Trim()` also stripped `U+0085`
  and `U+00A0`, which an HTTP/1.1 transport decoding octets as Latin-1 can
  deliver, so `api.test\xA0` matched an `api.test` allowlist entry while a front
  end that routes on the raw value saw another host (#1341). HTTP/1.1 now
  answers such a `Host` with `400` before it reaches `HttpHost`; the narrower
  trim also covers the HTTP/2 and HTTP/3 `:authority`. The routing constraint's
  matcher trims the same way.

**Parity with routing.** Parity is now *shared code*, not two mirrored copies:
the structural `host[:port]` split (`TrySplitHostPort`) and the port parse
(`TryParsePort`) are public static operations on `HttpHost` that the Web routing host
constraint (`RouteHostConstraint`, #788) also calls,
so the bracket rules, single-colon rule, and 1–65535 port range are one copy of
the logic (#890). `TryGetComponents` layers this primitive's stricter rule on
top of the shared split: it validates the port as part of parsing and reports a
present-but-invalid port as malformed. The routing constraint reuses the same
structural split but defers the port parse, so it can tolerate junk port text on
a route that does not constrain the port. Selection can afford that leniency; a
validation primitive claiming "components" cannot — same split, different port
policy, no drift.

These operations are a public composition seam for authority consumers that need
to select their own port policy. The split returns spans into the original input,
preserves whitespace, and does not validate host characters or port text. Port
parsing accepts only decimal 1–65535. Both return `false` for malformed input and
do not throw. The existing `TryGetComponents` remains the fully validated port
convenience. No shipped assembly needs access to HTTP internals.

### The allowlist matcher

`HttpHostMatcher.Create` compiles patterns once into an immutable matcher:

- **Grammar:** `*` (match any), an exact host (name, IPv4, or IPv6 literal in
  either bracket form), or a wildcard subdomain `*.example.com` — any depth,
  apex excluded. The stored wildcard suffix keeps its leading dot, which is
  what enforces the label boundary (`evilexample.com` cannot match).
- **Precompiled:** normalized exact entries and wildcard suffixes in plain
  arrays; a request costs one component split plus ordinal-ignore-case span
  comparisons. No regex, no reflection, nothing per-request.
- **Fail-fast creation:** a pattern that carries a port, is malformed, or
  misuses `*` throws at `Create` — a pattern that could never match is a
  configuration error, not a runtime condition. An empty allowlist also throws
  (it would compile to deny-all); `*` beside a typo still validates the typo.
- **Match-any is honest:** `*` disables host checking entirely — even a
  malformed host passes. Structural strictness comes from real allowlists, and
  the empty-host policy belongs to the enforcement layer, not the matcher.

### Validation vs selection

The matcher answers *"is this host one of mine?"* — allowlist **validation**,
enforced as a 400 by the `Web.HostFiltering` middleware. Routing's host
constraints answer *"which endpoint serves this host?"* — **selection** (#788,
`RequireHost`). They share component semantics by design so a given wire value
means the same thing on both paths, but they are different questions: do not
fold one into the other. (A route host mismatch skips a candidate; an allowlist
mismatch rejects the request.)

### AOT posture

Pure span logic over strings — no reflection, no codegen. Fully AOT/trim safe.

### Non-goals

- **No DNS and no IDN/Punycode mapping** — comparison is against what the
  client actually sent on the wire.
- **No IPv6 address canonicalization** — `::1` and `0:0:0:0:0:0:0:1` are
  different patterns; bracket removal is the only normalization. Write the
  form clients send.
- **No port-aware allowlisting** — host validation is host-identity; which
  ports are served is a listener/binding concern. (Routing's host constraints
  *do* match ports, because selection legitimately needs them.)
- **No `reg-name` charset validation** — against a real allowlist, junk hosts
  fail to match anyway; the grammar check would add cost without adding
  security.

## Query parameters (`HttpQuery`)

`HttpQuery.Parse` splits the raw query on `&`, splits each parameter on its
first `=`, and percent-decodes both halves (RFC 3986 §2.1) into an
`HttpQueryCollection`. Every transport parses the query through it, so a query
reads the same on HTTP/1.1, HTTP/2 and HTTP/3.

A parameter with an empty name — `?=1`, a bare `=` — is **skipped** (#1323).
`HttpQueryKey` is never empty, and RFC 3986 §3.4 gives the query no syntax that
would make such a parameter an error, so it is left out of the collection and
stays visible only in the raw `HttpQuery.Value`. Before #1323 the parse threw
`ArgumentException` while the transport read the request head, so any client
could fail its own connection or stream, and have the server log the failure as
a defect, with one `=`.

### Repeated values (#1335, decision 31)

A key maps to an ordered `HttpQueryValue` list. `HttpQuery.Parse` appends
instead of replacing, including empty and interleaved occurrences. `Count`
on the collection still counts distinct keys; `Count` on a value counts its
occurrences. Existing case-insensitive key matching is unchanged. The values
follow the ordered name/value model in the [WHATWG URL parser](https://url.spec.whatwg.org/#urlencoded-parsing);
this change does not alter the existing plus-sign or empty-name parsing rules.

`Value`, `ToString`, conversion to string, and typed scalar getters read the
**first** occurrence. Enumerating or indexing the value reads every occurrence,
without comma joining. `HttpQueryValue.Empty` has zero occurrences and a scalar
empty string; `new HttpQueryValue("")` has one empty occurrence. Equality and
hashing compare the whole ordered list. `HttpQueryCollection.Add` appends;
its setter replaces the whole list, and removal removes the key and all values.
The existing dictionary constructor still wraps its store.

The value privately reuses `HttpHeaderValue`'s immutable geometric append
storage, avoiding quadratic copies for attacker-controlled repeats without
adopting header comma-folding. No collection interface gains a member, no
reflection is introduced, and the value remains one reference wide. The Web
endpoint generator emits loops over this list for supported query sequences;
scalar bindings still use `Value`.

**Breaking changes from 10.0.0-preview.1**, accepted during previews on decision
15's terms: parsed duplicates select the first scalar instead of the last;
`Add` appends duplicates instead of throwing; value equality observes all
occurrences; a missing value is distinct from one explicitly empty occurrence.
Serialization now includes every value. Supported scalar sequence parameters
in generated endpoints infer query binding; an explicit `[FromBody]` retains
body binding (see Web.Api's DESIGN).

**In-repository caller audit.** No caller or existing test explicitly requires
last-wins. The following scalar readers now observe the first occurrence:

- `ConfigurationEndpointService` (ConfigurationStore.Hosting): `name`.
- `SecretsEndpointService` (SecretStore.Hosting): `path`, `name`,
  `application`, and `resource` through its query helper.
- `LogSpaceHttp`: `limit`, `since`, `resource`, and `cursor`.
- `EndpointBindingGenerator`: explicit scalar query binding and scalar
  route-to-query fallback; Http.Connections' HTTP/1, HTTP/2 and HTTP/3 examples:
  `name`.
- `HttpLoggingMiddleware.SerializeQuery` and
  `WebServerTelemetry.GetQueryAttribute`: their existing scalar projection
  records the first occurrence once per key. Their disclosure/redaction scope
  is unchanged.

Non-scalar consumers were checked too. `OutputCacheKeyBuilder` now includes
all occurrences in order for both all-key and selected-key variation, with
escaped components so decoded separators cannot collide. `HttpQuery.Create`
now writes every occurrence, covering HTTPS and directory redirects and
`RewriteContext` serialization. `RewriteUrl` parses replacements through the
same parser. Request wrappers retain the complete collection by reference.

## Writing a path and a query back out (`ToUriComponent`, `HttpQuery.Create`)

Every transport hands middleware a **decoded** request: `HttpPath.FromUriComponent`
decodes the path, and `HttpQuery.Parse` decodes the query into a collection. A
component that writes the request back into a URL, such as a redirect's
`Location`, needs the inverse of each, and before #1324 the Web redirects wrote
the decoded path as it was: `/caf%C3%A9` became `/café`, which the HTTP/1.1
writer sends as `/caf?`, and `/100%25` became `/100%`, which is not a URI
reference (RFC 9110 §10.2.2). The inverses live here, beside the decoder whose
rules they have to mirror:

- **`HttpPath.ToUriComponent()`** encodes each segment (RFC 3986 §3.3): `/` and
  every `pchar` (unreserved, sub-delims, `:` and `@`) are written as they are,
  and everything else is percent-encoded as UTF-8, a lone surrogate as U+FFFD. A
  `%` is written as `%25`, **except** where it begins an escape `UrlDecoder`
  leaves as written, which a decoded path can only carry because the request did:
  - `%2F` or `%2f`. `UrlDecoder` never decodes an encoded slash, so it can never
    become a segment separator (the routing `{**}` invariant depends on that).
  - A sequence that is not valid UTF-8: an invalid or lone byte (the Latin-1
    `/caf%E9`, a stray continuation `%A9`), a truncated sequence (`/%C3` at the
    end), an overlong one (`%C0%AE`) or an encoded surrogate (`%ED%A0%80`).

  Encoding the `%` of either kind again would write `%252F` or `%25E9`: it
  decodes to the same `HttpPath`, but it is a different URI, which a cache or
  another server in front reads as another resource. `UrlDecoder.DecodesEscapeAt`
  runs the decoder's own rule at the `%`, so the two cannot drift; any other `%`
  must have arrived as `%25`, because the decoder would have decoded it, and is
  escaped. The rule is applied to the decoded text and holds for the encoded
  text: an escape that a lead byte needs as its continuation is one the encoder
  keeps, since a character it encodes never starts with a continuation byte. So
  `FromUriComponent(path.ToUriComponent())` equals `path` for every path. A
  request-target in canonical form (upper-case hex, nothing escaped that need not
  be) comes back unchanged, except where it spells as `%25` a `%` that begins an
  escape the decoder leaves: `/a%2F` and `/a%252F` both decode to `/a%2F`,
  `/caf%E9` and `/caf%25E9` both decode to `/caf%E9`, and the decoded form cannot
  tell them apart. Each is written back in the form a client sends, `/a%2F` and
  `/caf%E9`, which decodes to the same path. (#1324's review, 2026-10-10: the
  first version kept only `%2F`, so `/caf%E9` came back as `/caf%25E9`.)
- **`HttpQuery.Create(IHttpQueryCollection)`** joins the entries with `&` in
  key enumeration order and each key's values in arrival order, percent-encodes
  each name and value except for the
  unreserved characters, so an `&`, `=` or `+` inside one cannot split or change
  it, and writes an empty value as the bare name. `Parse` reads it back as the
  same collection. It is not the query the request carried: the collection
  keeps no order across keys and no percent-encoding, so both are rebuilt.
- **`IHttpQueryCollection.Source`** is the query the request carried (#1894).
  `HttpQuery.Parse` records the `HttpQuery` it read on the `HttpQueryCollection` it returns,
  and the collection forgets it on the first change: `Add`, the indexer's setter,
  `Clear`, or a `Remove` that removes an entry. A collection built in code has
  none. Rebuilding with `Create` is lossy in four ways: keys compare
  case-insensitively, so `?Id=1&id=2` merges; repeated keys regroup
  (`a=1&b=2&a=3` becomes `a=1&a=3&b=2`); an empty-name parameter drops; and `+`
  is written as `%2B`, so `?q=hello+world` reaches a form-decoding server as
  `hello+world` instead of `hello world`. A proxy must forward what the client
  sent, and a signed URL breaks on any of the four, so Http.Proxy reads `Source`
  first and calls `Create` only when it is `null`. Every transport (HTTP/1.1,
  HTTP/2, HTTP/3) hands `HttpQuery` the raw query text of the request-target and
  parses through `HttpQuery.Parse`, so on a request `Source` is the query exactly
  as received, percent-encoding included.
  The member is on the interface because consumers hold an `IHttpQueryCollection`
  (`IHttpRequest.Query` returns one): a property only on `HttpQueryCollection`
  would make each of them cast, and every other implementation, such as a wrapper
  or a test double, would fall back to `Create` without a sign. Its default
  implementation returns `null`, which is always safe: an implementation that never
  considers `Source` gets a rebuilt query, never stale text. The one way to get it
  wrong is a wrapper that changes the parameters it exposes and returns its inner
  collection's `Source`; a proxy would then forward a parameter the wrapper removed,
  so the member's documentation forbids it.

A space, `?` or `#` never needs encoding in a path that came from a request:
`HttpPath` rejects them, and the transports fail a request-target whose path
decodes to one (`HttpRequestTargetDecodeParityTests`, `Http2MalformedPathTests`,
`Http3MalformedPathTests` in Http.Connections). Both helpers are value-object
members, not feature contracts, so decision 20's rule for the core is unchanged.
`Web.HttpsPolicy`, `Web.StaticFiles` and `Web.Rewrite` build their redirects
with them.

## Media types and content negotiation

The core owns the RFC 9110 §8.3 / §12 content-negotiation primitives so that every
consumer that must reason about representations — result writers and negotiation
(#149), static-file serving (#777), request/response compression (#779), and the
RFC 10008 QUERY content rules (#746) — shares one media-type value object and one
negotiation algorithm instead of each re-deriving Accept parsing. This is a
deliberate **fan-out foundation**: the surface is kept conservative because these
types are hard to change once several areas import them.

### `HttpMediaType` — the value object

`HttpMediaType` is a `readonly struct` that parses a `type/subtype` pair with
optional parameters, mirroring the span-based `TryParse`/`Parse` shape of the other
core value objects (`HttpMethod`, `HttpRequestTarget`). It carries four things the
negotiation layer needs:

- **Structured-syntax suffix.** The subtype is stored whole (`vnd.api+json`), and
  `Suffix` exposes the part after the last `+` (`json`) so a writer keyed on "any
  `+json` representation" does not re-split the subtype.
- **Parameters, minus `q`.** Parameters (`charset`, `boundary`, …) are retained as
  `HttpMediaTypeParameter` values; `Charset` is a convenience accessor. The Accept
  `q` weight is **not** a media-type parameter — it belongs to the Accept grammar
  and is stripped by `HttpAcceptParser` before the media type is built, so it never
  leaks into `Parameters`.
- **Wildcards + specificity.** A media range may wildcard the type (`*/*`) or the
  subtype (`text/*`). `Specificity` collapses the RFC 9110 §12.5.1 precedence into a
  single integer (`*/*` < `type/*` < `type/subtype` < each added parameter), which is
  what both the parser's ordering and the selector's "most specific matching range"
  rule compare on.
- **Directional matching.** `Includes(candidate)` treats the instance as a range and
  tests membership: type/subtype match respecting wildcards (case-insensitively), and
  every parameter the range constrains must be present on the candidate with an equal
  value (extra candidate parameters are allowed). Comparison is case-insensitive on
  parameter values too, which is pragmatic (charset is genuinely case-insensitive) and
  matches the behavior downstream consumers expect.

`HttpQuality` is a companion `readonly struct` storing the weight as an integer number
of thousandths (0–1000). Fixed-point storage makes equality and ordering exact — there
is no floating-point drift when comparing `q=0.7` against `q=0.700` — and keeps the
RFC 9110 §12.4.2 grammar (at most three fractional digits, range 0–1) enforceable in
`TryParse` without rounding heuristics.

### Small parameter storage and rendering

The parameter parser keeps its first valid parameter in a local value. A single
parameter allocates only its final one-element array; a second valid parameter
promotes storage to the existing temporary list, seeded with the first value.
Malformed segments do not force list creation. All valid occurrences, including
repeated names, retain their original order and values. The public parameter list
shape, lookup behavior and specificity score are unchanged.

Rendering a nonempty type without parameters concatenates type, slash and subtype
directly into its result string. Parameterized types retain the existing builder
and quoted-string escaping; default values still render as empty text. No cached
rendering, extra struct field, retained parser state or public member is added.

### Equality with repeated parameter names (#1687)

Owner decision (2026-10-21): equality ignores ordering between distinct parameter
names, but preserves the sequence of values within each repeated name. Name and
value comparisons retain their existing case-insensitive behavior. Thus
`x=a; y=c; x=b` equals `y=c; x=a; x=b`, while `x=b; x=a; y=c` differs. This keeps
identity consistent with the existing first-occurrence parameter lookup and
retains every parsed occurrence. Hashing remains unchanged; equal values still
share a hash, and unrelated parameter sets may collide.

The previous first-match-only equality could reject identical repeated-name
values and produce asymmetric results. Matching now consumes each name's next
unmatched occurrence. Equal parameter sequences return directly. Otherwise a
bitmap uses at most 512 stack bytes through 4,096 parameters, and a heap bitmap
above that bound. The larger-input path retains the same matching algorithm;
it does not trade extra scans for reduced allocation. Worst-case time stays
O(n²), as in the previous unordered-name search, while identical sequences
compare in O(n). A copied value sharing its parameter array returns immediately;
one or two parameters use direct value comparisons. The bitmap matcher is a
separate private method, keeping stack allocation out of these small paths.

**Behavior correction:** repeated-name values now obey reflexivity, symmetry
and transitivity under the owner-approved policy. Public signatures, parameter
storage, parsing tolerance, lookup and the existing unique-name semantics are
unchanged. Tests cover dictionary/hash-set use and both bitmap word and stack
boundaries; NativeAOT requires no reflection or runtime-generated code.

### Constructor and parser agreement (#1477)

`HttpMediaTypeParameter`, `HttpForwardedParameter`, `HttpCacheControlExtension`,
and `HttpQualityValue` reject non-token names or preference values in their public
constructors with `ArgumentException` and a resource-backed message. They reuse
`HttpFieldName.IsValid` for RFC 9110 §5.6.2's token grammar, the same grammar their
parsers apply through the shared field-syntax implementation. Wildcards and every
other legal token character retain their spelling; optional parameter values keep
their existing quoted-string semantics. Existing null/empty argument guards remain.
No public member or value type is added (decision V3).

**Breaking behavior from 10.0.0-preview.1:** these constructors previously retained
non-empty invalid names and tokens even though their parsers discarded or rejected
them. They now refuse those inputs during construction. Parser behavior and valid
inputs are unchanged.

### Why static parsers/selectors, not interfaces

`HttpAcceptParser` and `HttpContentNegotiation` are `static` helper classes, following
`HttpFieldRules`/`HttpFieldNormalization` rather than the interface-first pattern used
for services. They are pure, stateless functions over value types with exactly one
correct implementation — an interface seam would add indirection and an AOT-hostile
virtual dispatch for no substitutability benefit. The interface-first rule targets
injectable behavior; these are value transformations.

### Parsing is tolerant; selection is authoritative

`HttpAcceptParser` splits the four Accept-family headers **quote-aware** (a `,` or `;`
inside a quoted parameter value does not split an entry) and **skips** any malformed
comma-separated segment — a bad token, a missing `type/subtype`, or an unparseable `q`
— rather than throwing, so one broken entry never discards the whole header. The
returned lists are ordered by client preference: descending quality, and for equal
quality the more specific candidate first (specificity breaks q ties).

Media lists with at most eight valid entries and token lists with at most sixteen
use stable insertion sorting on the result array, avoiding LINQ ordering objects
and auxiliary key/index arrays on ordinary short headers. Equal-ranked entries
retain their original order; explicit tokens
still precede wildcards at equal quality. Longer lists retain the stable LINQ sort,
so a client cannot turn an unbounded header into quadratic sorting work. The lower
media bound avoids excessive moves of the larger media-range values. Each bound
applies after malformed entries are skipped. Parsing, result array shape and public
contracts are unchanged; no parsed-header cache or retained request state is added.

The preference-ordered list is a convenience, not the negotiation result. The
authoritative algorithm lives in `HttpContentNegotiation`: for each server
representation the quality is taken from the **most specific matching client range**
(RFC 9110 §12.5.1), the highest-quality representation wins, and ties are broken in
favor of the server's own preference order (the order it lists its options). A missing
Accept header means "accept everything" → the server's first option. Nothing acceptable
(all weights zero or unmatched) returns `false` — the signal a caller turns into
`406 Not Acceptable`; the core does not decide between 406 and a server default.

### The `identity` rule for content-coding selection

`TrySelectEncoding` centralizes the RFC 9110 §12.5.3 `identity` handling that
compression (#779) would otherwise get subtly wrong. `identity` (send the response
uncompressed) is **acceptable by default** and is refused only by an explicit
`identity;q=0` or a `*;q=0` with no overriding identity entry. When a listed coding is
acceptable the selector compresses even at a low weight, choosing `identity` over a
coding only when the client **explicitly** ranks identity strictly higher — which
matches real-world compression behavior while still honoring an explicit
no-compression preference. When no Accept-Encoding header is present the selector
returns `identity` (do not compress for a client that never advertised support).

### `HttpContentTypes` — the extension map and its two lookups

The extension-to-content-type table is a `static FrozenDictionary<string,string>`
built once at startup with case-insensitive keys and no reflection. `FrozenDictionary`
(not a plain `Dictionary` or a reflection-scanned MIME registry) is the AOT-safe choice
for a read-mostly lookup that is hot on the static-file path. The table covers common
web asset types rather than the full IANA registry; consumers that need custom mappings
build their own overlay with `CreateMap`, which clones the defaults and applies
overrides — the default table is immutable and shared.

**Two lookups, never a guess between them (#1186, decision 29).** The table is read
through a file-name lookup (`TryGetFromFileName`, `GetFromFileName`) and an extension
lookup (`TryGetFromExtension`, `GetFromExtension`). Each takes the default table or a
caller-supplied one, and the `Get` forms return `Fallback` (`application/octet-stream`)
where the `Try` forms return `false`.

- **The file-name lookup** reads the **final** extension of the name's final segment
  (after the last `/` or `\`), so `archive.tar.gz` is `.gz` and `assets.v2/site.css` is
  `.css`. Leading dots belong to the name. A name with no extension maps to nothing: one
  with no dot (`html`, `README`), a dotfile (`.json`, `.env`), one of dots only (`.`,
  `..`), and one ending in a dot (`index.html.`). A dotfile with an extension of its own
  resolves by it (`.config.json` is JSON). This is the dotfile rule of Python's
  `os.path.splitext`.
- **The extension lookup** requires the leading dot: an extension is a dot followed by
  at least one character, none of them a dot or a path separator, which is exactly what
  the file-name lookup can extract. `css`, `site.css`, and `.tar.gz` map to nothing.

The single `TryGetContentType(fileNameOrExtension)` it replaces accepted both forms and
could not tell a file named `json` from the bare extension token `json`, so it read every
dotless name as an extension. `Web.StaticFiles` passes file names, so an upload named
`html` under the static root was served as `text/html` — stored XSS from a file name —
and passed the `ServeUnknownContentTypes = false` gate meant to block it. The bare-token
form is gone rather than kept beside the split: a lookup that guesses is the defect. The
source break is accepted during the previews.

`CreateMap` still accepts a key with or without its leading dot. A key is always an
extension, so there is nothing to disambiguate: the key `gltf` maps `.gltf`, and a file
named `gltf` still maps to nothing. After normalizing the optional leading dot,
`CreateMap` applies the same `IsExtension` predicate as extension lookup (#1477).
An empty key, a dot without a suffix, an interior dot (`.tar.gz`) or a path separator
therefore throws a resource-backed `ArgumentException` during map creation. No new
extension type or public member is needed. Empty mapping values retain the existing
skip behavior once their key has passed validation.

**Breaking behavior from 10.0.0-preview.1:** invalid keys previously ignored or
retained by `CreateMap` now throw. In particular `.tar.gz` and `.` could never be
matched even by preview.1's combined lookup. Keys containing path separators could
match that older permissive lookup but cannot match either current lookup; they are
also refused at composition. Valid bare and dotted single extensions are unchanged.

### AOT posture

Every primitive is span-based, allocation-conscious, and free of reflection or runtime
codegen. `FrozenDictionary` is trim/AOT-safe; parameter storage is a plain array (no
`ImmutableArray` dependency). Fully AOT/trim safe.

### Non-goals

- **Field wiring.** These are value objects and pure functions; reading `Accept` off a
  request, writing `Content-Type`/`Content-Encoding`/`Vary` onto a response, and the
  `406`-vs-default policy belong to the result-writer and middleware layers that consume
  them (#149, #777, #779), not to the core.
- **Charset/language sophistication.** `TrySelectByQuality` does exact-token-plus-`*`
  matching suitable for `Accept-Charset` and `Accept-Language`. It does **not** implement
  RFC 4647 language-range prefix matching (`en` matching `en-US`) — that is a routing/
  localization concern layered above this primitive if and when it is needed.
- **A complete MIME registry.** `HttpContentTypes` is a curated common-asset table, not
  the IANA database; breadth is added by consumer overlay, not by growing the core.
## Structured Field Values (RFC 9651)

The `StructuredField*` types are the core, field-agnostic toolkit for parsing and
serializing HTTP Structured Field Values (RFC 9651, which obsoletes RFC 8941 and adds the
Date and Display String bare types). They live in the core protocol library because they
are *protocol value objects* — the shared primitive that field-specific consumers build on,
not a transport concern.

### Why this is the shared primitive, and where it sits in the layering

Several current and planned fields are defined *as* structured fields: Priority
(RFC 9218), Digest / Content-Digest (RFC 9530), the QUERY method's Accept-Query
(RFC 10008), Proxy-Status (RFC 9209), and Signature-Input (RFC 9421). Each of those is a
thin *field-specific consumer* that says "this field is a Dictionary whose `u` key is an
Integer" — it should not re-implement item/list/dictionary tokenization. This toolkit is
the one place that tokenization lives, so the consumers only encode their field's shape.

This keeps the established layering intact:

- **`HttpFieldRules`** classifies field *names* (connection-specific, singleton,
  no-fold, trailer-prohibited). It says nothing about *values*.
- **The structured-fields toolkit** parses and serializes field *values* that use the
  RFC 9651 grammar. It is field-agnostic — it does not know that `Priority` exists.
- **Field-specific consumers** (future `Priority`, `Digest`, `AcceptQuery`, …) compose the
  two: they name their field via `HttpHeaderKey`, read the raw `HttpHeaderValue`, and hand
  it to `StructuredFieldDictionary.Parse` / `StructuredFieldList.Parse` /
  `StructuredFieldItem.Parse`, then interpret the typed result.

It deliberately does **not** live in `Http.Connections`: that is the wire/transport layer,
and DESIGN.md already assigns field-value parsing to consumers above the transport.

### The surface

Eight readonly-struct value objects model the RFC's data model exactly:

- `StructuredFieldBareItem` — the eight-way discriminated bare item (Integer, Decimal,
  String, Token, Byte Sequence, Boolean, Date, Display String), tagged by
  `StructuredFieldType`. Numeric kinds store inline; textual/binary kinds hold one
  reference. Factories (`FromInteger`, `FromToken`, …) validate range and syntax so an
  instance always serializes canonically; typed accessors (`AsInteger`, `AsToken`, …)
  throw `InvalidOperationException` on a type mismatch.
- `StructuredFieldParameters` — the ordered key→bare-item map attached to items, inner
  lists, and members (first-seen order preserved; a repeated key keeps its position and
  takes the last value).
- `StructuredFieldItem` — a bare item plus parameters; also the element type of an inner
  list, and the top-level `item` field type.
- `StructuredFieldInnerList` — a parenthesized sequence of items plus parameters.
- `StructuredFieldMember` — the `item`-or-`inner-list` union that a list holds and a
  dictionary maps to. Inspect `IsInnerList` before reading `Item` / `InnerList`.
- `StructuredFieldList` / `StructuredFieldDictionary` — the two collection-shaped top-level
  field types.

The three top-level types (`StructuredFieldItem`, `StructuredFieldList`,
`StructuredFieldDictionary`) each expose the same static entry points, matching the
existing `HttpRequestTarget` / `HttpHeaderValue` primitive style:

- `Parse(ReadOnlySpan<char>)` / `TryParse(ReadOnlySpan<char>, out …)` /
  `TryParse(ReadOnlySpan<char>, out …, out string? error)`
- `Parse(HttpHeaderValue)` / `TryParse(HttpHeaderValue, out …)` — the multi-line entry.
  A repeated field's lines are combined by comma via `HttpHeaderValue.Value` (RFC 9651
  §4.2), which is exactly the comma-combining the List/Dictionary grammar expects.
- `Serialize()` — the RFC 9651 §4.1 canonical form.

`Parse` throws `HttpException` (`HttpErrorCode.InvalidStructuredField`, via the internal
`HttpInvalidStructuredFieldException`); `TryParse` returns `false` with an optional
diagnostic. Why static `Parse`/`TryParse`/`Serialize` value types rather than an
interface-first `IStructuredField` hierarchy: these are immutable protocol primitives with
no polymorphic behavior to abstract — the same reasoning that makes `HttpHeaderKey` and
`HttpRequestTarget` structs. An interface would add allocation and indirection with no
extensibility payoff, and the surface is intentionally conservative because many consumers
will build on it and it is costly to change later.

### Strict fail-parsing

Parsing follows RFC 9651 §4.2 exactly: a single forward pass with **no lenient recovery**.
Any malformed token, out-of-range Integer/Date (±999,999,999,999,999), over-long Decimal
(>12 integer or >3 fractional digits), non-canonical Byte Sequence base64, or trailing
content fails the *entire* field. This is what lets a consumer treat a successful parse as
a fully validated value.

### Construction uses the serialized range (#1478)

`FromDecimal` checks the result of rounding to three fractional digits with
round-half-to-even, as [RFC 9651 §4.1.5](https://www.rfc-editor.org/rfc/rfc9651.html#section-4.1.5)
requires during serialization. For example, `999999999999.9994` is accepted and
serializes as `999999999999.999`, but `999999999999.9995` is refused because it
rounds to a thirteen-digit integer component. Negative values follow the same
rule. The original decimal remains available through `AsDecimal`; validation
does not normalize stored values. Integer factories already enforce the
inclusive range ±999,999,999,999,999 and retain that behavior.

`FromDisplayString` checks UTF-16 surrogate pairing before retaining the string.
This ensures it consists of the Unicode scalar values allowed by RFC 9651 §3.3.8;
valid surrogate pairs, empty strings, and Unicode scalar boundaries still
serialize and parse without replacement. Validation scans without allocating an
encoded byte array, leaving encoding to serialization.

**Breaking from 10.0.0-preview.1:** decimals that round out of range now throw
`ArgumentOutOfRangeException` at `FromDecimal`, and unpaired surrogates now throw
`ArgumentException` at `FromDisplayString`, rather than allowing an instance
whose later serialization throws `HttpException`. Public signatures are unchanged.

### AOT posture

No reflection, no runtime codegen, no dynamic serialization — a parser built from span
slicing and BCL numeric/base64/UTF-8 primitives. Tokenization is span-based: the parser
scans by index and materializes only the values it returns (the string of a String/Token,
the `byte[]` of a Byte Sequence, the result collections), with a fast path that slices
escape-free strings directly. Builds clean under the trim/AOT analyzers
(`IsAotCompatible=true`).

### Non-goals

- **Field-specific semantics.** This toolkit models the RFC 9651 *syntax*; it does not know
  any concrete field's schema (that `Priority.u` is 0–7, that `Content-Digest` values are
  Byte Sequences). Those rules belong to each field-specific consumer.
- **Retaining non-canonical input.** Parsing yields the RFC data model, not the original
  bytes; `Serialize()` always emits the §4.1 canonical form. A parse→serialize round-trip
  therefore normalizes (e.g. `1.50` → `1.5`, `-0` → `0`) rather than preserving the wire
  spelling.

## Priority (RFC 9218 extensible priorities)

### The value object

`HttpPriority` is the field-specific consumer the Structured Field Values non-goals point at:
it projects the RFC 9218 *Priority Field Value* — the `u`/`i` structured-field dictionary
carried by the `Priority` request header **and** by HTTP/2 / HTTP/3 `PRIORITY_UPDATE` frames —
onto the two things a scheduler consumes: an **urgency** 0–7 (`u`, default 3) and an
**incremental** flag (`i`, default false). It is a `readonly struct` with `TryParse`, `Serialize`,
and value equality, matching the shape of the other core value objects (`HttpMediaType`,
`HttpQuality`).

Parsing goes **through** `StructuredFieldDictionary` rather than around it — there is one
structured-field parser in the stack, and `HttpPriority` only adds the field's semantics on top
of it. The header name is exposed as the typed `HttpHeaderKey.Priority`.

### Tolerant field semantics, strict syntax

The structured-field *syntax* is strict (a malformed dictionary fails `TryParse`, which returns
the default and `false`), but the *field members* are tolerant exactly as RFC 9218 §4 requires: an
absent, out-of-range (not 0–7), or wrong-typed `u` falls back to urgency 3; an absent or
non-boolean `i` falls back to non-incremental; and unrecognized members are ignored. This split
lets a transport treat a well-formed-but-nonsensical `Priority` value as "no signal" (the default)
without raising a protocol error, while still rejecting genuinely malformed structured fields.

### Why a value object here and the scheduler elsewhere

`HttpPriority` is pure parsing/representation and therefore lives in the protocol core (Lane B).
*Acting* on the priority — urgency-ordered, non-incremental-first response scheduling, the
`PRIORITY_UPDATE` frame engine, per-stream priority state — is wire behavior and lives in
`Assimalign.Cohesion.Http.Connections` (Lane A). The value object is the seam between the two: the
transport parses header and frame field values into `HttpPriority` and schedules on its
`Urgency`/`Incremental`.

### AOT posture

No reflection or dynamic serialization; parsing is span-based via the structured-field toolkit and
the ASCII→`char` bridge on the transport side is stack-allocated for the small field values that
occur in practice. Builds clean under the trim/AOT analyzers (`IsAotCompatible=true`).

## Alternative services (RFC 7838 `Alt-Svc`)

### The value object

`HttpAltService` is a `readonly struct` modeling one RFC 7838 §3 *alt-value*: an ALPN
`ProtocolId` bound to an alt-authority (`Host` — optional, `null` meaning "the request's own
host" — plus a required `Port`), with the caching parameters `MaxAgeSeconds` (`ma`) and `Persist`
(`persist=1`). It carries `Format`/`ToString` for the single alt-value, static
`FormatHeader`/`TryParseHeader` for the comma-separated list form and the special case-sensitive
`clear` token, and value equality — the same shape as the other core value objects
(`HttpMediaType`, `HttpPriority`, `HttpEntityTag`). The alt-authority is serialized as a
quoted-string (`h3=":443"`, `h2="alt.example.com:8000"`) so a host that contains a colon (an IPv6
literal) round-trips; the parser splits the authority at its last colon to keep the port.

### Why it lives in the protocol core, and who emits it

The type is pure parsing/representation with no transport dependency, so it sits in Lane B beside
the other field value objects. It is the discovery primitive for HTTP/3 (RFC 9114 §3.1): a server
that speaks h3 over QUIC alongside h1/h2 over TCP advertises the h3 endpoint by emitting an
`Alt-Svc` response header, and a TCP client learns the alternative from it. **Emission is the
transport's job**, not the core's — `Assimalign.Cohesion.Http.Connections` is the only component
that knows whether an h3 multiplexed listener is registered alongside the stream listeners, so it
owns the advertisement policy (opt-in, `ma`, explicit-authority override) and the header injection.
This core type only formats and parses the value; see the Http.Connections `DESIGN.md` for the
advertisement design. `ma`/`persist` are modeled as data for a future client-side alternative
cache; honoring a received `Alt-Svc` is a client concern this library does not implement.

### Host validation (#1476)

The constructor and `Http3` factory validate non-null hosts through `HttpFieldValue`
and additionally refuse SP/HTAB and C1 controls (`U+0080-U+009F`). This host-specific
restriction does not apply to generic field content, which permits all obs-text.
Null and empty hosts retain same-host meaning;
case-insensitive host equality and quoted-string escaping remain unchanged.
`TryParse` checks the same rule before construction and returns false for an unsafe
host. This is a behavioral break from 10.0.0-preview.1: control-bearing or spaced
hosts now fail before formatting or advertising a response. Public signatures stay
unchanged; the rule is a composition check on the shared grammar type.

### Tolerant parsing, strict port

Parsing skips OWS, ignores unrecognized parameters (RFC 7838 §3), and treats an empty alt-authority
host as same-host, but rejects a missing or non-numeric port and an unquoted alt-authority — a
malformed alt-value fails its `TryParse` rather than being silently coerced. `clear` is matched
case-sensitively per the RFC.

### AOT posture

No reflection or dynamic serialization; the format path uses a small `StringBuilder` and the parse
path is span-based. Builds clean under the trim/AOT analyzers (`IsAotCompatible=true`).

## The extended CONNECT seam

### What it is

An HTTP/2 or HTTP/3 *extended CONNECT* (RFC 8441, RFC 9220) is a `CONNECT` request that carries
`:protocol`, asking to run another protocol, most often WebSocket, over its one stream. The core
carries two generic seam members for it and no feature contract:

- **`HttpExchangeInterceptorRequestContext.Protocol`** is the `:protocol` the transport validated
  (RFC 8441 §4, RFC 9220 §3), or `null` on any other request. It is the only signal that tells a
  request-parse hook an extended CONNECT from a classic one; the method alone cannot.
- **`IHttpExchangeControl.CanAcceptTunnel` and `AcceptTunnelAsync`** are the per-stream counterpart of
  `TakeOver`. The accept is one-shot: it answers `200` in a head that does not end the stream (without
  `Content-Length`, `Transfer-Encoding` or connection-specific fields), takes the exchange over, and
  returns the stream as a duplex `Stream`. Reads deliver the client's `DATA`, writes go out as
  `DATA` under flow control, and disposing ends the server's side. The first attempt on an extended
  CONNECT latches, so `CanAcceptTunnel` is `false` once `AcceptTunnelAsync` has been called, whether
  or not that call succeeded. The member's documentation carries the full contract. HTTP/1.1's
  control reports `false`, because its `CONNECT` and upgrades take the whole connection over instead.

`Protocol`'s initializer now refuses a non-null value unless `HttpFieldName.IsValid`
accepts its RFC 9110 token grammar (#1477); spaces, `/`, delimiters and controls
throw a resource-backed `ArgumentException`. Null continues to mean absent.
`ValidateExtendedConnect` applies that rule before the transport constructs a context,
so malformed peer input follows the existing stream-error path. `IsExtendedConnect`
also requires a token. The `Protocol` initializer postdates 10.0.0-preview.1;
the validator and classifier existed then, so refusing a non-token protocol on the
wire or returning false from classification is a breaking behavior change against
that release. No public surface is added.

The application-facing feature, `IHttpExtendedConnectFeature` (`context.ExtendedConnect`), ships in
`Assimalign.Cohesion.Http.ExtendedConnect`. Its interceptor installs the feature from `Protocol` and
binds it to the exchange control, the way `Http.ProtocolUpgrade` wraps `TakeOver`. The transport's
DESIGN carries the wire behavior, and `docs/libraries/Http/DECISIONS.md` (ADR 1) records why the
tunnel exists.

### Why seam members, not a feature contract

Only the transport can perform the accept: it writes a HEADERS block without `END_STREAM` through the
connection's shared HPACK or QPACK state and frames `DATA` under the stream's flow-control windows.
#1316 therefore put the feature contract in the core, so that the transport could install its own
implementation without referencing a feature package. That contradicted the rule in "Why the seam is
core and the features are not" below, and owner decision 20 (2026-10-09) reversed it in #1368: the
accept became a mechanism on `IHttpExchangeControl`, the generic control that exists so that a new
wire mechanism needs no per-capability contract, and the feature returned to `Http.ExtendedConnect`,
its preview.1 home. The TLS session feature that sat beside it moved to `Assimalign.Cohesion.Http.Tls`
in #1367, so the core now holds no transport-produced feature contract.

Two consequences follow:

- **The feature depends on a registration.** It exists only on a listener that registers
  `new HttpExtendedConnectInterceptor()`; the Web host does by default. The HTTP/2 and HTTP/3
  transports advertise extended CONNECT regardless, so a listener without the interceptor surfaces a
  client's extended CONNECT as an ordinary `CONNECT`.
- **An extended CONNECT pays for the response phase.** The interceptor reaches the control through
  `AddResponseInterceptor`, so the transport builds a response sink and an exchange control for each
  extended CONNECT, once per WebSocket handshake. Every other exchange keeps the fast path.

`IHttpExchangeControl` shipped in preview.1, and the two members were added as plain interface
members, not default implementations: a throwing default on a public seam would hide an unsupported
mechanism behind a runtime failure. The only shipped implementers are the transport's three
controls. For an implementer outside this repository the addition is a source break: a class
written against preview.1's interface no longer compiles until it implements `CanAcceptTunnel` and
`AcceptTunnelAsync` (Http.ExtendedConnect DESIGN, "Behavior change from 10.0.0-preview.1", which also
records that the feature now needs its interceptor registered).

### What it does not do

It carries octets, not a protocol: WebSocket framing comes from the BCL over the accepted stream,
and the handshake from `Http.WebSockets`. A classic `CONNECT` (no `:protocol`) has no `Protocol`, and
nothing here dials the request's authority. `AcceptTunnelAsync` is the stream tunnel a classic
`CONNECT` over HTTP/2 or HTTP/3 (RFC 9113 §8.5) would need, so adding that later is a package change,
not a core one.

## The client-fault report

### What it is

`IHttpExchangeControl.ClientFaultStatusCode` reports the `4xx` status the transport answers an
exchange with because the client's request was at fault, or `null`. A transport that dispatches a
request at its head learns some faults only while the application reads the body: the body breaks the
message framing (a malformed chunk size, a malformed trailer section) or a configured limit (its size,
its data rate, the bounds on a trailer section). The read throws, as any stream read does, and the
transport answers the exchange itself, replacing a response that has not started and closing the
connection (`Http.Connections` DESIGN, "Reporting the client fault"). The member tells the code that
observes the exception that it was the client's fault, without inspecting the exception.

HTTP/2 and HTTP/3 report it too (#1378). Those versions frame the request themselves, so a body that
breaks the framing — content that contradicts its `content-length`, or a malformed trailer section —
makes the request malformed, and the transport resets the stream instead of answering it (RFC 9113
§8.1.1, RFC 9114 §4.1.2). No status reaches the wire, and the member reports `400`, the status
HTTP/1.1 answers a malformed body with, so a host classifies the exchange the same on every version.
A body over a limit (`413`, `408`, and on HTTP/3 `431` for its trailer section) is answered with its
status, as on HTTP/1.1. The reset also fires the exchange's cancellation, so a read on these versions
reports the fault's `IOException` rather than the cancellation (`Http.Connections` DESIGN, "Client
faults on HTTP/2 and HTTP/3").

A connection lost before the dispatched body completes instead cancels the exchange on every
protocol (#1430, #1439; owner decision 45). `RequestCancelled` fires, the read throws
`OperationCanceledException` carrying that exchange token, and `ClientFaultStatusCode` remains
`null`. This includes HTTP/1.1 EOF before its declared body ends, replacing #1340's incomplete-body
`400`. The read's exception and token change from 10.0.0-preview.1 under decision 15; malformed
framing bytes and configured limits retain their client-fault status.

### Why a probe on the control, not a typed exception or a feature contract

Owner decision 28 (2026-10-09) chose the seam for #1340, under decision 20's rule that the core holds
base contracts and generic seams only:

- **The body stays a plain `Stream`.** Client-fault statuses still accompany `InvalidDataException`
  and `IOException`. A core exception type carrying the status would
  be a concern-specific contract in the core, and every wrapper stream (decompression, capture, a form
  parser) would have to preserve it.
- **The control is the transport's per-exchange surface.** It already reports exchange state through
  report-don't-throw probes (`HasResponseStarted`, `CanTakeOver`, `CanAcceptTunnel`); a client fault is
  one more fact of that kind. A feature package wraps it into a typed feature from the control its
  response interceptor captures, as `Http.ProtocolUpgrade` wraps `TakeOver`. The Web host does
  (`IWebClientFaultFeature`, `Web.Server`).

### Why a default member

Unlike `CanAcceptTunnel` and `AcceptTunnelAsync`, the member has a default implementation that returns
`null`, the precedent of the trailer collections ("Interface evolution via a default member", above).
`null` means "no client fault reported", which is exactly what an implementation that predates the
member, or a protocol version whose transport does not report faults yet, can honestly say. Nothing is
hidden behind a runtime failure, so adding it is not a source break. The server transport overrides it
on every version: HTTP/1.1 since #1340, HTTP/2 and HTTP/3 since #1378.

### A response abandoned by its client (#1432)

`IHttpExchangeControl.ResponseAbortedByClient` reports the response-side outcome separately from
`ClientFaultStatusCode`: the transport ended the response because its peer stopped accepting it,
whether by a connection or stream reset, HTTP/3 `STOP_SENDING`, or the minimum response data rate.
It starts `false`, latches `true` for the rest of the exchange, and implies no HTTP status. The
transport publishes the reason before exposing the response failure; a locally initiated slow-read
abort publishes it before firing cancellation too. The exchange's `RequestCancelled` fires, and
response failures normalized by the transport carry that token. Driver stream-closure notification
can precede the write's observation of a peer reset; the latch is readable when the write fails.

This is another generic fact on the exchange control, following decision 20 and the request-side
report. Its default implementation returns `false`, so an existing implementation need not add a
member. #1432 explicitly sanctions this addition to the public interface; it is recorded for the
owner's stage review. An application exception, application cancellation, local reset, or a rejected
request body alone does not set the response report. A consumer must read the latch, rather than infer
it from `OperationCanceledException`, `IOException`, or a cancelled request token.

The Web host projects the value through `IWebResponseClientFaultFeature` in `Web.Server`; its existing
response-starting feature implements that second interface over the same control. This covers a
bodiless streamed `GET` without adding a feature object or another response interceptor. The core and
transport reference no Web package, and the Web root gains no contract. `Web.ErrorHandling` reads the
projection before classifying the caught exception, so even a middleware wrapper that changes the
exception type leaves the exchange cancelled, with no `OnException` or Error log. #1401 can consume
the same fact for its event source.

**Compatibility with 10.0.0-preview.1.** The default member is additive. Outcome classification changes
under decision 15: peer-abandoned responses and a slow HTTP/1.1 streamed response no longer reach the
application fault observer as faults. The cross-protocol minimum-rate enforcement was added by #1384;
the response latch adds no new rate policy or wire reset code.

### The body signal: `HttpExchangeInterceptorRequestContext.CanHaveBody` (#1378)

The control exists only in an exchange's response phase, which costs a response sink and the control
itself, so a host that publishes the report joins the response phase only of an exchange whose body
can fault. On HTTP/1.1 the head shows that: a `Transfer-Encoding`, or a `Content-Length` other than
zero. An HTTP/2 or HTTP/3 request need not declare its body at all: content follows a HEADERS frame
that did not end the stream, or a request stream that has not ended. Only the transport sees that, so
the request context carries it as a generic fact, as it carries `Protocol` for an extended CONNECT:

- **HTTP/1.1** — the framing declares a body: a `Transfer-Encoding`, or a `Content-Length` other than
  zero. The transport decides the framing before the head hooks run, so they see it.
- **HTTP/2** — the HEADERS frame did not carry `END_STREAM`, whatever `content-length` it declares:
  DATA or a trailer section may still follow, and either can make the request malformed.
- **HTTP/3** — the request stream had not visibly ended with its HEADERS frame, or a positive declared
  content length still requires validation. The transport looks
  for a FIN already buffered behind the frame, without reading or waiting. The QUIC driver publishes
  a clean transport end through Connections' `IMultiplexedConnectionStream.IsInputCompleted` root member (#1427, #1453).
  The transport samples completion before probing the pipe, so an asynchronous producer publishing
  its final DATA between the two cannot hide those bytes. It combines completion with an empty pipe buffer, so a head followed directly by FIN reports
  `false` even before the stream-backed pipe reads zero bytes, unless a positive content length
  requires the body read to report missing content. Buffered DATA, open streams, and
  drivers without observed completion remain conservative. The in-memory pipe reports FIN directly.
- **CONNECT** never has one: the octets after its head are tunnel traffic, not content.

The alternative #1378 weighed — a host that joins every HTTP/2 and HTTP/3 exchange — gives up the fast
path for every one of them, a `GET` included, to learn what the transport already knows. The property
is optional and defaults to `true`: a context built outside a transport, a test fake, can have a body
until it says it cannot, which errs toward taking the response phase rather than toward missing a
fault.

## The exchange interceptor seam

### One seam, one interface, one registration

`IHttpExchangeInterceptor` is the server transport's **single** extension seam
for participating in an exchange's lifecycle: one interface whose hooks span the
request phase (`AfterRequestHead` → `BeforeRequestBody` → `AfterRequestBody`)
and the response phase (`BeforeResponse` → `BeforeResponseHeadAsync` →
`AfterResponseAsync`), registered once on the transport's single
`HttpConnectionListenerOptions.Interceptors` list. A feature is one logical
unit with one registration — the earlier split into separate request/response
interceptor interfaces forced a package like `Http.ProtocolUpgrade` (one
stateless class participating in both phases) into two factories and two
registrations, a distinction users had to learn that encoded no real layer
boundary.

Three contract mechanics carry the design:

- **The guided abstract base is the implementation path.**
  `HttpExchangeInterceptor` implements the interface with virtual no-op
  members, so an implementation derives from it and overrides only the hooks it
  participates in. The base is the seam's compatibility surface: future hooks
  are added there as virtual no-ops (with matching interface members), so
  implementations built on it keep compiling. The interface itself carries
  plain members (no default implementations) — it is the contract the transport
  consumes; implementing it directly is permitted but opts out of the
  compatibility guarantee. This is the repo's recorded "interface-first with a
  guided abstract base" pattern.
- **`Scopes` declares interest.** `HttpInterceptorScopes` (Request / Response /
  All, default All on the base) tells the transport which phases to invoke the
  interceptor for. The transport snapshots the single list once and partitions
  it by scope, which is what keeps the zero-cost fast paths scope-exact: a
  request-only interceptor (e.g. `Http.RequestLimits`, default-installed by
  Web.Hosting) is never the reason a response sink and exchange control are
  constructed.
- **A request hook can claim one exchange's response phase.** A response-scoped
  interceptor costs every exchange its response sink and exchange control. An
  interceptor that needs them for a few exchanges only declares `Request` and,
  from a request-parse hook, adds itself (or any interceptor) to that exchange
  alone: `HttpExchangeInterceptorRequestContext.AddResponseInterceptor`. The
  transport then runs the response phase for that exchange with the listener's
  response interceptors first and the added ones after, each at most once, and
  every other exchange keeps the fast path. `Http.ProtocolUpgrade`, which
  Web.Hosting installs by default and which needs the exchange control only for
  an HTTP/1.1 upgrade or `CONNECT`, is the case it exists for.
  The first added interceptor is held in one singleton array (#1389). With no
  listener response interceptors, the transport retains that same array; a
  second distinct addition promotes the parse-side storage to a list. Equality
  deduplication and listener-first order remain unchanged. This changes neither
  public contracts nor preview.1 behavior: per-exchange response joining was
  introduced after preview.1.
- **The sync/async split encodes pump safety.** The four parse-path hooks are
  `void` and must be CPU-only — on HTTP/2 they run on the connection's single
  frame pump, where a stalled hook stalls every multiplexed stream; the two
  send-path hooks are `ValueTask`-returning because awaiting is safe there.
  The asymmetric signatures are the constraint, stated in the type system.

### Where things live — the delineation rule

The seam sits inside a deliberate layering model, stated once here because every
"where does this feature go?" question resolves against it:

> **Mechanisms live at the lowest level that can observe what they need;
> decisions live at the application level. Where a thing registers tells you
> what it is.**

| Level | Owns | Extension surface |
|---|---|---|
| Connections | bytes, pipes, TLS | connection layers (`UseTls`) |
| Http.Connections | wire framing, protocol conformance, limits, flow control | this interceptor seam (+ the control's wire mechanisms, and connection facts as facets on `ConnectionInfo`) |
| Http.* feature packages | one capability each; the bridge from transport tap to app-facing `IHttpFeature` | implement `IHttpExchangeInterceptor`; install features |
| Web (application) | the pipeline and **all decisions** — cancel/abort, error responses, policies | middleware + `IHttpContext` |

Concretely: aborting an exchange is an application decision, so it has no seam
member — it is `IHttpContext.Cancel`/`CancelAsync`, which the transport honors
at its lifecycle checkpoints with version-appropriate wire behavior. A takeover
is a transport mechanism (`IHttpExchangeControl.TakeOver`) that a feature
package wraps (`context.Upgrade`) so the *application* decides when to exercise
it. Interceptors are wiring, not deciders: a parse-path hook that must refuse a
request throws the typed `HttpRequestRejectedException`; anything else it
cannot express is, by design, an application concern.

### The request phase

The request-phase hooks let feature packages participate while a request is
being **parsed** — before it is dispatched — without the server transport
referencing any feature package. In lifecycle order:

- `AfterRequestHead(context)` runs after the head is parsed and before the body
  is surfaced: attach typed features, adjust the body-size knob, or throw the
  typed rejection.
- `BeforeRequestBody(context)` runs after every head hook, immediately before
  the transport surfaces the body: observe, attach, or reject. The body-size
  knob freezes at the first body read on HTTP/1.1 and HTTP/3, so it is still
  adjustable here; HTTP/2 freezes it before this hook. Skipped for CONNECT
  tunnels.
- `Stream AfterRequestBody(context, body)` runs after the body stream is
  materialized: return the stream unchanged or a wrapper (read-only decorators,
  digest hashing, decompression). Wrappers own what they wrap.

Defaults live on the `HttpExchangeInterceptor` base (virtual no-ops), so
implementers override only the hooks they need; future hook points (a trailer
hook is the known candidate) are added to the base the same way without
breaking anyone built on it.

### Why the seam is core and the features are not

This is the same taxonomy as `IHttpFeature` vs. the feature packages: **seams
live in core, features live in packages**. The interceptor contract is generic
infrastructure every parse-time feature shares (`Http.RequestLimits` today;
digest fields and request decompression are the designed next consumers), so it
sits here; the concrete `IHttpMaxRequestBodySizeFeature` was deliberately moved
*out* of this core into `Assimalign.Cohesion.Http.RequestLimits`. Registration
is transport-owned (`HttpConnectionListenerOptions.Interceptors` in
`Http.Connections`) because *when* hooks run is a transport decision; *what*
they can do is defined here.

Unlike an `Items`-key bridge (one-way, post-parse, no shared symbol — what
extended CONNECT used before its tunnel), this seam is a compile-time contract —
justified specifically by mutation the transport must enforce mid-parse,
pre-dispatch feature attachment, and stream replacement, none of which a
loosely-typed key can express. A capability that only needs one-way post-parse
publication can still use an `Items` key.

A transport never puts a feature contract in this core. It publishes what it
knows about a connection as a *facet* on the exchange's connection info: an
extra interface the `HttpConnectionInfo` it hands out also implements, found
with a type test on that HTTP snapshot (the TLS handshake contract is the `Connections.Tls` package's
`ITlsConnectionInfo`, which `Assimalign.Cohesion.Http.Tls` turns into
`context.TlsConnection`). The transport obtains these TLS facts through the underlying
connection's `Tls` feature; connection decorators forward `InnerFeatures` (#1452).
A wire mechanism only the transport can perform is
offered through `IHttpExchangeControl`, which a feature package wraps
(`context.Upgrade` over `TakeOver`, `context.ExtendedConnect` over
`AcceptTunnelAsync`). A request fact a hook needs that the parsed head cannot
show is a member of the request context (`Protocol`, the validated `:protocol`
of an extended CONNECT; `CanHaveBody`, whether content may follow the head). Either way the feature package owns the
application-facing contract, and the transport references no feature package.
The rule has no exceptions left: the last two transport-produced contracts moved
out in #1367 (TLS) and #1368 (extended CONNECT).

### Contract details that are load-bearing

- **`Headers` is a read-only view** (`HttpHeaderCollection.AsReadOnly()`, a
  shared-store view with fail-loud mutation). The transport derives framing,
  keep-alive, and host resolution from the same collection after hooks run;
  a mutable view would be a self-inflicted request-smuggling primitive.
- **The context is the body-size cell.** `MaxRequestBodySize` (validated,
  `null` = unbounded) is the value the transport enforces;
  `FreezeMaxRequestBodySize()` / `IsMaxRequestBodySizeReadOnly` are the
  transport-owned freeze. Write-through features project this knob rather than
  copying it, so when the streaming-body rework moves the freeze from
  buffered-materialization to first-byte-read, no feature contract changes.
  The transport keeps the context alive until the body is consumed — the
  documented lifetime is "until the request body is consumed or the exchange
  completes", not "until dispatch".
- **The context is also the request-body rate cell (#1383).** `MinRequestBodyDataRate` (an
  `HttpMinDataRate`, `null` = no rate) is seeded by every transport from its listener limits and
  frozen at the first read of the request body on every protocol
  (`FreezeMinRequestBodyDataRate()` / `IsMinRequestBodyDataRateReadOnly`), so a hook, middleware or
  endpoint can lower, raise or disable it for one request until then. HTTP/2 freezes the body-size
  knob at dispatch but this one only at its reader's first read, so the two freeze independently.
  `HttpMinDataRate` is a core value object for this reason: the context, the transport's listener
  limits and the typed feature in `Http.RequestLimits` all name it, and core can name nothing in
  `Http.Connections`. Moving it from there was a source and binary break (the transport's DESIGN,
  "Per-request data rates (#1383)", records it).
- **And the response rate cell (#1384).** `MinResponseDataRate` is the slow-read defence's knob: seeded
  the same way, frozen at the response's first write (`FreezeMinResponseDataRate()` /
  `IsMinResponseDataRateReadOnly`), independently of the request-body knobs. The context therefore
  lives as long as the exchange that ran request hooks, not only until its body is consumed: the
  transport hands it to the exchange so the response can read the knob when it starts.
- **Interceptor instances are shared across all connections/requests** and must
  be stateless; per-request state goes in `Features`. Hooks are CPU-only.
- **Rejection is typed.** `HttpRequestRejectedException` carries a 4xx/5xx
  status the transport answers before closing. It exists because an untyped
  `IOException`/`InvalidDataException` thrown from a hook is indistinguishable
  from a wire failure and would be silently swallowed by the transport's
  failure classifier.
- **Evolution rules:** v1 context members are `required` (init-only, except the
  deliberately-mutable body-size knob); all future members must be optional
  with defaults so existing construction sites (including test fakes — the
  context is deliberately constructible in tests) keep compiling. `Protocol`,
  `MinRequestBodyDataRate` and `MinResponseDataRate` are such members: a context built without them
  reads `null`.

### AOT posture

Interface dispatch plus the existing dictionary-backed feature lookup — no
reflection, no codegen.

## HTTP caching and validators (RFC 9111 / RFC 9110)

The core owns the typed primitives for the caching and validator fields:
`Cache-Control` directive parsing (RFC 9111 §5.2), the freshness arithmetic
(§4.2), the `ETag` value type and its strong/weak comparison (RFC 9110 §8.8.3),
HTTP-date parsing (§5.6.7), and conditional-request evaluation (§13). These are
the typed *field-value consumers* the `HttpFieldRules` "per-field parsers"
non-goal delegates to — the same relationship `HttpMediaType` and the
structured-fields toolkit already have to the core. They are **not** a cache:
there is no store, no revalidation transport, and no policy.

### Why the core, not a layered `Http.Caching` package

Two forces put these in the protocol core rather than in a sibling package
beside `Http.Sessions`/`Http.Forms`:

- **They parse their own values.** Like `HttpMethod`, `HttpStatusCode`, and
  `HttpMediaType`, an entity-tag or a `Cache-Control` field is a self-contained
  protocol value object. It does not extend `HttpFieldRules` (which stays
  name-classification only) or touch the header collections, so it does not
  cross the application-layer boundary the `HttpProtocolCoreBoundaryTests`
  guard — a client, proxy, or edge cache wants exactly these types without
  dragging in session/form semantics.
- **The validator types are shared, not duplicated.** The range-request and
  precondition primitives (RFC 9110 §13.2.2 / §14) land in this same core and
  need the identical `ETag`, `If-Match`/`If-None-Match`, and conditional-request
  machinery. A layered caching package would force a dependency inversion (core
  range code depending on a caching package) or a second copy of the entity-tag
  grammar. Keeping the shared validator surface in the core lets both consumers
  reference one implementation. `HttpEntityTag`, `HttpEntityTagCondition`, and
  the header preconditions live here; the range-specific `If-Range` (§13.2.2
  step 5) and range selection are layered above, reusing these types.

### The surface

- **`HttpEntityTag`** — a `readonly struct` holding the opaque tag content
  (without the surrounding quotes) and a weakness flag. It exposes the two
  RFC 9110 §8.8.3.2 comparison functions as distinct methods —
  `StrongEquals` (both tags strong and octet-equal) and `WeakEquals` (octet-equal
  regardless of weakness) — because the two are not interchangeable: caching and
  `If-None-Match` use weak comparison, while `If-Match`/`If-Range` use strong.
  `Equals`/`==` are stricter still (structural: content *and* weakness), so the
  type is a sound dictionary key; the comparison methods, not the operators,
  carry the HTTP semantics.
- **`HttpEntityTagCondition`** — the parsed `If-Match`/`If-None-Match` value:
  either the `*` wildcard or a comma-separated tag list. `MatchesStrong` /
  `MatchesWeak` fold the wildcard (matches when a representation exists) and the
  list (any member matches under the chosen comparison) into one call the
  evaluator and the range primitives share.
- **`HttpCacheControl`** — one `readonly struct` for both request and response
  directives (the field is bidirectional). Recognized directives are typed
  (`bool` flags packed into an internal `[Flags]` enum, delta-seconds as
  `TimeSpan`, the `no-cache`/`private` field-name arguments as string lists);
  unrecognized directives are preserved as `Extensions` (§5.2.3) so a
  parse→serialize round-trip is lossless. `max-stale` distinguishes
  present-without-value (accept any staleness) via `HasMaxStale` from a bounded
  value. Over-large delta-seconds clamp to ~68 years (2³¹−1 s) per §1.2.2.
- **`HttpDate`** — parses all three §5.6.7 forms (IMF-fixdate, RFC 850, asctime)
  via `DateTimeOffset.TryParseExact` with invariant culture, and formats the
  preferred IMF-fixdate. There is deliberately no throwing `Parse`: a malformed
  date is *ignored* by conditional-request rules (§13.1.3), so the `TryParse`
  shape is the correct one and the consumer maps failure to "field absent".
- **`HttpFreshness`** — pure §4.2 arithmetic: freshness-lifetime selection
  (§4.2.1), the current-age algorithm (§4.2.3), and the `IsFresh` comparison.
  Every timestamp is a parameter — no ambient clock is read — so the helpers are
  deterministic and unit-testable, and the *policy* (heuristic freshness §4.2.2,
  storage, revalidation) stays with the consuming cache.
- **`HttpConditionalRequest`** + **`HttpConditionalRequestContext`** +
  **`HttpPreconditionOutcome`** — the §13.2.2 evaluator over already-parsed
  inputs. It implements the four header preconditions in order (`If-Match`,
  then `If-Unmodified-Since` only when `If-Match` is absent; `If-None-Match`,
  then `If-Modified-Since` only when `If-None-Match` is absent and the method is
  a read). This encodes the two rules the feature calls out: `If-None-Match`
  takes precedence over `If-Modified-Since`, and a failed read precondition is
  `304` for the read methods but `412` otherwise. The read methods are GET and
  HEAD plus QUERY: RFC 10008 §2.6 requires a conditional QUERY to be evaluated
  exactly as the equivalent conditional GET (same selected representation, `304`
  where a GET would produce one), so the method classification lives here in the
  evaluator rather than being re-derived by each consumer. Resource existence
  (for the `*` wildcard) is inferred from a supplied validator, with an explicit
  `HasCurrentRepresentation` escape hatch for the rare validator-less resource.

### Why value objects and static helpers, not interfaces

`HttpFreshness` and `HttpConditionalRequest` are `static` (like `HttpFieldRules`,
`HttpFieldNormalization`, and `HttpContentNegotiation`), and the rest are value
objects with `TryParse`/`Parse`/`ToString` (like `HttpMediaType` and the
structured-field types). These are pure, stateless transforms over value types
with exactly one correct implementation; an interface seam would add allocation
and virtual dispatch with no substitutability payoff. The interface-first rule
targets injectable behavior — these are protocol value transformations.

### Parsing posture

`TryParse` never throws on malformed wire input and returns `false`; the paired
`Parse` throws a typed `HttpException` (`HttpErrorCode.InvalidCacheControl` /
`InvalidEntityTag`). `Cache-Control` parsing is a single span-based pass that
splits on unquoted commas, skips empty list elements (RFC 9110 §5.6.1.2), fails
on a non-token directive name or a malformed delta-seconds argument, and
tolerates a quoted delta-seconds some senders emit. The `no-cache`/`private`
field-list argument (uncommon) is the one place a materialized string split is
used rather than the span path; the entity-tag grammar validates `etagc`
(§8.8.3) character-by-character.

### Reading the fields is the consumer's job

As with the media-type primitives, the core does **not** read `Cache-Control`,
`ETag`, or the conditional fields off an `IHttpRequest`/`IHttpResponse`. A
consumer looks the field up by `HttpHeaderKey`, hands the raw value to the
relevant `TryParse`, and populates `HttpConditionalRequestContext`. Field wiring,
the `304`-vs-`412` response shaping, and the caching decision belong to the
response-caching middleware and the range/precondition layer that build on these
primitives.

### AOT posture

Span-based parsing, no reflection, no runtime codegen. `HttpDate` uses
`DateTimeOffset.TryParseExact` with `CultureInfo.InvariantCulture` (the invariant
month/day names match HTTP's fixed English tokens) — a data-driven parse with no
dynamic member access. Builds clean under the trim/AOT analyzers
(`IsAotCompatible=true`).

### Non-goals

- **A cache.** No response storage, cache-key derivation, revalidation transport,
  or heuristic-freshness *decision*. `HttpFreshness` supplies the arithmetic; the
  policy is the consumer's (a future server-side output cache, #795).
- **Field wiring and response shaping.** Reading the request/response fields and
  emitting `304`/`412`/`Vary` is the middleware's concern, not the core's.
- **Range requests.** Byte-range parsing, `206`/`416` selection, and the
  `If-Range` precondition are the range-request primitives' responsibility; they
  reuse `HttpEntityTag`, `HttpEntityTagCondition`, and the comparison helpers here
  rather than re-deriving them.
- **Cookie `Max-Age`.** That is RFC 6265, a different grammar owned by the cookie
  model; the delta-seconds handling here is `Cache-Control`-specific.

### The response phase

The response-phase hooks (+ `HttpExchangeInterceptorResponseContext`) run along an
exchange's response lifecycle. They exist so **response-side capabilities stay
out of both the protocol core and the transport**: incremental response
streaming (and Server-Sent Events on top of it), interim (`1xx`) responses, and
protocol upgrade / `CONNECT` takeover are the consumers, and neither the core
nor the transport carries any streaming/SSE/interim/upgrade type. In lifecycle
order:

- `BeforeResponse(context)` — exchange setup, before the handler runs: attach
  typed features, wrap the raw sink, capture the exchange control. Runs inline
  on the parse/dispatch path (on HTTP/2 the connection's frame pump), so it must
  be CPU-only.
- `ValueTask BeforeResponseHeadAsync(context, ct)` — fires exactly once,
  immediately before the final response head is committed (buffered send or
  streaming first-commit, whichever happens first). The last point to mutate
  status/headers or emit an interim response through the control; the transport
  re-reads the exchange's state after the hooks run, so a concurrent
  application cancel or a takeover is honored instead of writing the head. Runs
  on the send path, so awaiting is safe.
- `ValueTask AfterResponseAsync(context, ct)` — fires exactly once, after the
  final response is fully written (never for an aborted or taken-over
  exchange): access logging, metrics, digests.

Defaults live on the `HttpExchangeInterceptor` base (as on the request phase),
and the two send-path hooks are async by design — they are this seam's realized
"async escape hatch".

### Why generic, and how a feature plugs in

The request side already established the pattern: `Http.RequestLimits` participates
in request parsing via an `IHttpExchangeInterceptor` (registered on the listener
options), and the transport enforces it without ever referencing that package. The
response side mirrors it exactly, with **two transport-backed objects** on the
context instead of per-capability members:

- The transport exposes its per-protocol **raw response body sink** as a plain
  `System.IO.Stream` on `HttpExchangeInterceptorResponseContext.ResponseBody`. That sink
  frames each write (HTTP/1.1 chunked, HTTP/2 / HTTP/3 `DATA` frames with
  flow-control backpressure), commits the head on the first write/flush, and is
  finalized by the transport when the exchange completes.
- The transport exposes its per-exchange **exchange control** as an
  `IHttpExchangeControl` on `HttpExchangeInterceptorResponseContext.Control` — the
  single generic surface for the transport-owned wire mechanisms outside the
  normal response path: interim (`1xx`) writes (`CanWriteInterimResponse` /
  `WriteInterimResponseAsync`), the raw-connection takeover (`CanTakeOver` /
  `TakeOver()`), the extended CONNECT stream tunnel (`CanAcceptTunnel` /
  `AcceptTunnelAsync`), and the client-fault reports (`ClientFaultStatusCode` and
  `ResponseAbortedByClient`, "The client-fault report" above). One control deliberately replaces the former per-capability
  contracts (`IHttpConnectionTakeover`, `IHttpInterimResponseWriter`, and the
  core `IHttpExtendedConnectFeature` that #1368 removed): a new
  wire mechanism composes from the hooks plus this control instead of adding a
  new core abstraction and new transport plumbing. The control carries
  mechanisms, not decisions — aborting is `IHttpContext.Cancel`, on the
  application surface.
- A feature package ships an `IHttpExchangeInterceptor` that wraps the sink or
  the control in a typed feature and installs it on `context.Features`:
  `Http.Streaming` wraps the sink in `IHttpResponseStreamingFeature`;
  `Http.InterimResponses` wraps the control's interim writes in
  `IHttpInterimResponseFeature`; `Http.ProtocolUpgrade` wraps the control's
  takeover in `IHttpProtocolUpgradeFeature`; `Http.ExtendedConnect` wraps the
  control's tunnel accept in `IHttpExtendedConnectFeature`.

So the streaming write/flush API, its state machine, the SSE wire format, the
interim-response ergonomics, and all upgrade semantics live in feature packages;
the core owns only the generic seam (hooks + sink + control), and the transport
owns only the wire mechanics. The one streaming-adjacent thing that stays in the
core is the well-known **header-name constant** `HttpHeaderKey.LastEventId`,
alongside the other feature-specific header names already centralized there
(`Sec-WebSocket-*`, `Grpc-*`).

### Header-commit timing

Because the sink commits the head on the first write or flush, the status line and
headers are committed exactly once and locked thereafter — a rule the streaming
feature surfaces to callers and the SSE package relies on (set `Content-Type:
text/event-stream` before the first write). `BeforeResponse` runs before any
response byte is produced, so an interceptor may still set default response headers
on `HttpExchangeInterceptorResponseContext.Headers`; `BeforeResponseHeadAsync` is the last
word — it fires immediately before the commit on whichever path commits first.

### Exchange control semantics that are load-bearing

- **Capability probes are report-don't-throw.** `CanTakeOver` is `false` on
  HTTP/2 / HTTP/3 (multiplexed streams over a shared connection; those protocols
  removed `Upgrade`) and once the exchange can no longer be handed off;
  `CanAcceptTunnel` is `false` on HTTP/1.1, on any exchange that is not an
  extended CONNECT, and once the tunnel was accepted or the response started;
  `CanWriteInterimResponse` flips to `false` once the final head is committed.
  Feature packages degrade (e.g. `context.Upgrade == null`,
  `context.ExtendedConnect == null`) rather than surface a feature whose action
  could never work. `ClientFaultStatusCode` reports in the same spirit: `null`
  until the transport latches a client fault, then that status for the rest of the
  exchange, and `null` from any control that does not report faults. `ResponseAbortedByClient`
  likewise stays `false` unless the transport latches a response the client abandoned, and then
  remains `true` without implying a status or requiring exception-type inspection.
- **`AcceptTunnelAsync` registers the tunnel before writing the head**, the
  per-stream analogue of `TakeOver` claiming the connection first: from that
  instant the exchange is taken over, so neither the transport's send path nor
  the raw response sink can put a second head on the stream, even if writing the
  `200` fails. Its guards run before anything is written, in a fixed order:
  accepted once, cancelled, response started, stream reset or connection closed.
- **`TakeOver()` is one-shot** and claims the connection *before* any transition
  byte is written, so two features can never fight over the same connection and
  a failed accept can never be followed by a second HTTP response on a
  desynchronized stream. From that instant the transport suppresses its own
  response and stops reusing the connection.
- **An application cancel (`IHttpContext.Cancel`) is honored at the transport's
  checkpoints** with the version's wire behavior (h1 writes no response and
  ends the connection after the exchange, h2 `RST_STREAM(CANCEL)`, h3 stream
  abort), and the control's probes observe it: a cancelled exchange reports
  `CanWriteInterimResponse == false`, `CanTakeOver == false` and
  `CanAcceptTunnel == false`.
- **`Control` is optional** (`null` in hand-built test contexts).

### AOT posture

Interface dispatch over a snapshotted interceptor array; the control is one small
per-exchange object; no reflection, no codegen.

## Range requests and the `If-Range` precondition (RFC 9110 §14 / §13.1.5)

Range requests are the layer the caching/validator section above explicitly
deferred: it owns `ETag`, `HttpEntityTag`, `HttpEntityTagCondition`, `HttpDate`,
and the four-step §13.2.2 precondition evaluator (`HttpConditionalRequest`); this
section adds byte-range parsing, `Content-Range`, the `If-Range` value object,
`206`/`416` selection, and the §13.2.2 **step-5** range-application decision that
*reuses* those primitives rather than re-deriving them. `Web.StaticFiles` (#777)
and output caching (#795) consume this layer.

### The type map, and what is reused vs. new

| Concern | Type(s) | Owner |
|---|---|---|
| Entity-tag, `If-Match`/`If-None-Match` value, HTTP-date, §13.2.2 steps 1–4 | `HttpEntityTag`, `HttpEntityTagCondition`, `HttpDate`, `HttpConditionalRequest`, `HttpPreconditionOutcome` | caching/validator section (#755) |
| `Range` request header | `HttpRange` (one spec), `HttpRangeHeader` (the set) — RFC 9110 §14.1.1 | this section |
| `Content-Range` response header | `HttpContentRange` — §14.4 | this section |
| `If-Range` (entity-tag or date) + its step-5 decision | `HttpIfRange` (+ `Matches`) — §13.1.5 | this section |
| `206`/`416` selection | `HttpRangeSelector` → `HttpRangeSelection` / `HttpRangeSlice` / `HttpRangeSelectionStatus` — §14.2 | this section |

The range value objects are `readonly struct`s with span `TryParse`/`Parse`/
`ToString`, and `HttpRangeSelector` is a `static` class — the same "value objects
+ static protocol transforms, not interfaces" rationale documented in the
media-type and caching sections. No new ETag or condition type is introduced:
`HttpIfRange`'s entity-tag form is an `HttpEntityTag`, and its `Matches` reuses
`HttpEntityTag.StrongEquals`.

### Parsing is strict, and "invalid" ≠ "unsatisfiable"

A `Range` header yields one of three downstream outcomes, and separating them is
deliberate:

1. **Unparseable / unknown unit → ignore the range, serve `200`.**
   `HttpRangeHeader.TryParse` returns `false` for a non-`bytes` unit or any
   syntactically invalid range-set (one bad member fails the *whole* set) — the
   RFC 9110 §14.2 "a server MAY ignore a Range it can't or won't honor." The
   selector is never called.
2. **Valid but wholly out of range → `416`.** A parsed `bytes` set where no spec
   overlaps the representation is *unsatisfiable* — a different response (`416`
   with `Content-Range: bytes */N`), not an ignore.
3. **Valid, ≥1 overlapping → `206`.**

Collapsing (1) and (2) — e.g. `416` for a malformed header — is a common and
wrong implementation; keeping strict parse (`false`) separate from unsatisfiable
selection (`Unsatisfiable`) is what makes the three-way outcome representable.

### Range selection: 206 / 416 / Full, order preserved, DoS-guarded

`HttpRangeSelector.Select(range, completeLength, maxRanges)` resolves each spec
via `HttpRange.TryResolve` (§14.1.2: open-ended and suffix ranges clamp to the
content; a `first-pos` at/after the end, an empty `-0` suffix, or a zero-length
representation are unsatisfiable) and returns `HttpRangeSelection`:

- **`Partial`** — one `HttpRangeSlice` per satisfiable spec, in client order, each
  carrying the `Content-Range` a `206` (single or `multipart/byteranges`)
  advertises. Ranges are **not coalesced or reordered** — the RFC permits
  coalescing but does not require it; preserving client order keeps the primitive
  predictable, and a consumer can coalesce the returned slices.
- **`Unsatisfiable`** — carries `UnsatisfiedContentRange` = `bytes */N`.
- **`Full`** — the escape hatch for a range set larger than `maxRanges`
  (default 16). RFC 9110 §14.2 blesses ignoring "egregious" range requests; a huge
  set of tiny overlapping ranges is the classic amplification vector, so the count
  cap degrades to a plain `200`. It is a policy knob, surfaced as a parameter.

### `If-Range` is step 5, and composes with the shared evaluator

`HttpConditionalRequest.Evaluate` (the caching/validator section) resolves
§13.2.2 steps 1–4 and returns `Proceed` / `NotModified` / `PreconditionFailed`.
It deliberately stops there: `If-Range` is range-specific. `HttpIfRange.Matches`
is step 5, and the two compose into the full "typed decision" the range feature
needs:

```
outcome = HttpConditionalRequest.Evaluate(context)      // steps 1–4 → 304 / 412 / proceed
if outcome != Proceed              → send 304 / 412
else if a Range header is present:
    applyRange = ifRange is null  ||  ifRange.Matches(currentETag, currentLastModified, responseDate)   // step 5
    if applyRange   → HttpRangeSelector.Select(...)     → 206 / 416 / (Full → 200)
    else            → 200 full          // validator stale: give the client the whole thing
else                               → 200 full
```

Three correctness details:

- **`If-Range` is always strong.** The entity-tag form uses
  `HttpEntityTag.StrongEquals` (a weak or absent current tag never applies the
  range). A mismatch *ignores* the range (full `200`) — `If-Range` is "give me
  the whole thing if my copy is stale", never a `412`.
- **A date applies the range only on an exact match with a strong
  `Last-Modified` (#1185).** RFC 9110 §13.1.5 makes the date form true only when
  the date "exactly matches" `Last-Modified`, and only when that date is a strong
  validator (§8.8.2.2). §8.8.2.2 lets an origin server treat `Last-Modified` as
  strong only when it reliably knows the representation did not change twice
  during that second, which a timestamp alone cannot show. `Matches` therefore
  uses a conservative heuristic modeled on §8.8.2.2's client rule, which reads the
  `Date` of the response that delivered the cached copy: `Last-Modified` counts as
  strong only when it is at least one second before `responseDate`. So a
  representation modified in the current second, or dated after the response (a
  clock running ahead), never applies a date. The heuristic cannot detect one
  case: the representation changes twice inside the validator's second, and the
  client's copy was taken between the two changes. Both versions carry the same
  `Last-Modified`, so the client's date matches and it gets a `206` of bytes that
  do not splice with its copy. The strong `ETag` form has no such case and is the
  reliable path for resuming a transfer. The caller passes `responseDate`,
  normally the current time, because the core reads no ambient clock (the
  `HttpFreshness` rule). Through 10.0.0-preview.1 the date form applied the range
  whenever `Last-Modified ≤ If-Range date`, the rule ASP.NET Core's StaticFiles
  and `RangeHelper` use. A client holding a *later* date (a file replaced by an
  older copy, or a client clock ahead of the server's) then got a `206` of a
  representation its partial copy does not splice with. The two-argument `Matches` was replaced
  rather than kept beside the new one, since it cannot decide strength without a
  date. That is a source break for a caller outside this repository, accepted
  during the previews on the terms of the HTTP/Web program's decision 15.
- **One-second granularity.** The date comparison and the strength test both run
  on whole Unix seconds, because an HTTP-date carries only whole seconds. A
  sub-second write therefore does not read as "modified", and a date built in code
  with a sub-second part names the second it falls in.

### AOT posture (range/If-Range)

Structs, spans, `long.TryParse`, and reuse of `HttpDate`/`HttpEntityTag` — no
reflection, no runtime codegen, no dynamic dispatch. Trim-safe by construction
(`IsAotCompatible=true`).

### Non-goals (this layer)

- **No `multipart/byteranges` rendering.** The selector returns slices and their
  `Content-Range`s; composing the multipart body (boundaries, part headers) is a
  response-writer concern (#769 streaming path / `Web.StaticFiles` #777).
- **No range coalescing** and **no `Accept-Ranges` emission** — server response
  concerns, not value-object ones.
- **No re-derived validator types.** ETag, the condition list, HTTP-date, and the
  step-1–4 evaluator belong to the caching/validator section; this layer reuses
  them.
- **No header-collection integration.** As with the media-type and caching
  primitives, reading the `Range` / `If-Range` / conditional fields off an
  `IHttpRequest` and populating `HttpConditionalRequestContext` is the consuming
  middleware's job.

## Feature lookup by contract (`Get<TFeature>`)

`IHttpFeatureCollection` is keyed by name. `Features.Get<TFeature>()`
(`HttpFeatureCollectionExtensions`) looks up a contract instead: it returns the
first installed feature that implements `TFeature`, in enumeration order. That
order is the local features, then each defaults level's features that no level
above it hides by name.

One named entry can implement several contracts. For example, the feature
registered under `Assimalign.Cohesion.Http.RequestLimits` occupies one slot
for the body-size cap and both data rates. A caller that needs only the cap
uses `Features.Get<IHttpMaxRequestBodySizeFeature>()` with either the combined
feature or the standalone body-size feature.

- **No allocation on `HttpFeatureCollection`.** Every transport context carries
  that exact type, and per-request readers call the lookup on every request: the
  `Http.Forwarded` `Effective*` members, which host filtering, routing's
  `RequireHost` and rate limiting read, among others. Enumerating through
  `OfType<TFeature>().FirstOrDefault()` allocated the LINQ iterator and the
  collection's `yield` enumerator on each call. The lookup now scans the backing
  dictionaries with their struct enumerators and walks the defaults chain itself
  (raised by the #1077 review). #1337 finishes that path by enumerating entries
  directly: `Dictionary.Values` otherwise creates a 24-byte wrapper on the first
  lookup of every populated exchange, even after the lookup code is warmed up.
  Both `Get<T>` and the search in `Set<T>(null)` use this path.
- **The same answer as enumeration.** A defaults-level feature is skipped when a
  level above installs its name, whatever that level's feature implements, as
  the enumerator skips it. A defaults source of any other type, a derived
  `HttpFeatureCollection` included, is enumerated through its own enumerator,
  because a derived type can re-implement `IEnumerable<IHttpFeature>`. That path
  now uses a plain loop, removing the LINQ iterator; any allocation in the
  implementation's own enumerator remains. Exact-type checks preserve custom
  enumeration order and disposal. The fallback selects the non-generic
  `IEnumerable` enumerator, as `OfType` did, even when an implementation gives
  its generic enumerator a different order. A universal allocation guarantee would need
  an optional public lookup seam; #1337 leaves that boundary question open and
  adds no public interface member.
- **Still `O(n)`.** The scan covers typically fewer than ten features. A caller
  that needs `O(1)` caches the resolved feature.

The #1381 capacity hint still sizes the same name-keyed dictionary; no second
index or invalidation cache is needed. Web.Compression, Web.RequestTimeouts,
Web.Rewrite and Web.Diagnostics request views forward `_inner.Features`, so they
retain the same collection and use the same fast path.

`HttpFeatureCollectionTests` pins warmed hits/misses through defaults and checks
shadowing against enumeration. `HttpFeatureLookupTests` also checks fresh
presized exchanges, typed removal, reused slots and a derived collection's
custom enumeration. The ordering tests pin existing behavior; the six allocation
cases fail on the Stage 14 base with 24,000 bytes for 1,000 fresh exchanges and
pass with zero after this fix.

**Allocation comparison (#1337).** Windows x64, .NET 10.0, Debug, 1,000 fresh
exchanges with code warmed on a separate collection, four hits and four misses
per exchange; construction and stamping are outside the measured region:

| Features / initial capacity | preview.1 LINQ lookup expression | Stage 14 base fast path | #1337 entry scan |
|---|---:|---:|---:|
| 4 | 1,112 B/exchange | 24 B/exchange | 0 B/exchange |
| 16 | 1,112 B/exchange | 24 B/exchange | 0 B/exchange |

The comparison evaluates the original LINQ expression against today's collection,
not a whole-server benchmark of preview.1. The repeated-lookup cost is 136 bytes
per LINQ lookup plus the first 24-byte Values wrapper; the entry scan allocates
zero on the first lookup and thereafter. Run the core tests filtered to
`HttpFeatureLookupTests` with the normal console logger to reproduce the numbers.
Lookup semantics and the public surface are unchanged from 10.0.0-preview.1.

## Forwarding headers (RFC 7239 `Forwarded` + `X-Forwarded-*`)

The core owns the value objects that parse and serialize the proxy-forwarding
headers — the RFC 7239 `Forwarded` element list and the de-facto
`X-Forwarded-For` / `X-Forwarded-Proto` / `X-Forwarded-Host` list forms. Behind a proxy,
without these primitives every downstream concern — CORS, cookie `Secure`
decisions, session partitioning, rate-limit keys, access logging — sees the
proxy's IP and `http://` scheme instead of the client's.

### The protocol half vs. the trust half

This library is deliberately the **protocol half only**: it turns raw header
text into typed, validated value objects and back. It contains **no trust
model**. Deciding *which* forwarded hops to believe — `KnownProxies`,
`KnownNetworks`, `ForwardLimit`, header selection — lives in the
forwarded-headers middleware (#778) in `Assimalign.Cohesion.Web`, because that
is a policy decision that depends on the deployment topology, not on the wire
grammar. Keeping the split here means the security-sensitive code has one job
(apply policy to already-parsed, already-validated data) and the parser has one
job (be a correct, total function over hostile input). This mirrors the
established seam/feature taxonomy: protocol value objects in core, policy in
the layer that composes them.

### The effective-identity contract lives in `Http.Forwarded`, not here

The *output* contract of that trust evaluation — `IHttpForwardedFeature`
(effective scheme/host/remote endpoint, the original wire values, the
accepted-hop count) and the feature-first `Effective*` read convention on
`IHttpContext` — ships as its own layered package,
`Assimalign.Cohesion.Http.Forwarded`, following the same separation that keeps
`Http.Sessions`/`Http.Cookies`/`Http.Forms` out of the core: per-concern
feature contracts are opt-in assemblies extending the `Assimalign.Cohesion.Http`
namespace, and the core's surface stays protocol-only. That package's
`docs/DESIGN.md` records the read-convention decision (feature-first with wire
fallback; the get-only wire surfaces are never mutated); its producer is the
`Assimalign.Cohesion.Web.ForwardedHeaders` middleware.

### The surface

Five readonly-struct value objects, in the span-based `TryParse`/`Parse`/
`Serialize` style of the other core primitives (`HttpMediaType`,
`HttpRequestTarget`, the `StructuredField*` family):

- **`HttpForwardedNode`** — an RFC 7239 §6 `node` identifier (the `for`/`by`
  value): `nodename [ ":" node-port ]`. It classifies the nodename as an IPv4
  literal, a bracketed IPv6 literal, `unknown`, or an obfuscated identifier
  (`_`-prefixed, §6.3), and the port as numeric or obfuscated (§6.4). `Address`
  and `PortNumber` give the typed projections; `Name`/`Port` preserve the exact
  spelling so `ToString` round-trips.
- **`HttpForwardedParameter`** — one `forwarded-pair` (`token "=" value`),
  carrying registered *and* extension parameters so an element round-trips
  losslessly.
- **`HttpForwardedElement`** — one `forwarded-element` (one proxy hop): typed
  `For`/`By`/`Host`/`Proto` accessors over an ordered parameter list, plus
  `TryGetParameter` for extensions and a typed `Create` factory for the
  proxy-*writing* path.
- **`HttpForwardedElementCollection`** — the whole `Forwarded` header
  (`1#forwarded-element`).
- **`HttpForwardedValues`** — the ordered entry list of any one `X-Forwarded-*`
  header.

`HttpHeaderKey` gained `Forwarded`, `XForwardedFor`, `XForwardedHost`, and
`XForwardedProto` alongside the existing keys.

### RFC 7239 strictness vs. `X-Forwarded-*` pragmatism

`HttpForwardedNode` is reused across both header families, so it accepts a
**bare** IPv6 literal (`2001:db8::1`) in addition to the RFC-mandated bracketed
form (`[2001:db8::1]`) — bracket-less IPv6 is what real proxies write into
`X-Forwarded-For`. Because a bare IPv6 literal's own colons cannot be
distinguished from a trailing `:port`, a bare literal is always taken as the
whole nodename with no port (which is exactly why RFC 7239 mandates brackets when
a port is needed). IPv4/IPv6 recognition delegates to `System.Net.IPAddress`, so
the accepted address forms are precisely the BCL's.

`HttpForwardedValues` owns only the *list structure* — comma splitting
(quote-aware) and multi-line combining — and keeps entries **verbatim**.
Interpreting an `X-Forwarded-For` entry as an address is left to the consumer via
`HttpForwardedNode.TryParse`, so the same list type serves all three
`X-Forwarded-*` headers even though their entries mean different things (address
vs. scheme vs. host).

### Numeric port boundaries (#1478)

`HttpForwardedNode.FromIPAddress` accepts an absent port or a number from 0
through 65535; an out-of-range number throws `ArgumentOutOfRangeException`.
Parsing applies both the [RFC 7239 §6](https://www.rfc-editor.org/rfc/rfc7239.html#section-6)
`1*5DIGIT` grammar and, for IPv4 or IPv6 nodes, the endpoint port range. It
preserves valid leading zeros and obfuscated ports. Both IPv4 and bracketed
IPv6 retain their round-trip behavior at 0 and 65535.

An `unknown` or obfuscated nodename has no IP endpoint, so its numeric port
keeps the full `1*5DIGIT` grammar, through 99999. RFC 7239 §6 explicitly leaves
interpretation of ports on `unknown` to the proxy. `Port` preserves the spelling
and `PortNumber` exposes the number without claiming it is an endpoint port.
Thus `for="unknown:99999";proto=https;host=example.com` round-trips as a whole
header, and the forwarding middleware can apply a trusted hop's scheme and host
while retaining the original remote endpoint. Node, whole-header (`for` and
`by`) and resolver regressions cover this case.

**Breaking from 10.0.0-preview.1:** the factory previously accepted every
nonnegative `int`, and the parser accepted numeric ports through 99999 based
only on digit count. The factory now rejects numbers above 65535 immediately;
`TryParse` returns false and `Parse` throws `HttpException` for IP-node numeric
ports 65536–99999 that previously parsed. Forwarded elements containing those
IP nodes are consequently malformed too. Addressless nodes retain preview.1's
five-digit port behavior; this correction removes the overly broad rejection
introduced during #1478. Public signatures are unchanged.

### Deterministic rejection is a security property

Both the node and the element parser are **total**: any malformed input yields
`TryParse == false` with no exception, no unbounded recursion, and no super-linear
scanning (the quote-aware delimiter scan and the bracket/colon splits are all
single passes). The `Forwarded` list parser is **strict and all-or-nothing** — an
empty slot between commas is ignored per the RFC 7230 §7 list rule, but any
element that is present and malformed fails the *entire* header. This is
deliberate: a lenient parser that silently dropped one unparseable hop would let
the #778 trust evaluator mis-count the chain and attribute the request to the
wrong client. Strict parsing keeps the "how many hops, and which" question
answerable only from well-formed input. `for`/`by` values that are present but
are not valid nodes fail their element for the same reason. The fuzz suite
(`HttpForwardedFuzzTests`) pins totality and determinism across truncated quotes,
bracket/colon bombs, embedded NULs, high-plane characters, and multi-kilobyte
inputs.

### Rightmost-first traversal

Both list types hold entries in **wire order** (left-most = closest to the
client, right-most = closest to this server) and expose the same rightmost-first
affordances the trust evaluator needs: index + `Count`, a `Nearest` accessor for
the hop that handed *us* the request, and a `Reverse()` that returns a same-typed
list in nearest-hop-first order. `AsSpan()` gives allocation-free traversal.

### Why static-shaped value objects, not interfaces

Like `HttpMediaType` and the `StructuredField*` types, these are immutable
protocol primitives with exactly one correct parse — there is no injectable
behavior to abstract, so an `IForwarded…` interface would add allocation and
virtual dispatch (AOT-hostile) for no substitutability. The surface is kept
conservative on purpose: as a Stage-1 fan-out primitive (#778 and every
forwarding-aware concern imports it), it is costly to change once consumed.

### AOT posture

Span-based parsing over BCL `IPAddress`/char primitives — no reflection, no
runtime codegen, no dynamic serialization. Parameter/entry storage is a plain
array (no `ImmutableArray` dependency). Builds clean under the trim/AOT analyzers
(`IsAotCompatible=true`).

### Non-goals

- **The trust model.** `KnownProxies`/`KnownNetworks`/`ForwardLimit` and the
  walk that applies them belong to the #778 middleware in
  `Assimalign.Cohesion.Web.ForwardedHeaders`, not here.
- **The effective-identity feature contract.** `IHttpForwardedFeature` and the
  `Effective*` read convention are the layered `Assimalign.Cohesion.Http.Forwarded`
  package (see above) — the core stays protocol-only, and nothing ever mutates
  the wire-level request/connection state.
- **Interpreting `X-Forwarded-For` entries as addresses.** `HttpForwardedValues`
  is a faithful ordered list; turning an entry into an `IPAddress` (and deciding
  whether to trust it) is the consumer's call via `HttpForwardedNode`.
- **De-obfuscating identifiers.** RFC 7239 §6.3 obfuscated nodes/ports are
  recognized and preserved, never reversed — the mapping is private to the proxy
  that issued them.
- **`X-Forwarded-Port` and other vendor headers.** The scope is the three
  ubiquitous `X-Forwarded-*` headers plus RFC 7239; other vendor variants are a
  consumer overlay if ever needed.

## Status codes and reason phrases (RFC 9110 §15)

`HttpStatusCode` holds one table: the IANA HTTP Status Code Registry's assigned
codes and the phrase the registry gives each (#1204). That is RFC 9110 §15's
phrase for every code RFC 9110 defines, and the defining RFC's for the rest,
`226 IM Used` (RFC 3229) included. The registry lists `510` as "Not Extended
(OBSOLETED)" since RFC 2774 moved to Historic; that annotation is not part of
the phrase, so the table sends `510 Not Extended`.
- **The phrase table is not validation.** `ReasonPhrase` returns a registered
  phrase or an empty string for a code absent from the table. `ToString()`
  renders `200 OK`, or `299 ` with the separating space and no phrase, for the
  HTTP/1.1 status line (the transport's head writer and the Http.ProtocolUpgrade
  `101`/`200` writer). A default-constructed instance still renders an empty
  string. Web.ProblemDetails and Web.OpenApi read the phrase too. Before #1204
  Web.OpenApi kept a private RFC 9110 copy,
  because the core still had pre-RFC 9110 wording ("Ok", "Redirect Keep Verb",
  "Request Entity Too Large", "Request Uri Too Long", "Requested Range Not
  Satisfiable", "Un-Processable Entity", "Http Version Not Supported"). That
  wording reached HTTP/1.1 status lines and problem titles in 10.0.0-preview.1.
- **Every code from 100 through 599 is valid (#1414).** `IsValid`, the constructor
  and implicit conversion from `int` accept the inclusive numeric range in
  [RFC 9110 §15](https://www.rfc-editor.org/rfc/rfc9110.html#section-15). Anything
  below 100 or above 599 still fails. The original number is preserved; the
  recipient applies the `x00` class semantics when it does not recognize it.
  An empty phrase avoids inventing a registered meaning for a private or newly
  registered code. No new public member or reason-phrase table entry is needed.
- **Reserved and temporary codes.** The phrase table still omits `418` and
  temporary registrations such as `104`; both are now numerically valid and
  have empty phrases. The reserved `306` retains `(Unused)`, and the public
  `Unused` accessor remains `[Obsolete]`, preserving #1204's compatibility
  choice. Range validation neither asserts registry assignment nor recommends
  sending a reserved code.
- **All three transports.** HTTP/1.1 writes `HTTP/1.1 299 \r\n` with the required
  space and an empty phrase, as allowed by
  [RFC 9112 §4](https://www.rfc-editor.org/rfc/rfc9112.html#section-4). HTTP/2 and
  HTTP/3 write only `:status: 299`; no reason phrase is carried. The existing
  numeric interim/final rules still apply: `104` and `199` can be sent through
  the interim seam, while a final response cannot use 1xx. `101` continues to
  require the protocol-upgrade path.
- **`IsValid` caller audit.** The only production caller outside the constructor
  is `ProblemDetailsDefaults.GetTitle`. It now uses `ReasonPhrase` only when
  nonempty, preserving the prior generic title for an unregistered code:
  `Error` below 500 and `Internal Server Error` for 5xx. An explicit title is
  preserved. This title policy is independent of the empty wire phrase.

**Breaking behavior from 10.0.0-preview.1** (decision 15): a caller that relied
on `IsValid` returning false, or construction throwing, for an unregistered
100–599 value now gets a valid status. The public members and registered
phrases are unchanged. Core tests cover every integer in the range, invalid
boundaries and phrase rendering; transport tests exercise buffered and streamed
responses on all three protocols, and the unregistered interim encoders.

## Methods are case-sensitive (RFC 9110 §9.1)

`HttpMethod` keeps its token exactly as given and compares it byte for byte:
`Equals`, `GetHashCode` and the operators are ordinal, and
`GetCanonicalizedValue` returns a standard method's shared instance only for its
exact upper-case token. `get` is an unknown extension method: it is not `GET`,
it is not safe, idempotent or cacheable, and nothing that tests for `GET` matches
it (#1301, decision 26).

**Why.** RFC 9110 §9.1 defines methods as case-sensitive, and conformant
intermediaries treat `get` as a method they do not know. Before #1301 the
constructor upper-cased every token and equality ignored case, so this server
applied the standard semantics a proxy, WAF or cache in front of it did not:

- a method-based access rule at the intermediary was bypassed by `post` or
  `delete`;
- `head` had its response body suppressed while the intermediary, seeing an
  unknown method, waited for one, which misframes the next response on a shared
  upstream connection;
- `connect` with `:scheme` and `:path` passed the HTTP/2 and HTTP/3 pseudo-header
  checks as an ordinary request (they already compared `CONNECT` ordinally), then
  became `CONNECT` and skipped the request-body hooks;
- `connect host:port` on HTTP/1.1 became a `CONNECT` request and opened a
  tunnel. It is now rejected as a malformed request-target (authority-form on a
  method that is not `CONNECT`), and `options *` is rejected the same way,
  because asterisk-form belongs to `OPTIONS` alone.

Every transport parses the method through `GetCanonicalizedValue`, so the rule
holds on HTTP/1.1, HTTP/2 and HTTP/3 alike, and so does every consumer that
compares against the standard instances (routing, CORS, antiforgery, output
caching, telemetry). Telemetry now reports `get` as `_OTHER` with
`http.request.method_original` = `get`, as the semantic convention intends.

**Breaking change** (accepted during the previews on decision 15's terms). A method
built from a token that is not upper case, including through the implicit
conversion from `string`, no longer equals the standard method it spells, and
`Value` keeps the case it was given. Code that wrote `request.Method == "get"`
or mapped a route with `new HttpMethod("get")` now names a different method.

**Alternatives considered.**

- **Reject a non-standard-case method with `400`/`501`.** RFC 9110 lets a server
  answer an unknown method with `501`, and an application that wants that can do it
  in its pipeline; the transport's job is to report what was sent, not to guess
  which extension methods the application serves.
- **Keep folding and compare ordinally only at the edges.** Every consumer would
  need to know which comparison is safe; one forgotten case-insensitive check
  reopens the gap. Fixing the value type closes it everywhere at once.

## The QUERY method (RFC 10008)

RFC 10008 registers `QUERY`: a **safe, idempotent** method that carries the query
in the request **content** rather than the request target, ending the
POST-for-search workaround (a body that no longer defeats caching, and a target
URI no longer bounded by the query's size). The wire already accepts arbitrary
token methods and frames a body from the headers on all three transports, so the
method is a *semantics* addition to the core value-object layer — not a transport
change. This section records the three semantic decisions QUERY forced.

### Method classification lives on `HttpMethod`

`HttpMethod` gained four `bool` classification properties — `IsSafe`,
`IsIdempotent`, `IsCacheable`, and `CacheKeyIncludesContent` — because the
*method* is the correct home for facts the RFC defines *about the method*, and
every consumer that reasons about them (antiforgery, a future output cache,
retry policy, a CORS preflight decision) already holds an `HttpMethod`. They are
plain ordinal switches over the token, so only the exact upper-case standard
tokens match (see "Methods are case-sensitive") — fully AOT/trim-safe, no
layering impact — and they answer:

| Method | `IsSafe` | `IsIdempotent` | `IsCacheable` | `CacheKeyIncludesContent` |
|---|---|---|---|---|
| GET, HEAD | ✓ | ✓ | ✓ | ✗ |
| OPTIONS, TRACE | ✓ | ✓ | ✗ | ✗ |
| **QUERY** | ✓ | ✓ | ✓ | **✓** |
| PUT, DELETE | ✗ | ✓ | ✗ | ✗ |
| POST | ✗ | ✗ | ✓ | ✗ |
| PATCH, CONNECT | ✗ | ✗ | ✗ | ✗ |
| *unknown extension token* | ✗ | ✗ | ✗ | ✗ |

`IsSafe`/`IsIdempotent` are RFC 9110 §9.2.1–9.2.2; `IsCacheable` is the RFC 9110
§9.2.3 "defined as cacheable" set (GET/HEAD/POST) plus QUERY. An **unknown**
extension token reports `false` for all four — its semantics are unknown, so the
conservative classification is "no property assumed". This makes the properties
total (a default-constructed `HttpMethod`, whose `Value` is `null`, also reports
`false` across the board via the switch's default arm).

`HttpMethod.Query` and the `"QUERY"` arm in `GetCanonicalizedValue` were the only
other additions. Adding the constant is **non-breaking**: `HttpMethod` equality
is over the token, so any pre-existing `new HttpMethod("QUERY")` already compared
equal to the new canonical value. (Equality was `OrdinalIgnoreCase` then and is
ordinal since #1301, so `new HttpMethod("query")` no longer does.)

### `Accept-Query` is an SFV consumer, projected onto `HttpMediaType`

`HttpAcceptQuery` is the field-specific consumer for the `Accept-Query` response
header (RFC 10008 §3) — the header a resource emits to advertise QUERY support and
the query-format media type(s) it accepts. Per §3 the field is an RFC 9651
Structured Field **List** whose members are media ranges expressed as **either
Tokens or Strings** ("the choice … is semantically insignificant"), with
media-type parameters carried as structured-field parameters
(`"application/jsonpath", application/sql;charset="UTF-8"`).

Two reuse decisions keep it thin:

- **Parsing goes *through* `StructuredFieldList`**, not around it — the same
  discipline `HttpPriority` and the digest fields follow. `HttpAcceptQuery` only
  adds the media-range interpretation: it rejects an inner-list member, reads the
  bare Token/String, folds the member's parameters back into canonical textual
  form (`item.Parameters.Serialize()`), and hands the reconstructed
  `type/subtype;params` to `HttpMediaType.TryParse`. So an advertised range shares
  **one** representation with `Accept`/`Content-Type`, and `Accepts(contentType)`
  reuses `HttpMediaType.Includes` (RFC 9110 §12.5.1 matching) instead of a second
  media-range engine.
- **Serialization emits canonical SFV**: each range is a Token when it matches the
  `sf-token` grammar (media ranges almost always do — `/` and `*` are token
  characters) and a String otherwise, with parameters as structured-field String
  parameters. A parse→serialize round-trip therefore normalizes to canonical form
  (e.g. a quoted `"application/sql"` token-normalizes) rather than preserving the
  wire spelling — the same posture as the rest of the SFV toolkit.

Like the other core field types it is a `readonly struct` with
`TryParse`/`Parse`/`Serialize` and value equality, not an interface — an immutable
protocol value with one correct parse and no injectable behavior.

### Caching: the core supplies the method facts; the cache supplies the policy

RFC 10008 §2.7 makes QUERY responses cacheable **with the request content in the
cache key**. The core expresses exactly the two method-level facts a cache needs —
`IsCacheable` (the response *may* be stored) and `CacheKeyIncludesContent` (the
key MUST incorporate the request content and its related metadata) — and stops
there, mirroring the established split with the RFC 9111 caching primitives
(#755): `HttpCacheControl`/`HttpFreshness` supply the *directive parsing and
freshness arithmetic*, and the **policy** (a store, cache-key derivation,
revalidation, the POST/QUERY "explicit freshness required" rule) belongs to the
consuming cache — the future server-owned output cache (#795). A cache composes
the two: `method.IsCacheable && (has explicit freshness) → store`, keyed on
`method + target + (method.CacheKeyIncludesContent ? request content : ∅) + Vary`.
Keeping the fact in the core and the policy in the cache is what lets #795 be
built without re-deriving method semantics from the RFC.

### Antiforgery: QUERY is spec-safe but stays token-required

The one deliberately non-mechanical decision. `HttpAntiforgery.IsSafeMethod`
exempts only the **bodiless** safe methods (GET/HEAD/OPTIONS/TRACE) from token
validation. QUERY is spec-safe and idempotent — `HttpMethod.IsSafe` reports `true`
— but it **carries a request body**, so its CSRF exposure parallels POST: a
cross-site `<form>`/`fetch` can drive a state-influencing QUERY the same way it can
a POST. QUERY is therefore **not** exempt (a QUERY with no valid token is
rejected), and the antiforgery exempt set stays an explicit list rather than being
repointed at `HttpMethod.IsSafe` — repointing would silently exempt QUERY and
regress the protection. The rationale is recorded in code at `IsSafeMethod` and
pinned by tests; if a caller genuinely wants read-only QUERY endpoints exempt,
that is an explicit opt-in for that endpoint, not a change to the default.

### AOT posture

The classification properties are token switches; `HttpAcceptQuery` parses and
serializes via the span-based SFV toolkit and `HttpMediaType`. No reflection, no
runtime codegen, no dynamic dispatch. Builds clean under the trim/AOT analyzers
(`IsAotCompatible=true`).

### Non-goals

- **The server MUST-level request rules.** RFC 10008 §2.1/§2.3 (reject a QUERY with
  a missing/inconsistent `Content-Type`), §2.5 (do not rewrite a QUERY redirect to
  GET), and §2.6 (conditional QUERY behaves like conditional GET) are *server
  request-handling* behavior, not value-object semantics. They belong to the
  request pipeline / transport that consumes these primitives, which reuses the
  existing conditional-request (`HttpConditionalRequest`) and redirect machinery;
  the core only supplies the method classification and `Accept-Query` model.
- **A cache.** As above — no store, cache-key derivation, or revalidation here.
- **Field wiring.** Reading `Accept-Query` off a response, emitting it, and the
  content-type negotiation for QUERY content are the consumer's job, consistent
  with the media-type and caching sections.

Transport integrations distinguish the `IConnection` identity/lifetime root from `IDuplexConnection` byte pipes and `IMultiplexedConnectionStream` streams. Core HTTP request/response and connection-info contracts do not acquire a transport dependency.

## Exception message resources (#1467)

Resource keys name the failure with a short PascalCase noun phrase, at most 40 characters
(#1471). The rule also applies to names below that limit: never copy or truncate the message.
These internal names are independent of the preserved message text and placeholders.
`ItemTrailingCharacters` and `ListTrailingCharacters` name the structured-field parse failures,
matching `DictionaryTrailingCharacters`.

Exception diagnostics live in `src/Properties/ErrorMessages.resx`. The shared build targets
use MSBuild strongly typed resource generation to produce an internal `ErrorMessages` class
in this assembly's `RootNamespace`, under the intermediate output directory. No designer source
is checked in, and a command-line or NativeAOT build uses the same embedded resources.
Formatted diagnostics use `string.Format(CultureInfo.CurrentCulture, ErrorMessages.<Name>, ...)`.
The invariant messages, exception types, error codes and existing input-redaction rules stay
unchanged; this introduces no public API or breaking behavior against 10.0.0-preview.1.
EventSource templates, log messages and HTTP response bodies keep their existing owners.

The request-target and structured-field parsers also use these resources for error strings
later passed to their throwing `Parse` entry points. `HttpMethod` and `HttpStatusCode` perform
message formatting inside their existing failure conditions, keeping resource lookup and
formatting allocations off successful construction. Neither their accepted values nor their
exception text changes.

## Value objects at `default` (#1479)

`default(T)` bypasses constructors, so hand-written HTTP value objects must support
hashing, equality, string formatting and their existing comparison operators with
zero-initialized storage. A null string contributes zero to its existing comparer-based
hash; a composite hash combines those contributions as before. Equality remains the
authority: equal values must hash equally. In particular, the raw-string comparers
on `HttpHost` and `HttpQuery` distinguish null from an explicitly constructed empty
string; this change does not merge those values. Collection-backed values that already
equate default with their empty collection must also share its hash. The forwarding
element and list types now use the existing empty-accumulator hash at default,
matching explicitly constructed empty collections without changing populated hashes.

Where a type exposes `CompareTo`, its default sorts before other distinct values and
compares equal to an equivalent default/empty value. Types without an ordering contract
do not acquire one. `ToString()` and implicit string conversions never return null.
Raw storage properties retain their existing representation and can still be null at
default; optional properties such as a missing port or charset still return null.

Default-safe hashing does not make a default `HttpHeaderKey` a valid header name.
`HttpHeaderCollection.Add` rejects its null `Value` with `ArgumentNullException`
before choosing inline or dictionary storage. Non-empty indexer insertion delegates
to `Add` and has the same validation. Empty and populated collections, including
capacity-backed and supplied-dictionary collections, therefore preserve the rejection
from 10.0.0-preview.1 without mutating their contents. The exception's `ParamName`
is now `key.Value` instead of the comparer's `obj`: code inspecting this diagnostic
observes a behavior change from preview.1 (decision 15). `HttpHeaderCollectionTests`
covers these paths; empty inline collections already rejected the key before this fix.

`HttpPath` treats default as an empty path for `Concat` and `StartsWith`: concatenating
it returns the other operand, it is a prefix of every path, and only an empty prefix
matches it. It remains unequal to the constructed root path. `HttpMediaType.Suffix`
returns an empty string when the subtype is absent. `HttpRequestTarget.ToString()`
returns an empty string when no raw target was stored. No constructor, validation,
public signature, generator declaration or non-default comparison rule changes.
Null guards introduce no allocation or validation on populated-value paths.

**Breaking behavior from 10.0.0-preview.1** (decision 15): default values that previously
threw during hashing, path operations or suffix access now produce the results above;
string formatting and conversion that returned null now return an empty string.
Default forwarding elements and lists now hash like their equal empty values, so
dictionary and hash-set lookups work across both representations.
Callers relying on those exceptions or null strings observe different behavior.
`HttpDefaultValueTests` covers every repaired core type, existing ordering where
available, equality/hash consistency and dictionary/hash-set round trips. Each per-type
regression fails with the implementation restored to the session's base commit.
