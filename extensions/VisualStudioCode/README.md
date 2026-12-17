# Cohesion for VS Code

Browse running Cohesion databases and Web APIs. Edit SQL, OQL, GQL or HTTP
requests and inspect results beside the editor. This preview requires VS Code 1.148 or later. It includes a native host
for Windows, Linux or macOS on x64 or Arm64. In SSH, WSL and Dev Containers the
host runs on the workspace machine.

## Browse and query

Open **Cohesion** in the Activity Bar. Expand **Running locally** to browse a Database
program started in the Local environment. Click a database for Details, then choose the
inline play button to open a query. **Run Action...** on the context menu lists every
action. For manual connections, use the play button on **Connections**.

In a SQL query, enter `SELECT 42 AS answer, 'x' AS label`. Click **Run** above the first
line, use the editor play button, or press **Ctrl+K Ctrl+Alt+Q** (**Cmd+K Cmd+Alt+Q**
on macOS). Select text first to run only that portion. Open a query from the tree to
choose its target and get completion suggestions from that database. In **Cohesion
Results**, use **Load more** for the next page or **JSON** to inspect the loaded rows.
See [Using Cohesion](docs/OVERVIEW.md) for connection settings and keyboard commands.

For a Blob database, open a container by name and choose **Upload files...** from
its actions. Use **Browse blobs → Upload files** for an optional name prefix or
content type. In a local window you can also drop files onto the container.
Existing names trigger one question for the batch. [Upload files to a Blob container](docs/OVERVIEW.md#upload-files-to-a-blob-container).

## Call a Web API

Start a Cohesion Web program in Local. Choose **Switch Tool → Web APIs** and expand
**Running locally**. Browse the program by route segment or, when it publishes OpenAPI,
by operation tag. Use the inline play button on a leaf or choose **New request**
on the application. Fill in any empty variables in the `.chttp` editor.

Use **Run Query** to send the request at the caret. Separate requests with `###`
and select across them to run several. **Cohesion Results** shows status, headers
and a read-only, scrollable monospace body. The target must be a loopback listener
published by that program. A warning identifies accepted development certificates.

## Build and debug

Use VS Code 1.148 or later, Node.js 22.13+ on the 22.x line, npm, the .NET SDK selected
by the repository's `global.json` and the NativeAOT build tools for your platform.
Linux needs Clang and the zlib development package. Windows needs Visual Studio's C++
desktop tools for the target architecture. macOS needs the Xcode command line tools.

From the repository root, build the shared tasks once. Run the remaining commands in
`extensions/VisualStudioCode`.

```sh
dotnet build build/Tasks/Assimalign.Cohesion.Build.Tasks.csproj -c Release
cd extensions/VisualStudioCode
npm ci
npm run lint
npm run typecheck
npm test
npm run build
npm run publish-host
```

Open **extensions/VisualStudioCode** as a folder and press **F5**. The launch task bundles
TypeScript with source maps. In the Extension Development Host, open Cohesion to
start the executable in `bin/`. To debug against another build, set the absolute
`cohesion.hostPath` in machine settings and run **Cohesion: Restart Host**. Only
trusted development windows use the override.

## End-to-end test

The real Database SampleHost consumes the repository SDK packages. Prepare its feed
from the repository root once per package version, then run the test with the native
host built above. Install PowerShell 7 and, on headless Linux, Xvfb and the Linux
desktop libraries required by VS Code.

```sh
pwsh scripts/Install-Local.ps1 -Configuration Release -SkipLibraries
cd extensions/VisualStudioCode
xvfb-run -a npm run test:e2e
```

With a desktop display, run `npm run test:e2e` directly. The test uses the VS Code
version in [`tests/vscode-test.env`](tests/vscode-test.env) by default. Set
`VSCODE_TEST_VERSION` to exercise another release. It builds the SQL, Blob and Web fixtures,
checks discovery, runs queries and an HTTP request, and verifies picker uploads, conflicts and drops
in an isolated workspace. On Windows,
run this suite on a fresh GitHub Actions runner because .NET uses the Windows account's
profile for discovery. The plain Node tests need neither a display nor the host.

## Package and install

From `extensions/VisualStudioCode`, use the matching build machine. For example, on x64 Linux run

```sh
npm run publish-host -- linux-x64
npm run package -- --target linux-x64
```

The first command is useful for development. Packaging publishes the matching host
itself and rebuilds the bundles. Install the resulting `.vsix` with **Extensions:
Install from VSIX...**. Select the platform of the workspace host for remote use.

| VSIX target | .NET runtime identifier |
| --- | --- |
| `linux-x64` | `linux-x64` |
| `linux-arm64` | `linux-arm64` |
| `win32-x64` | `win-x64` |
| `win32-arm64` | `win-arm64` |
| `darwin-x64` | `osx-x64` |
| `darwin-arm64` | `osx-arm64` |

Local builds default to `0.1.0`. To package a specific preview, set
`COHESION_MARKETPLACE_VERSION` to a numeric version such as `11.0.2` before packaging.
See [Design](docs/DESIGN.md) for the protocol, release process and packaging checks.
