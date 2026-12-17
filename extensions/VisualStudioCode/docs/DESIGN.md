# VS Code shell design

## Boundary

The extension process owns VS Code state. Each window launches one copy of the
[native host](../../../tooling/Ide/Assimalign.Cohesion.Ide.Host/docs/DESIGN.md).
A workspace extension runs beside that host, including under SSH, WSL and containers.
Only the host discovers programs, connects to services and interprets commands.

The shell consumes the contract's wire vocabulary and starts the host that implements it.

```mermaid
flowchart LR
    Shell["cohesion-vscode"] -->|"stdio"| Host["Assimalign.Cohesion.Ide.Host"]
    Shell -->|"local LSP stream"| Host
    Shell -->|"wire types"| Contract["Assimalign.Cohesion.Ide"]
    Host --> Contract
    Host --> Tool["Assimalign.Cohesion.Ide.Database"]
    Tool --> Contract
    Host --> Web["Assimalign.Cohesion.Ide.Web"]
    Web --> Contract
```

| Component | Responsibility |
| --- | --- |
| `cohesion-vscode` | Editor bindings, UI, file pickers, process lifetime and tool settings. |
| `Assimalign.Cohesion.Ide` | [Version 1 protocol](../../../tooling/Ide/Assimalign.Cohesion.Ide/docs/DESIGN.md), with framing in `src/host/framing.ts` and view shapes in `src/host/protocol.ts`. |
| `Assimalign.Cohesion.Ide.Host` | Tool composition, routing, cancellation and retained rows. |
| `Assimalign.Cohesion.Ide.Database` | [Database discovery, sessions and queries](../../../tooling/Ide/Assimalign.Cohesion.Ide.Database/docs/DESIGN.md). |
| `Assimalign.Cohesion.Ide.Web` | [Local API discovery, OpenAPI operations and HTTP requests](../../../tooling/Ide/Assimalign.Cohesion.Ide.Web/docs/DESIGN.md). |

Register a tool using the existing views in the host. Title, actions, form submissions,
node IDs and language routing all come from the session. Adding a view kind requires
coordinating both shells with the contract. VS Code also needs static contributions
for new editor languages.

## Source layout

- `src/` holds extension activation, session coordination, and file pickers.
- `src/host/` holds the RPC client, message framing, and protocol types.
- `src/tree/` shapes tree items, maps actions, and tracks branches.
- `src/language/` connects the language client to the host's private stream.
- `src/query/` handles query editors, document targets, and submitted ranges.
- `src/views/` coordinates webviews, form validation, and result panels.
- `src/web/` renders webview content and holds its styles and message types.

## Lifetime and transport

Opening the tree, opening a query document or running **Start Host** starts the child. Concurrent users await the same initialization.
The extension reads `cohesion.toolSettings` once per start and sends the object in
`cohesion/initialize`. A trusted F5 window can use the machine's absolute
`cohesion.hostPath`. An installed extension always loads the bundled executable.
Restricted Mode also excludes workspace overrides for tool settings.

The session waits for version negotiation before it accepts UI commands.

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Starting : show tree
    Starting --> Active : contract version 1
    Starting --> Failed : startup error
    Active --> Failed : disconnect
    Failed --> Starting : restart
    Active --> Stopping : restart or deactivate
    Stopping --> Starting : restart
    Stopping --> [*] : exit or timeout
```

Each request gets a numeric ID. A complete UTF-8 frame is written in one stream
operation, so cancellation queues `$/cancelRequest` after the request. A caller that
abandons a request removes it from the pending map immediately. Cancelling command progress keeps the
command entry until the response so the shell can show the final message and replace
the list. The reader limits headers to 8 KiB and bodies to 64 MiB, checks UTF-8 and
accepts split or coalesced frames. Progress belongs to the original request and
converts cumulative counts to VS Code percentage increments when a total exists.

The Cohesion output channel receives stderr. An unexpected disconnect rejects
outstanding requests and offers Restart with the last 50 lines. Restart clears
results, forms, bindings and diagnostics and waits for the old process to stop.
Shutdown requests `cohesion/shutdown`, sends `cohesion/exit` after the reply and
kills a surviving child after three seconds. Each asynchronous callback checks its
session or model before applying a response.

## Language client

When initialization returns `languageServer`, the bundled `vscode-languageclient`
opens that path with Node's `net.connect`. The socket supplies both streams. The
client selects Cohesion SQL, OQL, GQL and HTTP on file and untitled documents and logs
to the Cohesion output channel. Stop and restart dispose the old client. A new host
provides a fresh endpoint. The editor map sends tool-channel bind and unbind
notifications with the exact `Uri.toString()` value, including moves and clears.

The three database TextMate grammars provide initial colors for literals, comments, parameters,
operators, functions and keywords. Database tool tests compare the keyword and
function patterns with the lexer profiles and contextual vocabulary. Once the
client connects, VS Code requests full or range semantic tokens for all four
languages. Web APIs opens `cohesion-http` (`.chttp`) editors with `#` line comments.
The host provides HTTP completion and classification. HTTP diagnostics arrive on Run.
The standard ten token types let the active theme choose colors
for aliases, catalog names and lexical spans. Language-specific TextMate fallbacks
distinguish query bindings and input parameters from properties when a theme
has no explicit semantic rule. The extension does not override
the user's semantic highlighting preference.

