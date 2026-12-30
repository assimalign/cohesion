# Visual Studio shell design

## Process and project boundaries

Visual Studio runs the extension out of process. A singleton in its service provider owns the
client for that IDE window. Each native child owns one session. Closing or hiding either tool
window leaves the session intact so editor commands can still address the original resource.

The project references on either side of the standard streams share one contract.

```mermaid
flowchart LR
    Shell["Visual Studio shell"] --> Contract["IDE contract"]
    Shell --> SDK["VisualStudio.Extensibility"]
    Host["Native host"] --> Contract
    Host --> Database["Database tool"]
    Database --> Contract
    Host --> Web["Web APIs tool"]
    Web --> Contract
```

| Project | Responsibility |
| --- | --- |
| `Assimalign.Cohesion.VisualStudio` | Contributes controls, adapts VS events, launches the child and stores document targets. |
| [`Assimalign.Cohesion.Ide`](../../../../tooling/Ide/Assimalign.Cohesion.Ide/docs/DESIGN.md) | Defines the view types, generated JSON metadata and byte framing. |
| [`Assimalign.Cohesion.Ide.Host`](../../../../tooling/Ide/Assimalign.Cohesion.Ide.Host/docs/DESIGN.md) | Hosts tools, routes requests and owns retained rows. |
| [`Assimalign.Cohesion.Ide.Database`](../../../../tooling/Ide/Assimalign.Cohesion.Ide.Database/docs/DESIGN.md) | Discovers programs, manages wire sessions and interprets database commands. |
| [`Assimalign.Cohesion.Ide.Web`](../../../../tooling/Ide/Assimalign.Cohesion.Ide.Web/docs/DESIGN.md) | Discovers local Web programs and sends HTTP requests. |

A new tool that uses the existing view kinds needs only host registration. The shell forwards
opaque ids, tool settings and form fields. It never opens database connections or infers
query routing from node labels.

## Source layout

- `src/Internal/` holds the `CohesionExtension.cs` entry point.
- `src/Internal/Host/` launches the native host and manages the shell session.
- `src/Internal/Tree/` holds the Cohesion window, tree models, and command that opens the window.
- `src/Internal/Results/` holds the Results window and its panel, form, and table models.
- `src/Internal/Forms/` holds the modal form control and its XAML.
- `src/Internal/Language/` connects Visual Studio's language client to the window's host.
- `src/Internal/Documents/` defines query document types, stores document targets, and runs editor queries.
- `src/Schemas/` holds the MSBuild item schema and the XML editor catalog.
- `src/Properties/` holds assembly attributes and error message resources.
- `src/.vsextension/` holds the extension's string resources.

## Session lifetime

Showing Cohesion or activating a query document starts the host lazily. The shell negotiates version 1 and refreshes only
the indicated branches. A manual restart disposes the prior client before starting another.

```mermaid
stateDiagram-v2
    [*] --> Idle
    Idle --> Starting : show Cohesion
    Starting --> Active : initialize and read roots
    Starting --> Failed : startup refused
    Active --> Failed : disconnected
    Failed --> Starting : restart
    Active --> Stopping : VS shutdown
    Failed --> Stopping : VS shutdown
    Stopping --> [*] : exit or timeout
```

`HostClient` resolves the executable relative to the extension assembly, using the OS
architecture. It redirects all three standard streams. A separate reader keeps the last
50 lines of stderr for the Restart message on unexpected disconnect. When
`%LOCALAPPDATA%\Cohesion\ide-settings.json` exists, its top-level entries become the tool
settings in `cohesion/initialize`. No file means no settings. A rejected configuration leaves
the error and a Restart button in the window.

The client buffers reads, serializes complete `RpcFraming` writes and uses `IdeJsonContext`
for payloads. Numeric request ids correlate concurrent replies. Once a frame starts, the client
finishes writing it before sending `$/cancelRequest`. A late reply cannot satisfy another
caller. The Cancel button cancels current user operations. Progress shows the completed amount
and, when supplied, a total. The multi-file transfer and choice callbacks keep the command
reply pending after Cancel so the results window can show the refreshed list and the
Cohesion window can show the batch outcome. A disconnect fails outstanding requests and offers Restart.
Restart clears the tree, result tabs and editor associations.

The extension shutdown token and service disposal share an idempotent cleanup path. The client
requests `cohesion/shutdown`, waits for acknowledgement, sends `cohesion/exit` and waits for
the child. The combined grace period is three seconds. The client kills a surviving child
after timeout or a broken handshake.

