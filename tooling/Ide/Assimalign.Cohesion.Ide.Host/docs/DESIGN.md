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
```

| Project | Responsibility |
| --- | --- |
| `Assimalign.Cohesion.Ide.Host` | Composes tools, owns one session and serializes outgoing frames. |
| `Assimalign.Cohesion.Ide` | Defines tool APIs, views, generated JSON metadata and framing. |
| `Assimalign.Cohesion.Ide.Database` | Implements the Database tool using wire clients and language packages. |

`Program` builds the list by hand in sidebar order. A new tool supplies an `ITool`,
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

Panel opens, command results and query results all pass through one store. A replacement
panel replaces its full table set. Tool implementations choose session-unique panel ids
and unique table ids within a panel. Each table contributes at most 10,000 rows to the
store. The initial reply includes at most 200 rows, and a warning joins the messages
when the total exceeds the retained count. The total reports the original result size.
`hasMore` refers to the rows still available to page through.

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
tree requests. It owns [connection file discovery](../../Assimalign.Cohesion.Ide.Database/docs/DESIGN.md#running-locally)
and sends changes for `local` through the window's existing subscription.
The [Visual Studio shell](../../../../extensions/VisualStudio/Assimalign.Cohesion.VisualStudio/docs/DESIGN.md)
selects a native host by OS architecture and forwards settings once per session.
Credential storage remains deferred. The language server and additional wire listing verbs belong to
phase 5. The tool host does not claim file extensions.