Syntax errors come from the language server. Run Query retains its separate
diagnostic collection for execution errors and warnings. When either producer
finishes, matching ranges and messages (including a parser code prefix) leave
only the language server copy in Problems. Edits clear stale execution diagnostics.
All Run Query messages remain available in Results.

## Presentation

- A native tree caches requested branches by opaque ID. A host change or a command's
  `changedNodes` invalidates the affected descendants. A null parent invalidates
  the whole tree. Stable item IDs let VS Code preserve expansion. Selection feeds
  Details, which shows Name and Type, ordered properties and the description.
  The `system` icon uses the gear codicon for Graph catalog statements. System
  folders use the standard folder codicon.
  Values wrap and can be selected and copied. Collapsing a reloadable item clears its
  branch cache. The next expansion can update the item's description and Details.
  A static context command opens a
  Quick Pick of host actions. The inline
  button uses `isDefault` and `invokesCommand` selects the RPC method.
  The tree drop controller accepts `text/uri-list` and OS file items. In a local
  window it invokes the target's `acceptsFiles` action with the absolute paths
  from local `file:` URIs. The tool validates the whole set, including folders.
- A named untitled document uses a sanitized label and a window counter. The
  extension checks for conflicting files and editors. Its in-memory target includes
  tool, language and node. Ordinary Save matches the associated file URI while the
  untitled editor is still open. Rename events can move a binding. An arbitrary
  Save As destination cannot be reliably paired through VS Code's document events.
  Unbound files prompt the user to open a query from the tree. Closing a document
  removes its association.
- Run Query sends the complete text and both half-open primary selection offsets.
  Equal offsets pass the caret to Web APIs and execute the entire script in Database.
  UTF-16 line starts from the submitted snapshot translate positions for result
  links and Problems. Clicking a position uses the original binding. Positioned
  errors and warnings belong to the latest run for that document. Problems omits
  ranges that strictly contain a more precise diagnostic in the same result.
  Results still shows every message. The next run clears its execution diagnostics before
  sending its request.
- A `text` view (`TextView`) renders literal `textContent` in a scrollable, read-only
  monospace `pre` element. Web APIs uses this view for response bodies after the
  status properties and header grid. The optional `language` needs no renderer.
- A new panel ID creates a tab. Repeated titles get a session counter. Reusing
  an ID replaces the content and invalidates outstanding page callbacks. Loading
  more starts at the displayed count and requests at most 200 rows, stopping at
  `hasMore: false` or 10,000 rows. The host retains up to 32 table panels.
  An `InvalidParams` reply to a valid page request marks the table expired. Other
  failures leave paging available for retry. Closing a tab sends `cohesion/panel/close`.
  JSON uses column types to emit numbers without rounding, Boolean literals, nulls,
  and valid embedded JSON objects and arrays. Page-relative `nullCells` indices
  distinguish nulls from literal `NULL` strings. Appending a page offsets its
  indices for the combined table. JSON scalar text stays quoted. Repeated column
  names get distinct keys.
- Details inherits the nearest model icon from the cached branch. Results uses
  the panel's `modelIcon`. Headings and the active tab bar use chart blue for SQL,
  green for Documents, purple for Graph, orange for Key-Value and yellow for Blob.
  The tab strip, grid header, alternating rows, hover, dropdowns, text fields and
  focus outlines use theme variables. Database nulls use muted italics. Both
  high-contrast variants use theme foregrounds and borders in place of tints.