## Presentation

Both [tool windows](https://learn.microsoft.com/visualstudio/extensibility/visualstudio-extensibility/recipes/tool-windows)
use embedded Remote UI data templates. The tree docks with Solution Explorer and Results with
Output on first use. VS owns subsequent placement. The controls share a sticky
[`NonConcurrentSynchronizationContext`](https://learn.microsoft.com/visualstudio/extensibility/visualstudio-extensibility/how-it-works/advanced-remote-ui).
The client posts notifications to that context and editor commands switch to its scheduler.
Callbacks can interleave at awaits. Requests and panel callbacks check their originating models
so that stale results cannot overwrite newer data. Theme resources and KnownMonikers come from VS.
The `system` icon uses `KnownMonikers.Settings` for Graph catalog statements. The System folders
use the same folder artwork as other branches.

| View | Behavior |
| --- | --- |
| Node | The picker uses advertised tool order. Expansion loads a branch once. Reloadable branches fetch on every expansion and can update the selected item's description and details. Root buttons and node menus use host actions. Double-click runs the default action. A command requests either a panel or command invocation according to its flag. Changes reload cached branches and restore expanded paths by id. Unknown icons get a fallback. |
| Table | Each table builds a `XamlFragment` with an explicit themed header row. Header and cell grids share widths, alignment and horizontal scrolling. Names, types and values stay in bindings. Load more requests the next offset while `hasMore` is true. |
| Text | `TextView` supplies literal text through a one-way binding to a read-only, monospaced `TextBox` with both scroll bars. HTTP bodies can be selected and copied. |
| Properties and messages | The selected node's details start with Name and Type, followed by its ordered properties and description. Values wrap and can be selected and copied. Panels show ordered name/value pairs and messages with severity, elapsed time and affected rows. Query ranges use the full submitted snapshot, including the text before a selection. The shell displays one-based lines and columns and selects the range on double-click for errors and warnings while the document is open. |
| Form | A [modal Remote UI dialog](https://learn.microsoft.com/visualstudio/extensibility/visualstudio-extensibility/recipes/prompts/dialogs) uses the host's submit label as its default action. Validation and host errors stay in the dialog. Numeric and Boolean inputs stay typed. File paths can use Browse. Text fields display optional hints while empty. Mixed panels expose actions that open the same dialog with the original panel and node. |
| File transfer | Native open and save dialogs supply absolute paths. An upload with `multiple` uses `ShowOpenMultipleFilesDialogAsync` and repeats the command with the original arguments plus `paths`. A single-file transfer supplies `path`. [File and directory pickers](https://learn.microsoft.com/visualstudio/extensibility/visualstudio-extensibility/recipes/prompts/file-directory-pickers). |
| Choice | `ShowPromptAsync<int>` displays the supplied button labels. Each button maps to a choice by index. The shell appends Cancel as the default and resumes the command with the chosen value in the advertised field. Dismissed prompts and pickers send no follow-up. |
| Open document | The shell writes initial text to a unique scratch file and calls `OpenTextDocumentAsync`. The target map stores language, tool and node independently of the file suffix. |

Results selects a new tab for a new panel id and replaces the existing tab on reuse. A per-title
counter keeps the first title and adds ` (2)`, ` (3)` and so on for subsequent runs in the session.
Closing a tab sends `cohesion/panel/close`. Standalone forms, open-document, choice and transfer instructions
need no result tab. Automation names use node and field labels, action and tab titles and joined row values.
The host can evict retained data, in which case a paging error appears in the Cohesion window.

`ContentStyles.xaml` is a shared Remote UI resource dictionary for Results and
Details. `ModelAccent` maps the five tree model icons to display labels and explicit
light and dark palettes. A child inherits its nearest model icon. A panel carries
its own `modelIcon`. The bar blends the palette using the linear green component
of the neutral VS text brush, which follows light and dark themes without an
extension converter. System high contrast hides the palette and exposes the
theme foreground. Headers, tab backgrounds, hover, separators, grid lines,
field borders and keyboard focus use VS resources. Row hover preserves selection.
A page's `nullCells` indices drive italic cell styling with full opacity in high
contrast. Data remains in bindings and the shell keeps its own chrome.

## Query editors

The [editor document types](https://learn.microsoft.com/visualstudio/extensibility/visualstudio-extensibility/recipes/editor/editor)
`Cohesion.SQL`, `Cohesion.OQL`, `Cohesion.GQL` and `Cohesion.HTTP` derive from the VS 18.11 LSP base
`code-languageserver-preview`. The provider filters on all four document types.
The `.csql`, `.coql` and `.cgql` suffixes avoid SSDT's separate execution and
connection UI. Web APIs opens `.chttp` files bound to a running application and
offers completion and semantic colors through the same provider and tagger.
Run Query continues to use the active file name.

The SDK does not document LSP semantic coloring for these derived document
types. `QueryTaggerProvider` registers a [classification tagger](https://learn.microsoft.com/visualstudio/extensibility/visualstudio-extensibility/recipes/editor/syntax-highlighting)
for the same four filters. `QueryTagger` requests initial tags immediately,
debounces edits for 120 ms and cancels superseded requests. `ShellSession` uses
the current target map or file suffix to send the full text over the existing
`cohesion/language/classify` tool channel. Unbound files get lexical spans.
The tagger tracks untouched prefixes and suffixes across coalesced edits and
checks the corresponding token kinds and shifted positions. It replaces
affected requested ranges, including names whose role changed
elsewhere and ranges that lost their last tag.

`QueryClassifications` maps keywords, strings, numbers, comments and operators
to built-in styles. Functions, types, properties, parameters and variables have
Cohesion styles with distinct light and dark foregrounds and the system text
color in high contrast. The styles set `IsUserVisible` for customization under
**Fonts and Colors**. The SDK reads the inline configurations at build time.

`QueryLanguageServerProvider` and the window share `ShellSession`. Both await the same
initialization. The provider opens the local named pipe and returns an `IDuplexPipe`
using the SDK's pipeline references. A disconnect or restart sets `Enabled` to false.
Returning a null connection or receiving `ServerInitializationResult.Failed` also
disables activation so Visual Studio does not repeatedly try the same endpoint.
After the replacement host advertises an endpoint, the provider enables activation
again. The SDK serializes these changes through its private `StartStopAsync` and
`SetEnabledStateAsync` path. Visual Studio decides when to request the next connection.
The document listener sends bind and unbind notifications in map mutation order,
including both sides of a rename and all removals on restart.

The Cohesion window and **View → Toolbars → Cohesion** share one toolbar with a single command,
**Run Query**. **View → Other Windows → Cohesion** opens the window, and VS can restore it
from the saved layout. Run Query is visible and enabled only on the four query extensions.
It also appears on the code editor context menu and responds to the
**Ctrl+K, Ctrl+Alt+Q** chord. `GetActiveTextViewAsync` captures the primary selection and
complete snapshot. The shell forwards the full text with both UTF-16 offsets.
Equal offsets send the caret so Web APIs can choose a single request. Database runs
the whole script in this case.
A missing association prompts the user to open a query from Cohesion. The document listener
moves a target on rename and removes it on close. The [documents API](https://learn.microsoft.com/visualstudio/extensibility/visualstudio.extensibility/document/documents)
opens existing files. Each session uses its own folder under `%TEMP%\Cohesion\Queries`.
The target label and a session counter produce names such as `sample 1.csql`.
Shutdown removes empty scratch files. Startup removes inactive session folders older than seven
days. A marker held open for the session protects long-running Visual Studio windows.

## MSBuild IntelliSense

The XML editor reads the [Cohesion catalog](../src/Schemas/Assimalign.Cohesion.MSBuild.Catalog.xml)
alongside Visual Studio's own catalog. Both associate `.csproj`, `.props` and `.targets` with
the MSBuild namespace. The editor loads both schemas, so `ValueType` appears alongside
items such as `PackageReference`. Completion works without starting the Cohesion host.

The [Cohesion schema](../src/Schemas/Assimalign.Cohesion.MSBuild.xsd) adds `ValueType` to
the `msb:Item` substitution group and extends `msb:SimpleItemType`. Visual Studio locates
`Microsoft.Build.xsd` in its language folder. An `xs:include` would tie us to one language.
The editor uses the enumerations for completion and the documentation for tooltips.
The catalog leaves validation off so the editor accepts expressions such as `RuntimeType="$(IdType)"`.
The SDK checks required metadata and limits `Comparison` to `String`.

The Release VSIX places both files directly under `$Schemas`. The installer maps that
folder to the [XML editor schema cache](https://learn.microsoft.com/visualstudio/xml-tools/schema-cache)
at `<VS install>\Xml\Schemas`. The editor looks for catalogs only at the root.
Each `Content` item sets `InstallRoot="Schemas"` and uses just the file name as its `Link`.
Otherwise the VSSDK adds the source folder again and creates `$Schemas/Schemas/`.

Debug omits both files because F5 deploys to the experimental instance, which shares
`Xml\Schemas` with the main instance. To try completion, install the Release VSIX or
copy both files from [src/Schemas](../src/Schemas/) directly into `<VS install>\Xml\Schemas`.
Remove any files you copied by hand when you finish.

## Build and approved exceptions

The project uses the [Modern VSIX template's Microsoft.NET.Sdk variant](https://learn.microsoft.com/visualstudio/extensibility/visualstudio-extensibility/ship/create-vsix-with-project-sdk)
with explicit package references. `Microsoft.VisualStudio.Extensibility.Build` supplies the
VSIX defaults and imports `Microsoft.VSSDK.targets` from `Microsoft.VSSDK.BuildTools`.
BuildTools auto-setup is off to avoid a duplicate import. The SDK generates the manifest from `CohesionExtension`.
The original extension identifier is preserved. The version comes from the assembly.
`ExtensionMetadata.Preview` explicitly sets `<Preview>true</Preview>` in the VSIX manifest.
Two Community installation targets specify `[18.11,19.0)` with `amd64` and `arm64`.
The VS 18.11 SDK sets the minimum compatible version. Single-RID builds narrow the manifest
to the included architecture and force regeneration when switching architectures.

- The VS runtime uses .NET 10 LTS. The area selects `net10.0-windows8.0` and the contract adds
  `net10.0` alongside `net11.0`. Both settings derive from the central target framework file.
- VS activates the managed extension and its Remote UI models dynamically. The area opts out
  of the NativeAOT compatibility default. The host still publishes as .NET 11 NativeAOT.
- The VS SDK brings `Microsoft.Extensions.DependencyInjection` for the per-window singleton.
  Its use stays in the VS extension. The host and contract have no VS SDK dependency.

Visual Studio supplies MessagePack. The VSIX excludes both MessagePack assemblies. The area
suppresses [GHSA-qhrr-8q5h-9q3h](https://github.com/advisories/GHSA-qhrr-8q5h-9q3h) until
the SDK dependencies resolve a patched version.

The Windows build publishes the requested RIDs sequentially. Debug defaults to the SDK's local RID
and Release defaults to both. `CohesionIdeHostRids` overrides either default. Separate artifact directories
keep RID-specific restores out of the ordinary solution build. Only the executables enter
`host/<rid>/`. Non-Windows builds use Windows targeting and omit the VSIX build packages and
native publish target. Neither extension project produces a NuGet package.

## Marketplace previews

The [release workflow](../../../../.github/workflows/release.yml) calls the
[Windows CI workflow](../../../../.github/workflows/extension-visualstudio.yml) for a published
GitHub Release or an `extensions_only` dispatch on `main`. It passes the verified commit and
the next version for `Assimalign.cohesion-visualstudio`. This keeps Cohesion's major and minor
and starts at patch zero or increments the largest published patch for that pair.

`-p:CohesionMarketplaceVersion=11.0.2`, for example, sets only the extension assembly version.
The SDK emits the CLR revision as a fourth component. After `CoreCompile` the project stamps
the generated `obj/` manifest with the three-component number before VSSDK packages it.
The host and the contract keep their ordinary versions.

Standalone CI requests `win-x64`. A release call uses the Release defaults on `windows-latest`,
where the MSVC Arm64 tools cross-compile the second host. Both executables and both installation
targets must be present in one VSIX. The .NET 10 Windows Desktop tests run on x64. The workflow
checks the archive and keeps it for seven days.

The release also runs the IDE host tests on Ubuntu, Windows and macOS, including on dry runs.
Publishing requires the extension build and the IDE host tests to pass.
After `visual-studio-marketplace` approval, the publisher rechecks the downloaded VSIX and
version and runs the verified `VsixPublisher.exe` with [vs-publish.json](../../vs-publish.json)
and the [Marketplace overview](../../MARKETPLACE.md).

## Limits

There is no settings editor, connection persistence or credential
store. Remote UI cannot bind the WPF password property directly. A password field disables
submission and hides defaults. The current Database forms require no password.
