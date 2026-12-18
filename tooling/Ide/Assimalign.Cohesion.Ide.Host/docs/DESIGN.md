# Tool host design

## Intent and family map

Visual Studio and VS Code can start an executable even though neither can load the
tooling runtime in process. Each window has a private session, so two windows can open
different databases and reuse request or panel identifiers independently. The executable
is built for NativeAOT. The extension supplies standard streams and receives descriptions
of what to draw.

The host references the tool implementations and their common contract.

```mermaid
flowchart LR
    Host["IDE host"] --> Contract["IDE contract"]
    Host --> Database["Database tool"]
    Database --> Contract
    Host --> Web["Web APIs tool"]
    Web --> Contract
```

| Project | Responsibility |
| --- | --- |
| `Assimalign.Cohesion.Ide.Host` | Composes tools, owns one session and serializes outgoing frames. |
| `Assimalign.Cohesion.Ide` | Defines tool APIs, views, generated JSON metadata and framing. |
| `Assimalign.Cohesion.Ide.Database` | Implements the Database tool using wire clients and language packages. |
| `Assimalign.Cohesion.Ide.Web` | Provides Web API discovery, HTTP editing and execution. |

`Program` registers `DatabaseTool` (`cohesion.database`) first and `WebTool`
(`cohesion.web`) second. The shells use that order for their tool picker.
Web APIs advertises `http`, which routes execution, completion and classification
to the same Web tool instance. A new tool supplies an `ITool`,
a unique tool id and, for an `IQueryTool`, unique language ids. Reference its project
and add an instance to the list. The registry routes queries by the advertised language.
The host uses source-generated JSON metadata and reads its fixed assembly informational
version, with SDK build metadata stripped. This keeps the reachable tool set visible to
the native compiler without runtime discovery.

## Session lifetime

The session moves through negotiation, active use and shutdown. End of input or exit
can also start cleanup before an orderly shutdown.

```mermaid
stateDiagram-v2
    [*] --> Waiting
    Waiting --> Active : initialize
    Active --> Draining : shutdown
    Draining --> Stopped : tools disposed
    Stopped --> [*] : exit or EOF
    Waiting --> [*] : exit or EOF
    Active --> [*] : exit or EOF
```

The first request supplies `contractVersion`, `clientName`, `clientVersion` and optional
`settings` keyed by tool id. The host checks the version before calling `Configure`.
A refusal allows a corrected initialization. Once the host queues the successful
reply with the host version and tool descriptors, each tool gets one subscription.
`WatchChangesAsync` produces parents to refresh. A null entry sends an explicit JSON
null for `nodeId` to refresh the whole tree. The host ignores uninitialized node ids.

The registry dispatches the two version 1 tree requests to separate methods that
every `ITool` implements. `cohesion/tree/children` calls `GetChildrenAsync` and
returns an array. `cohesion/tree/branch` calls `GetBranchAsync` and returns an
object with a `children` array. The host omits `parent` when the tool supplies
no updated descriptor.

Requests run independently. The input loop registers a cancellation source for each
outstanding id before dispatch so that even a tool doing synchronous work cannot block
reading `$/cancelRequest`. Numeric and string ids are distinct. Cancellation stops the
operation while leaving the response path open. The protocol loop handles lifecycle
requests and close notifications in receive order. Callers wait for a panel response
before requesting rows or closing it.

`cohesion/shutdown` cancels all requests and subscriptions, waits for completion, clears
results and disposes each tool before replying with JSON null. A stopped session refuses
further requests. The `cohesion/exit` notification or end of stdin terminates the loop.
The same teardown runs once on an abrupt disconnect. Tools must observe cancellation
because cleanup waits for them to finish before disposing shared resources.

## Language server

After tool configuration, a host with a language tool opens a second stream endpoint
and includes its path in the initialize reply. If creation fails, the host logs one
line to stderr and omits the endpoint. The tree and Run Query remain available.
Standard streams continue to carry only the tool protocol. The LSP connection uses the same byte-counted `RpcFraming`
and JSON-RPC envelopes with a private, source-generated `LanguageJsonContext`.

The shell sends bindings over stdio. The language server looks up the binding
for each request and uses the tool instance that also handles Run Query.

```mermaid
sequenceDiagram
    participant Shell
    participant Host
    participant Tool
    Shell->>Host: cohesion/initialize on stdio
    Host-->>Shell: Tools and local endpoint
    Shell->>Host: LSP initialize on the local stream
    Host-->>Shell: Capabilities
    Shell->>Host: cohesion/document/bind on stdio
    Shell->>Host: LSP didOpen and completion
    Host->>Tool: CompleteAsync with snapshot and target
    Tool-->>Host: Candidates from the shared catalog
    Host-->>Shell: LSP completion list
```

