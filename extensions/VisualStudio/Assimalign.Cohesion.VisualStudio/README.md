# Building and testing the Visual Studio extension

Use Windows, the repository's .NET 11 SDK, the .NET 10 runtime for tests, and the
[Windows NativeAOT prerequisites](https://learn.microsoft.com/dotnet/core/deploying/native-aot/).
Release needs the Windows SDK and the MSVC linker and libraries for both x64 and Arm64.
Debug publishes just the local SDK's architecture by default.
The VSIX build tasks come from NuGet. Use Visual Studio 2026 18.11 or newer in the 18.x line
with the extension development workload for the experimental instance.

From the repository root, run the following in order.

```powershell
dotnet build build/Tasks/Assimalign.Cohesion.Build.Tasks.csproj -c Release
dotnet build extensions/VisualStudio/Assimalign.Cohesion.VisualStudio.slnx -c Release
dotnet test extensions/VisualStudio/Assimalign.Cohesion.VisualStudio/tests/Assimalign.Cohesion.VisualStudio.Tests.csproj -c Release --no-build
```

The VSIX is under `src/bin/Release/net10.0-windows8.0/`. To build for just one development
machine, add `-p:CohesionIdeHostRids=win-arm64` or `-p:CohesionIdeHostRids=win-x64` to the
solution build. Use a host that runs on the test machine. The process test uses the published
binary with an isolated settings path. Other systems can compile the managed projects with
Windows targeting enabled. Running the tests requires Microsoft.WindowsDesktop.App on Windows.

The [Cohesion Visual Studio Extension workflow](../../../.github/workflows/extension-visualstudio.yml)
builds and tests Release on Windows for x64. Each successful run keeps the installable
`Cohesion-VisualStudio-win-x64` artifact for seven days. Use the default Release build for
an installer that also supports Arm64.

To debug, open the area solution, set the extension as the startup project and press F5.
In the experimental instance, follow the [query walkthrough](docs/OVERVIEW.md).
See [Design](docs/DESIGN.md) for packaging, lifetime and known limitations.
