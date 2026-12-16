# Assimalign.Cohesion.FileSystem.InMemory

In-process `IFileSystem` implementation that stores every file's bytes in
managed memory. Designed for tests, ephemeral caches, and fixtures.

```csharp
using System;

using Assimalign.Cohesion.FileSystem;

using var factory = new FileSystemFactoryBuilder()
    .AddInMemoryFileSystem("scratch", options => options.Size = Size.FromMegabytes(8))
    .AddInMemoryFileSystem("cache")
    .Build();

IFileSystem fs = factory.Create("scratch");
fs.CreateFile("hello.txt");
```

Each name gets its own tree and quota. Here `hello.txt` exists only in
`scratch`, and `cache` uses the default 32 MB quota.

- Synchronous watch events (no polling, no `FileSystemWatcher`).
- Configurable quota — writes that would exceed `Size` throw
  `FileSystemException(NotEnoughSpace)`.
- Optional read-only mode.

See `docs/OVERVIEW.md` and `docs/DESIGN.md` for details.
