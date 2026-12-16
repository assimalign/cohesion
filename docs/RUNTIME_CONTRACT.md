# Cohesion Runtime Contract

This is the language-neutral environment contract between a Cohesion platform and the programs
it runs. Until the first public release, a variable's name and meaning change on their merits:
a change updates `AppEnvironment.Variables`, every platform and this table together, and keeps no
old name beside the new one.
.NET consumers take the names from `AppEnvironment.Variables` in Core
(namespace `Assimalign.Cohesion`), the contract's only .NET home for every variable below and the
name builders, and read values through `AppEnvironment`'s readers (`GetValue`, `TryGetPort`,
`TryGetUri`, `TryGetEndpoint`, `TryGetDependency`, `TryGetMount`); non-.NET workloads use this
table directly. The typed .NET endpoint readers return `System.Uri`, and Core's
`System.UriExtensions` supplies endpoint validation, construction, parsing, and canonical
formatting without introducing a Cohesion-specific address type (R9 and R6 in the
[developer-experience design](DEVELOPER_EXPERIENCE_DESIGN.md)).

The variables are what a platform tells a workload. An out-of-process platform delivers them as
process environment variables (Kubernetes: the pod template's environment). The in-process
platform delivers the same keys through an ambient context: the `AppEnvironmentScope` (Core) that
the host enters on the thread where it runs each resource's program.
Inside it, `AppEnvironment` reads the scope's values, a contract variable the scope
does not set reads as unset, and a host run stops on the scope's shutdown signal instead of the
process's. A program resolves its environment name as
`COHESION_ENVIRONMENT ?? DOTNET_ENVIRONMENT ?? "Production"`.

The kernel agent treats the program as managed when `COHESION_CONTROL_PLANE_ENDPOINT` is set.
When it is unset, the program runs unmanaged.

## Variable contract

"Reserved" marks a variable defined for future use.

| Variable | Value shape | When set |
| --- | --- | --- |
| `COHESION_APPLICATION` | Application name | On each program the platform starts for the application |
| `COHESION_RESOURCE` | Full resource identifier | On each program the platform starts for the resource |
| `COHESION_PLATFORM` | Platform name, such as `inprocess` or `kubernetes` | On each program the platform starts |
| `COHESION_TIER` | Name of the program's tier within the resource | When starting a tier |
| `COHESION_REVISION` | Identifier of the tier revision running this program | When starting a tier revision |
| `COHESION_ENVIRONMENT` | Environment name. `Local` identifies a developer machine and `Development` is deployable | Optional override. Falls back to `DOTNET_ENVIRONMENT`, then `Production` |
| `COHESION_CONTENT_ROOT` | Absolute directory path | Reserved for a platform-assigned content root |
| `COHESION_TIER_<TIER>_<NAME>` | A value associated with a named tier, such as placement or a connection URL | When the platform supplies a named value for that tier |
| `COHESION_TIER_<TIER>_SETTING__<KEY>` | A setting for a named tier | For each setting delivered to that tier |
| `COHESION_ENDPOINT_<EP>_HOST` | Bind host or IP address | For every endpoint the platform assigns |
| `COHESION_ENDPOINT_<EP>_PORT` | Decimal port, 1–65535 | With the matching host |
| `COHESION_ENDPOINT_<EP>_SCHEME` | URI scheme | With the matching host |
| `COHESION_ENDPOINT_<EP>_PUBLIC_URL` | Absolute URI | When an endpoint has an externally advertised URL |
| `COHESION_DEPENDENCY_<RES>_<EP>_URL` | Absolute observed endpoint URI | When a dependency's endpoint is supplied to the program |
| `COHESION_DEPENDENCY_<RES>_<EP>_HOST` | Observed host or IP address | Reserved, with the matching dependency URL |
| `COHESION_DEPENDENCY_<RES>_<EP>_PORT` | Decimal port, 1-65535 | Reserved, with the matching dependency URL |
| `COHESION_DEPENDENCY_<RES>_<EP>_SCHEME` | URI scheme | Reserved, with the matching dependency URL |
| `COHESION_MOUNT_<M>_PATH` | Absolute mounted path | When the platform supplies a declared mount |
| `COHESION_CONFIG__<Section>__<Key>` | Configuration value. `__` maps to `:` | For each application setting supplied to the program (`Orders:Url` → `COHESION_CONFIG__Orders__Url`) |
| `COHESION_BOOTSTRAP_TOKEN_PATH` | Path to a file containing a bearer credential | When the kernel agent reads a file-backed credential to authenticate to the control plane |
| `COHESION_TRUST_BUNDLE_PATH` | Path to a PEM bundle containing only trust-anchor certificates | When the kernel agent needs platform-supplied trust anchors for its control-plane connection |
| `COHESION_STOP_EVENT` | Windows named-event identifier | Reserved: a stop channel for a Windows out-of-process instance |
| `COHESION_TELEMETRY_ENDPOINT` | Absolute OTLP collector URI | Reserved |
| `COHESION_TELEMETRY_PROTOCOL` | `otlp-grpc` or `otlp-http` | Reserved, with the telemetry endpoint |
| `COHESION_TELEMETRY_HEADERS_PATH` | Path to an OTLP headers file | Reserved, with the telemetry endpoint |
| `COHESION_LOG_FORMAT` | `json`; unset means ordinary stdout/stderr text | Reserved |
| `COHESION_CONTROL_PLANE_ENDPOINT` | Control-plane address the kernel agent connects to | On managed programs |

## Name construction

`<EP>`, `<RES>`, `<M>`, `<TIER>`, `<NAME>`, and each tier settings key component use the same
ordinal upper-snake rule. ASCII `a`-`z` becomes
`A`-`Z`, ASCII `A`-`Z` and `0`-`9` are retained, and every other character becomes one
underscore. Each separator contributes its own underscore, so `orders--db` becomes `ORDERS__DB`.

`TierVariable(string tier, string name)` builds names such as `COHESION_TIER_STORE_PLACEMENT`
and `COHESION_TIER_STORE_SQL_URL`. `TierSetting(string tier, string key)` accepts a key with
colon-delimited components and joins the normalized components with double underscores.
For example, `TierSetting("store", "Storage:CacheSize")` returns
`COHESION_TIER_STORE_SETTING__STORAGE__CACHESIZE`.

The application configuration bridge preserves declared casing. It maps double underscores to colons.

## Endpoint URI shape

Endpoint URLs supplied through the contract use the canonical Cohesion form
`scheme://host:port[/path]`. The URI is absolute, the host is present, the
port is explicit and between 1 and 65535, and user information, query strings, and fragments are
not allowed. The root path has no trailing slash. A non-root path is percent-encoded.
.NET contract writers use `Uri.ToEndpointString()` for this form.

Core readers validate this shape through `Uri.TryParseEndpoint` and return `System.Uri`. Code that
passes the host to a socket API uses `Uri.IdnHost`, which removes IPv6 brackets and converts an
internationalized domain name to its ASCII-compatible form.

## Contract notes

- The platform supplies endpoint assignments. The program's hosting layer decides how to apply them.
- The platform resolves settings and delivers their values to the program.
