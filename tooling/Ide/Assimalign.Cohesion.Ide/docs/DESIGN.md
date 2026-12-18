# IDE tool contract design

## Intent and family map

The contract separates the assemblies compiled into the .NET 11 host from the controls
in Visual Studio and VS Code. A tool can add a tree, forms, results and query languages
using a fixed vocabulary. Both shells can render a new tool without a tool-specific
implementation. A new view kind requires coordination with both shells.

The host references the contract and its tools. The Visual Studio shell and each tool
reference the contract independently.

```mermaid
flowchart LR
    Host["Assimalign.Cohesion.Ide.Host"] --> Contract["Assimalign.Cohesion.Ide"]
    Host --> Db["Assimalign.Cohesion.Ide.Database"]
    Db --> Contract
    Host --> Web["Assimalign.Cohesion.Ide.Web"]
    Web --> Contract
    VS["Assimalign.Cohesion.VisualStudio"] --> Contract
```

| Project | Role |
| --- | --- |
| `Assimalign.Cohesion.Ide` | Owns tool interfaces, views, JSON payloads and framing. |
| `Assimalign.Cohesion.Ide.Host` | Owns one window's session, cancellation, request routing and retained rows. |
| `Assimalign.Cohesion.Ide.Database` | Owns Database settings, wire sessions and presentation of results. |
| `Assimalign.Cohesion.Ide.Web` | Browses local Web APIs and sends HTTP requests to their loopback listeners. |
| [`Assimalign.Cohesion.VisualStudio`](../../../../extensions/VisualStudio/Assimalign.Cohesion.VisualStudio/docs/DESIGN.md) | Renders host views and binds editor documents to opaque targets. |

All five projects are non-packable. The contract also targets .NET 10 for the Visual
Studio extension host. Both builds use the same generated wire metadata and framing.
The host composes tools explicitly so that the
native compiler can see every implementation. No tool registration or view uses
runtime assembly discovery.

## Wire boundary

Each frame carries one JSON-RPC 2.0 object. Write an ASCII `Content-Length` header
with the UTF-8 byte count, then two CRLF pairs and the JSON bytes. Readers ignore
`Content-Type` and other extension headers. The input limits are 8 KiB for the whole
header and 64 MiB for the body. This bounds allocation before parsing a declared
length. A clean EOF returns null. A partial frame, duplicate length, malformed
header or invalid UTF-8 fails the read. A caller may resume after an invalid UTF-8
body because the declared bytes have already been consumed. Buffer the input
stream across reads and serialize access to each output stream across whole frames.

`IdeJsonContext` generates System.Text.Json metadata for the full graph. Member names
are camel case. Optional nulls and the false defaults for `multiple` and `acceptsFiles`
are omitted. A shutdown result, the id of an error that
cannot be attributed to a request and a root change carry explicit nulls. An absent
request id denotes a notification. The envelope keeps ids and parameters as
`JsonElement` so the host can echo the original id and select typed parameters by
method. Settings and command arguments remain tool-owned JSON objects. This keeps
the contract independent of each tool's configuration schema.

The first request negotiates the integer contract version independently of product
versions. The wire contract remains at version 1 because requiring
`ITool.GetBranchAsync` and `ILanguageTool.ClassifyAsync` leaves the request and
response formats unchanged. A client with no saved settings can send this request.

```json
{"jsonrpc":"2.0","id":1,"method":"cohesion/initialize","params":{"contractVersion":1,"clientName":"editor","clientVersion":"1.0"}}
```

The host passes each tool its entry from `settings`, or an undefined element when
absent. Its response advertises the contract, host version and descriptors, including
each query tool's language list. A host with an `ILanguageTool` can advertise a
local endpoint path in `InitializeResult.LanguageServer`. The host omits the path
from JSON when no endpoint is available. The endpoint and the document binding
notifications are optional in version 1.

