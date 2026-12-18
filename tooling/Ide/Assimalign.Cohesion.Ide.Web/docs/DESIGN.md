# Web APIs tool design

The host owns one `WebTool` per IDE window. Both shells receive the same tree,
editable request text and response views. The Web application already describes its
listeners and routes in [web.json](../../../../assets/schemas/development.web.schema.json).
This lets a program with no API description offer a useful first request.

The sequence shows how the tool chooses a catalog and sends it to the shell.

```mermaid
sequenceDiagram
    participant File as Web host folder
    participant Tool as WebTool
    participant App as Local Web app
    participant Shell as IDE shell
    Shell->>Tool: Expand Running locally
    File-->>Tool: Process and file list from manifest.json
    Tool->>Tool: Check process and file list
    File-->>Tool: web.json with endpoints and routes
    Tool-->>Shell: Application nodes
    Shell->>Tool: Expand application or document
    alt OpenAPI advertised
        Tool->>App: GET document
        App-->>Tool: JSON, YAML or failure
        alt Parsed
            Tool-->>Shell: Operations by first tag
        else Fetch or parse failed
            Tool-->>Shell: Error followed by route groups
        end
    else Routes only
        Tool-->>Shell: Routes by first path segment
    end
    Shell->>Tool: Run bound request
    Tool->>App: HTTP request
    App-->>Tool: HTTP response
    Tool-->>Shell: Properties, headers, text and messages
```

## Dependencies and lifetime

| Component | Responsibility |
| --- | --- |
| `Assimalign.Cohesion.Ide.Host` | Registers the tool after Database and routes the `http` language. |
| `Assimalign.Cohesion.Ide` | Defines the tree, command, query, language and view contracts. |
| `Assimalign.Cohesion.Hosting` shared `DevelopmentFiles` | Reads manifests, checks PID and UTC start time and bounds file reads. |
| `Assimalign.Cohesion.Web.Hosting` shared `WebDevelopmentFiles` | Decodes and compares Web snapshots. |
| `Assimalign.Cohesion.OpenApi.Serialization` | Parses JSON and YAML documents into the same model. |
| `Assimalign.Cohesion.Ide.Web` | Builds the catalog, prepares requests and presents HTTP results. |

The tool has no Web server dependency. Only the non-packable test fixture references
the Web runtime. The host can publish with NativeAOT because registration is explicit,
the IDE contract generates its JSON metadata and examples use the OpenAPI node
types and `Utf8JsonWriter`.

Expanding **Running locally** scans host folders under `~/.cohesion/run/` and starts a
two-second timer. **Refresh** scans immediately. The contract has no collapse event.
Polling continues until the host disposes the tool. A scan reads the
[manifest](../../../../assets/schemas/development.manifest.schema.json) and opens `web.json`
only if listed and the PID and UTC start time still identify a live process. The shared
[reader](../../../../libraries/Hosting/Assimalign.Cohesion.Hosting/docs/DESIGN.md#development-files)
rejects links and, on Unix, files writable by the group or others. The tool skips stale
or incomplete folders and retries on later scans. Only publishers sweep stale folders.
Changes in membership or decoded content notify the `local` parent. Formatting, unknown
properties and unrelated files leave loaded catalogs intact.

`WebTool.GetBranchAsync` calls `GetChildrenAsync` with the same parent and
cancellation token. Expanding a Web node changes only its children, so the tool
returns `new TreeBranch(children)` and leaves the parent descriptor unchanged.

## Application identity across restarts

Database binds to a specific process because switching database instances can
change the data a query operates on. Web developers routinely restart the same
program after an edit, often through `dotnet watch`. A request document therefore
binds to the Web application name and host sequence. The PID and process
start time still establish liveness.

The base id is `web:<escaped application>`, using the full name in the manifest.
A folder ending in `.web.<n>` adds `:<n>`. The colon separates the sequence
from names containing dots. For example, sequence 2 of `Orders` has id
`web:Orders:2`, while an application named `Orders.2` has id `web:Orders.2`.
Within each base id, the earliest live process keeps that id. Other instances
add `:instance:2`, `:instance:3` and so on in ascending UTC start time, with
ties broken by numeric PID and then ordinal folder path. Each scan ranks the live
instances again. If the oldest exits, the next oldest takes the base id.

Run and path completion rescan before resolving the bound id, so both see a new
listener even before the next poll. A change of PID, start time, endpoint, route
or other recognized manifest or Web field replaces the program, drops its loaded catalogs and
notifies `local`. Group and leaf ids still derive from the application id. During
the gap between processes, Run reports an unknown node and completion offers
no paths. Once the application returns, relative requests use its current port.
An absolute URL must still match a current endpoint. The tool never treats an
editor-supplied id as a file path or an address.

## Choosing the catalog

An application without a document groups routes by the first path segment, using
`/` for the root. An empty method list displays as `ANY`. A truncation flag adds a
notice after the groups at the 4,096-route limit. A single document loads on each
application expansion. With several documents, each document node loads on its
own expansion. Each GET has a ten-second deadline and an 8 MiB buffer limit.
Failures identify the document and reason and leave the route actions usable.

Operations use their first tag or `default`. An operation parameter overrides a
path parameter of the same name and location. Component references stay within
the current document. The tool ignores server overrides and external references.
Request templates strip route constraints, declare path variables and fill in
available examples. Path variable examples stay on one line. The first route
method wins, with GET for `ANY`. A JSON request gets `Content-Type: application/json`
and an indented schema example with LF line endings, or `{}`.

## Documents and execution

`HttpDocument` retains original line endings and UTF-16 offsets. A line starting
with `###` begins the next block. Lines starting with `#` or `//` are comments.
Document variables use `@name = value`. The tool substitutes `{{name}}` once in
targets, headers and bodies. Empty and undefined variables produce errors.
The request line takes an optional method (GET by default), a path or absolute
URL and an optional `HTTP/1.1` or `HTTP/2`. A blank line ends the headers.
The body keeps its internal line breaks and drops trailing blank lines.

Equal bounds select the block at the caret, including the final position at EOF.
With no editor position the first request runs. A nonempty half-open selection
runs each block it intersects, in order. A parse or destination error stops the
run. Only transport failures honor `ContinueOnError`. HTTP error statuses are
ordinary results. Cancellation propagates to the host. Error messages carry the
request's range and omit request headers and raw transport exception messages.

The editor uses the same lines for method, URL, header, variable, separator and
comment colors. Completion reads methods, common header names, declared variables
and the bound program's last loaded paths. Before loading a catalog it offers the
file's route patterns. Completion performs no network I/O. Hover and live
diagnostics return empty results.

## HTTP boundary and display

Paths use the first advertised loopback HTTP listener, then HTTPS. Absolute URLs
must match scheme, host and port. The tool pins `localhost` to the listed
`127.0.0.1` or `::1` address. It rejects network-path references and non-loopback
addresses. Both document fetches and user requests use this rule. Each exchange
owns a `SocketsHttpHandler` with proxies, cookies, automatic redirects and
decompression disabled. A loopback certificate with a name mismatch or untrusted
chain produces a warning. Other certificate failures stop the exchange.

The 100-second request deadline covers response streaming. The tool counts the
body bytes, keeps at most the first 1 MiB for text, and limits expanded display
text too. It decodes by charset with a UTF-8 default, indents complete JSON,
and summarizes binary bodies by size and media type. `PropertiesView` carries
the status and timing, `TableView` carries the response and content headers, and
`TextView` carries literal body text. The host retains header pages as usual.
There is no history, response file storage, credential management, environment
file evaluation, file inclusion or dynamic variable evaluation.
