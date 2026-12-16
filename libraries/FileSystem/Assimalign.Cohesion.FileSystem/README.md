# Assimalign.Cohesion.FileSystem

The root contract for the Cohesion file system family. Defines
`IFileSystem`, `IFileSystemFile`, `IFileSystemDirectory`,
`IFileSystemEventToken`, the `FileSystemFactoryBuilder` registration
surface, and the `FileSystemException` domain exception with explicit
error codes.

Pair this package with a concrete provider:

| Provider | Storage |
|----------|---------|
| `Assimalign.Cohesion.FileSystem.InMemory` | Process-memory dictionary tree |
| `Assimalign.Cohesion.FileSystem.Physical` | The host OS file system |
| `Assimalign.Cohesion.FileSystem.IsolatedStorage` | `System.IO.IsolatedStorage` |
| `Assimalign.Cohesion.FileSystem.Aggregate` | Multiple providers mounted at virtual paths |

Register an instance with `AddFileSystem(name, fileSystem)` or a deferred
factory with `AddFileSystem(name, factory)`. Each provider extension takes
the name first. Names are unique within a factory, ignoring case.

```csharp
using Assimalign.Cohesion.FileSystem;

using var factory = new FileSystemFactoryBuilder()
    .AddInMemoryFileSystem("scratch")
    .AddInMemoryFileSystem("cache")
    .Build();

IFileSystem scratch = factory.Create("scratch");
IFileSystem cache = factory.Create("cache");
```

Provider-agnostic contract tests live in `tests/Shared/FileSystemStandardTests.cs`
and are shared (via `<Compile Include …>`) into every concrete provider's
test project.

See `docs/OVERVIEW.md` and `docs/DESIGN.md` for details.