| Method | Parameters | Success |
| --- | --- | --- |
| `cohesion/tree/children` | `toolId`, optional `parent` | Ordered nodes |
| `cohesion/tree/branch` | `toolId`, optional `parent` | Ordered `children` and optional updated `parent` descriptor |
| `cohesion/panel/open` | `toolId`, `nodeId`, `actionId` | Panel |
| `cohesion/command/invoke` | `toolId`, `commandId`, `arguments`, optional `nodeId` and `panelId` | Optional panel, message, changed nodes and document instruction |
| `cohesion/document/bind` | `uri`, `toolId`, `language`, `targetNodeId` | Notification that adds or replaces a binding |
| `cohesion/document/unbind` | `uri` | Notification that removes a binding |
| `cohesion/language/classify` | `language`, `text`, optional `targetNodeId` | Ordered array of spans with `start`, `length` and `kind` |
| `cohesion/query/execute` | `language`, `text`, `targetNodeId`, optional `selectionStart`, `selectionEnd` and `continueOnError` | Panel |
| `cohesion/panel/rows` | `panelId`, `tableId`, `offset`, `count` | Rows, total count, `hasMore` and optional `nullCells` |
| `cohesion/panel/close` | `panelId` | Notification |
| `$/cancelRequest` | `id` | Notification |
| `cohesion/tree/changed` | `toolId`, `nodeId` | Host notification |
| `cohesion/progress` | `id`, `completed`, optional `total` and `text` | Host notification |
| `cohesion/shutdown` | None | Null after tool disposal |
| `cohesion/exit` | None | Notification |

Tools can report cumulative progress through the optional `IProgress<ToolProgress>`
argument to `ITool.InvokeAsync`. The host echoes the request id in `params.id` with
its original JSON type. A shell can display the short `text` beside a bar showing
`completed` out of `total`. File transfers count bytes. Without a total, show the
completed amount with an indeterminate indicator. The host sends at most one update
per 100 ms per request and delivers the last distinct update before the response.

## Tree expansion

Every `ITool` implements both tree requests. `GetChildrenAsync` returns the immediate
children in display order. `GetBranchAsync` returns a `TreeBranch` with those children
and any updated descriptor for the expanded node. A tool that has no parent update
returns `new TreeBranch(children)`. Both methods list the roots for a null parent.

## Query editor support

An `ILanguageTool` extends `IQueryTool`. Each language tool implements `AnalyzeAsync`,
`CompleteAsync`, `HoverAsync` and `ClassifyAsync`. All four methods receive a
`LanguageDocument` with the language id, complete text and optional bound node.
The host translates editor positions into zero-based UTF-16 offsets. A `TextRange`
has an exclusive end. Analysis returns syntax diagnostics. Completion can flag
an incomplete list. Hover returns a Markdown description and its range, or null
when there is no description. LSP types stay inside the host.

Both shells send the primary selection offsets on every Run. A caret has
`selectionStart == selectionEnd`. Database executes the complete script at a caret.
Web APIs runs the HTTP request at the caret, or each request touched by a nonempty
selection in document order. Clients without a position may omit both offsets.

`ClassifyAsync` returns a list of `LanguageToken` spans. The list is empty when
the snapshot has no tokens to color. Each span has a zero-based UTF-16 start and
a positive UTF-16 length. Spans are ordered, non-overlapping and may cross lines. Leave gaps
for unknown identifiers and punctuation. The ten `LanguageTokenKind` values serialize
as `keyword`, `function`, `type`, `property`, `parameter`, `variable`, `string`, `number`,
`comment` and `operator`. Shells choose colors. A tool can use cached names from
the bound target and should return lexical spans immediately for an unbound file.

Send binding notifications over the original tool stream whenever the editor map
changes. On a move, unbind the old URI and bind the new one. Closing a document
or clearing a session removes its binding. A language client can reconnect to the
same endpoint and reopen its documents while the host retains the bindings. A host
restart starts an empty map. Execution still supplies its own explicit target.

## Presentation and ownership

The optional `ToolPanel.ModelIcon` carries a model icon id for the panel heading
and tab. A table or row page can include `nullCells` to identify actual database
nulls among the display strings. Each zero-based index is the row within that page
times the column count plus the column index. Omit both fields when absent.

`ToolView` declares the `kind` discriminator. The concrete node and open-document
contracts register their own discriminator too, since they also travel in typed
responses outside a panel. A panel groups views under an identifier and title.
Panel ids must be unique across all tools in a window because paging and close
requests identify the panel without a tool id. Database and Web APIs generate GUIDs.
Reusing an id replaces that panel's contents.