Windows uses one asynchronous named pipe instance with `CurrentUserOnly`. Unix uses
a socket in a private directory created with mode 0700 under `/tmp`. The short path
fits the macOS socket address limit. Each pipe or socket name has 128 random bits.
Another ordinary user cannot traverse the directory or open the pipe. The boundary
is the OS account, so another process running as that account could use an idle
endpoint if it learned the path. The Unix listener closes on accept and binds again
after disconnect. Windows disconnects the instance before accepting another client.
If disconnect fails, the host disposes that instance and recreates the same named pipe.
Shutdown, EOF and process exit release the endpoint. Unix also handles SIGINT, SIGHUP
and SIGTERM because a native host can terminate without a managed exit event.

The host keeps document bindings across language client restarts. File keys use
normalized local paths and ignore case on Windows. Other URI schemes compare exactly.
A binding selects the tool, language and target. Without one the host checks the
`.csql`, `.coql`, `.cgql` and `.chttp` suffixes before trying the client language id.

An LSP session negotiates UTF-16 positions, full synchronization with open and close,
completion triggered by `.` or `:`, hover and semantic tokens. Open and change replace an immutable
snapshot and start a 300 ms delay. Another edit cancels the old work. Analysis
publishes the current version's complete diagnostic list. Close clears that URI.
The request loop keeps reading cancellations while language requests run, and a
single writer serializes frames. Unknown requests receive MethodNotFound. Save,
initialized and unknown notifications need no reply. Shutdown drains workers before
replying and exit ends only this client connection. A malformed length also closes
only this stream, leaving a fresh client free to reconnect.

Both `textDocument/semanticTokens/full` and `textDocument/semanticTokens/range`
call the language tool's required `ClassifyAsync` method using the same snapshot,
binding and cancellation path as hover. The legend lists
the standard token names in `LanguageTokenKind` order with no modifiers.
`DocumentLines.Encode` clips to a requested range, splits multiline tokens at CR,
LF or CRLF and skips empty pieces. Each five-integer record holds the line delta,
start delta on the same line or absolute column on a new line, UTF-16 length,
legend index and zero modifier bits. The first delta starts at the document origin.

The stdio request `cohesion/language/classify` calls the same `ClassifyAsync` by
language id. The caller supplies the text and optional target node directly and
receives absolute spans, or an empty array when the tool returns no tokens.
This lets a Visual Studio tagger classify a specific editor snapshot independently
of the LSP connection.

## Transport and results

After opening the raw standard output stream, `Program` redirects `Console.Out` to
standard error so incidental console writes cannot corrupt the frame stream.
Only one writer drains the bounded queue of 16 outgoing frames. Concurrent responses
and notifications cannot interleave bytes. The queue applies backpressure when an IDE
is slow to read. Diagnostics go to stderr. The server leaves both caller-owned streams
open, allowing tests to run the same loop over pipes.

Each request has its own progress reporter. A command can report cumulative work,
an optional total and short text. The host sends `cohesion/progress` with the
original request id in `params.id`. It keeps the latest value during bursts or
when the queue is full. Notifications for one request are spaced at least 100 ms
apart. On completion the host closes the reporter and, if the latest value differs
from the last one sent, waits out the interval and queues it before the response.
This ordering also applies to failures and cancellation. Late reports are ignored.

A command can respond to cancellation with an ordinary result, including a message and a
refreshed panel. The host retains that panel and sends the result with the original request id.
The same dispatch path carries file-picker and choice instructions as ordinary panel views.

Panel opens, command results and query results all pass through one store. A replacement
panel replaces its full table set. Tool implementations choose session-unique panel ids
and unique table ids within a panel. Each table contributes at most 10,000 rows to the
store. The initial reply includes at most 200 rows, and a warning joins the messages
when the total exceeds the retained count. The total reports the original result size.
`hasMore` refers to the rows still available to page through. The store filters
optional `nullCells` indices to each retained slice and rebases them to the first
cell of the page, omitting the field on pages without nulls.

`cohesion/panel/rows` takes a zero-based offset and positive count. A request past the
retained end returns no rows. `cohesion/panel/close` forgets the panel. The store
keeps the 32 most recently retained panels with tables. Replacing a panel renews
its position, while reading pages leaves the order unchanged. A new panel beyond
the limit evicts the least recently retained one. A page request for an evicted
panel returns the same unknown-table error as a request for a closed panel.

## Errors and scope

Malformed JSON or UTF-8 yields a parse error. An invalid length also ends the session
because the next frame boundary is unknown. Invalid requests, methods and parameters
use standard JSON-RPC errors. A `ToolException` keeps its protocol code. Other tool
failures yield an internal error with the exception message. Watcher or disposal
failures go to stderr so the remaining tools can still finish. Notifications have
no response.

The Database tool supplies **Running locally** and **Connections** through the same
tree requests. It owns [development file discovery](../../Assimalign.Cohesion.Ide.Database/docs/DESIGN.md#running-locally)
and sends changes for `local` through the window's existing subscription.
The [Visual Studio shell](../../../../extensions/VisualStudio/Assimalign.Cohesion.VisualStudio/docs/DESIGN.md)
selects a native host by OS architecture and forwards settings once per session.
Credential storage and additional wire listing verbs remain deferred. The shells register file extensions.