- Webviews load only nonce-authorized local scripts and CSS from `dist/`.
  Host values become DOM text or control values. Webview events refer back to
  current models by key and index. Keyboard controls use a single tab stop per
  grid and per tab list. Form values are validated against the original fields
  in the extension process. The submitted command retains the originating node
  and panel. Host errors leave the form open. Text fields use optional hints as
  placeholders. A transfer repeats the advertised command with the original arguments
  and the picked `path`, or with `paths` from a multi-select upload picker. Downloads default to
  the first workspace folder. The local home directory is the fallback in an empty
  local window. The same picker check rejects URIs outside the host filesystem
  for uploads, downloads and form browsing. A choice view displays a modal warning
  with the advertised buttons and Cancel. The first advertised button is the
  default. Selection repeats the command with the chosen value in the advertised
  field. Dismissing a choice or picker sends no command. The shell opens a
  cancellable notification at the first progress update or after 500 ms if the
  command is still pending.

No telemetry or credential storage is included. There is no `jsonValidation`
contribution. The only appconfig schema is for Web, and a file match cannot
distinguish Web from Database projects.

## Build and approved exceptions

The npm and TypeScript exception is confined to this folder. The build entry
point is [scripts/build.mjs](../scripts/build.mjs). Strict TypeScript checks the
extension, webviews and tests. esbuild bundles the runtime with VS Code external.
The [compiler configuration](../tsconfig.json) also records the Node test runner
and strict assertions in place of xUnit and Shouldly, and the numeric package
version. Local builds default to `0.1.0` and `preview: true`. The host keeps its
central version and NativeAOT build.

The engine floor is 1.148.0 for the 1.148–1.150 releases. The published
`@types/vscode` versions jump from 1.146.0 to 1.150.0. Pinning 1.146.0 avoids using
APIs newer than the minimum. esbuild includes the runtime dependency
`vscode-languageclient` in `dist/extension.js`. The lockfile pins the build tools. The vsce override
uses the same patched minimatch as ESLint.

The [workflow](../../../.github/workflows/extension-visualstudiocode.yml) runs native Linux
x64 and Arm64 builds on pull requests. Main, manual all-OS runs and release calls add
both Windows and macOS architectures. Each leg prepares the SDK fixture feed and
packages once. The Electron launcher runs the compiled tests inside an unpacked copy
so the picker mocks share the bundle's VS Code API. The unchanged VSIX is uploaded
for seven days after the tests pass. The Electron suite
starts loopback Blob and Web fixtures alongside the SQL SampleHost. It exercises
multi-file pickers, conflict decisions, panel refresh and file drops, then switches
to Web APIs and runs a request opened from a route. The workflow and
test launcher read the default `VSCODE_TEST_VERSION` from
[`tests/vscode-test.env`](../tests/vscode-test.env). CI caches `.vscode-test` by
runner OS, architecture and VS Code version. A matching stable install skips
the update server. Requests have a 60-second idle timeout. `test-electron` handles
archive retries. The launcher retries network errors and timeouts it receives
from `test-electron` after one second, then two seconds, and reports the final
error if the third attempt fails.
On macOS, the launcher passes `--use-mock-keychain` to avoid blocking on
Keychain prompts during unattended tests.

RID-specific .NET outputs under `_out/ide/vscode/` keep restores separate from the solution.
The package script republishes the selected RID before copying its executable into
`bin/`. The VSIX allowlist excludes tests, dependencies, source maps and debug symbols.

## Marketplace pre-releases

A published GitHub Release or an `extensions_only` dispatch on `main` starts the editor
jobs in [release.yml](../../../.github/workflows/release.yml). They pass the verified
commit and one version for `assimalign.cohesion-vscode` to all six native builds.
The version uses Cohesion's major and minor with one more than the largest patch
published for that pair across any platform. A new pair starts at zero.

[package.mjs](../scripts/package.mjs) passes `COHESION_MARKETPLACE_VERSION` to the
locked vsce API with `updatePackageJson: false`. This stamps both manifests inside
the VSIX and leaves the checkout unchanged. The package includes the repository's
128 px branding PNG. `preview: true` sets the gallery label. `preRelease: true`
also writes the `Microsoft.VisualStudio.Code.PreRelease` property required by vsce.

An extensions-only dispatch defaults to `dry_run=true`, runs the IDE host tests on Ubuntu,
Windows and macOS and uploads the tested artifacts. Publishing requires all six extension builds
and the IDE host tests to pass.
After `visual-studio-code-marketplace` approval, the publisher rechecks each downloaded archive
and publishes serially with `vsce publish --packagePath … --pre-release`. The target comes
from each VSIX. The publisher installs locked dependencies with scripts disabled before
the step that receives `VSCE_PAT`. A retry skips an already published target.