- `node` supplies a stable opaque identifier, label, optional description, context,
  expandability, actions and optional ordered `properties`. The details area shows
  Name, Type and the properties in order, followed by the description. The description
  also supplies the short text beside the tree label. Omit null descriptions and
  properties from JSON. An item with `reloadOnExpand` uses `cohesion/tree/branch`
  on each expansion. A matching parent in that response can update its description
  and properties. Use `isDefault` for the default action. An action with
  `invokesCommand` calls the command method with an arguments object, empty when
  appropriate. Other actions request a panel. When an action advertises
  `acceptsFiles`, a shell with file drop support invokes it with `paths` containing
  the dropped absolute local paths. The shell maps the semantic icons
  `database`, `table`, `view`, `folder`, `collection`, `graph`, `key`, `container`,
  `blob`, `connection`, `local`, `running`, `refresh`, `info`, `lock`, `model.sql`,
  `model.documents`, `model.graph`, `model.keyvalue`, `model.blob`, `column`, `column.key`,
  `key.primary`, `key.foreign`, `key.unique`, `index`, `constraint`, `sequence`,
  `function`, `type`, `label`, `relationship`, `system` and `upload` to local artwork.
  Icon ids are open strings so the shell can choose a fallback for an unfamiliar icon.
- `table` uses display strings and ordered columns with `left`, `center` or `right`
  alignment. A tool can stop formatting after 10,000 rows and report the original
  count. The host sends the first 200 rows and pages the retained remainder by
  zero-based offset. Use `hasMore` to stop, since a truncation warning can accompany
  a larger total. Close the panel to release it.
- `properties` supplies ordered name and value pairs.
- `text` (`TextView`) carries literal `text` and an optional `language` identifier.
  Display it read-only in a scrollable monospace control. A response body is
  untrusted text, including when it contains HTML or XAML.
- `form` supplies `text`, `multiline`, `password`, `number`, `boolean`, `choice` or `filePath`
  controls. The shell submits the values under their field ids to the advertised
  command, preserving the originating node and panel. A field's optional `hint`
  provides input guidance and stays out of the submitted values.
- `fileTransfer` asks the shell to pick an `upload` source or `download` destination.
  Repeat `commandId` with the original arguments and the selected absolute local
  `path`. For an upload with `multiple: true`, enable multi-select and send a JSON
  array of absolute paths under `paths`. Preserve the original node id and optional panel id.
- `choice` asks the shell to show `message` in a modal question. Each of the ordered
  `choices` supplies a `label` for the button and a `value` to send. A shell may
  make the first choice the default, so tools list the safest answer first. On selection,
  repeat `commandId` with the original arguments and put the selected value under
  the supplied `field`. The shell adds a Cancel button. Dismissing a picker or a
  question ends that interaction without a follow-up command.
- `openDocument` binds initial text to a language and target node. The shell assigns
  the language on open. The contract claims no file extension.
- `messages` carries status, timings, affected counts and diagnostic locations.
  Each item has severity `info`, `warning` or `error`.
  Selections and message ranges use zero-based, half-open UTF-16 offsets in the
  complete text, preserving the original line endings. Supply both selection bounds
  or omit both.

Severity, alignment, field kind and transfer direction are enums. Deserialization
accepts only the exact wire spellings above.

Node and action identifiers use ordinal comparison and reject blank input through
generated value objects. A default identifier is invalid. Commands return affected
parents in `changedNodes`. For other changes, `WatchChangesAsync` yields a parent
id or null to refresh the whole tree. The latter sends an explicit null `nodeId`.

## Failures and extension points

JSON-RPC parse, invalid request, unknown method, invalid parameters and internal
errors use the standard codes. Tools throw `ToolException` to preserve a protocol
code and user-facing diagnostic. The host codes are -32002 for uninitialized,
-32003 for contract mismatch, -32004 for unknown tool, -32005 for unknown node
and -32800 for cancellation. Execution diagnostics belong in the results panel so
that successful earlier statements remain visible.

To add a tool, implement the interfaces, assign a unique id and language ids,
and register the instance at [host composition](../../Assimalign.Cohesion.Ide.Host/src/Internal/Program.cs).
Observe the supplied cancellation tokens and dispose session resources in
`DisposeAsync`. The [host design](../../Assimalign.Cohesion.Ide.Host/docs/DESIGN.md)
describes request ordering and shutdown.

The Database tool uses the same contract for **Running locally** and manual **Connections**.
Changes to [local development files](../../Assimalign.Cohesion.Ide.Database/docs/DESIGN.md#running-locally)
refresh the `local` node. The Visual Studio shell reads tool settings at initialization.
Interactive connections last until shutdown. Credential storage remains outside this contract.
Additional wire listing verbs remain deferred.
