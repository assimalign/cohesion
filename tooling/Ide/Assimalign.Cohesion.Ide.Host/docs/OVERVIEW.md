# Assimalign.Cohesion.Ide.Host

Each IDE window starts one NativeAOT process for its Cohesion sidebar. The host runs the
[Database tool](../../Assimalign.Cohesion.Ide.Database/docs/OVERVIEW.md) and
[Web APIs tool](../../Assimalign.Cohesion.Ide.Web/docs/OVERVIEW.md), routes requests and
retains rows for up to 32 panels. It owns all tool instances for that window.
The [Visual Studio VSIX](../../../../extensions/VisualStudio/README.md) carries the Windows
x64 and Arm64 executables. The host has no NuGet package.

The shell writes UTF-8 JSON-RPC 2.0 requests on stdin and reads responses, tree changes
and progress notifications on stdout. Each message uses the LSP base protocol's
byte-counted framing. During a batch upload the host forwards byte progress and returns
the tool's final message and any refreshed panel, including after cancellation.

Both tools handle `cohesion/tree/children` and `cohesion/tree/branch`. The shells
request a branch for nodes that reload on expansion so they can refresh the
parent's details along with its children.

A separate local stream in the same process serves LSP
clients using the window's existing tools and live connections. It serves full and
range semantic tokens for SQL, OQL, GQL and HTTP. The Visual Studio tagger requests
classifications over stdin with `cohesion/language/classify`. Both paths call
`ClassifyAsync` on the language tool that handles the document.
Start with `cohesion/initialize` using contract version 1. To close an orderly session,
request `cohesion/shutdown`, wait for the reply and send `cohesion/exit`.

The [contract](../../Assimalign.Cohesion.Ide/docs/OVERVIEW.md) defines message types and
views. [Host design](DESIGN.md) covers request ordering, paging and failure handling.
The [IDE solution](../../Assimalign.Cohesion.Ide.slnx) includes the host, contract, tools and their tests.

Run the host's in-memory protocol tests from the repository root after building the
[repository build tasks](../../../../build/Tasks/Assimalign.Cohesion.Build.Tasks.csproj).

```sh
dotnet test tooling/Ide/Assimalign.Cohesion.Ide.Host/tests/Assimalign.Cohesion.Ide.Host.Tests.csproj -c Debug
```
