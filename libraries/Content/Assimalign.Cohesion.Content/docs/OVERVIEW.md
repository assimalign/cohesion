# Assimalign.Cohesion.Content — Overview

Format-neutral root contracts for the Content library family: content identity and format metadata
(`IContent`, `ContentFormat`, `ContentKind`), stream access with explicit ownership and reopenability,
composition (`IComposableContent`), writability (`IWritableContent`), the format parser/serializer
seam (`IContentReader<TDocument>`/`IContentWriter<TDocument>`), and the area exception root
(`ContentException`, `ContentFormatException`).

## Scope

- Contracts and small immutable descriptors only — no parsing, no serialization, no storage coupling.
- In-memory, stream-backed, and composite content implementations: MemoryContent, StreamContent, and CompositeContent.

Catch `ContentFormatException` and inspect `ErrorCode` to distinguish truncation, invalid
structure, invalid values, resource limits and unsupported features. Every format exception
requires a code. `Position` gives the absolute byte or character offset when available.

## Dependencies

None beyond the base class library.

## Usage

```csharp
using Assimalign.Cohesion.Content;

// Read-only, reopenable content over bytes.
using var content = MemoryContent.Create(bytes, format: yamlFormat, name: "openapi.yaml");
using var stream = content.OpenRead();

// Stream-backed content that borrows (does not dispose) the source.
using var borrowed = StreamContent.Create(networkStream, leaveOpen: true);

// A writable buffer a format writer emits into.
using var buffer = MemoryContent.CreateWritable();
using (var write = buffer.OpenWrite())
{
    write.Write(payload);
}
```

See [DESIGN.md](./DESIGN.md) for the ownership rules and family layering.
