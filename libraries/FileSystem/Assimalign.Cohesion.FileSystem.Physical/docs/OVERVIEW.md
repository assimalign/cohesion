# Assimalign.Cohesion.FileSystem.Physical

## Summary

`IFileSystem` implementation backed by the OS file system via `System.IO`.
Rooted at a configurable absolute path. Reports drive-level size and free
space through `System.IO.DriveInfo` for the partition that holds the root.

## When to pick it

- Production workloads that persist to a real directory.
- Anywhere `System.IO.FileStream` semantics are required (memory-mapped
  access, `FileShare`, `FileMode.Open` matrix).
- Cross-process scenarios where another process needs to see the same files.

## Public surface

| Type | Role |
|------|------|
| `PhysicalFileSystem` | The provider. Wraps a single root `DirectoryInfo`. |
| `PhysicalFileSystemOptions` | `Root` (defaults to `C:/` on Windows and `/` elsewhere), `IsReadOnly`, `IgnoreAttributes`. |
| `FileSystemFactoryBuilder.AddPhysicalFileSystem(name, configure)` | Registers a physical file system under the required name. Omit `configure` for the default options. |

Directory / file / info / change-token wrappers live under `src/Internal/`
and are not surfaced through the public API.

## Watch semantics

Backed by `System.IO.FileSystemWatcher`. Latency depends on the host OS
(inotify on Linux, ReadDirectoryChangesW on Windows, kqueue on macOS).

## Exception mapping

The provider translates OS exceptions into `FileSystemException` with the
matching `FileSystemErrorCode`:

| Source | Mapped code |
|--------|-------------|
| `UnauthorizedAccessException`, `IOException` with sharing/locking HResult | `AccessDenied` |
| `PathTooLongException` | `PathTooLong` |
| `FileNotFoundException` | `NotFound` |
| `DirectoryNotFoundException` | `NotFound` |
| `IOException` with `HResult` `0x80070050` (Windows `ERROR_FILE_EXISTS`), in `CreateFile` also `17` (`EEXIST` on Linux and macOS) | `Conflict` |
| `UnauthorizedAccessException` in `CreateFile` when a directory has the name (Windows) | `Conflict` |
| A path that resolves outside the root (raised before any `System.IO` call) | `PathOutsideRoot` |

## Root containment

Every path-taking member resolves its path to a full host path and refuses
anything that is not the root or under it on a segment boundary, before
touching the disk. `..` that climbs out, a sibling directory that merely shares
the root's name as a prefix (`public2/` beside `public/`), and absolute paths
elsewhere are all refused with `PathOutsideRoot`. Links inside the root are
followed. Rules and rationale: `docs/DESIGN.md`, "Root containment".

## Auto-create semantics

`CreateFile("a/b/c/leaf.txt")` calls `parent.Create()` to create any missing
parent directories. It then calls
`info.Open(FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)`
and closes the stream before returning the file.

`CopyFile` and `Move` also auto-create the destination's parent chain
before delegating to `File.Copy` / `File.Move`.

## Test coverage

66 tests including:

- 34 contract tests from `FileSystemStandardTests`.
- 32 provider-specific tests covering exception mapping for each OS error,
  options validation, read-only enforcement, enumeration filtering by
  attributes.
