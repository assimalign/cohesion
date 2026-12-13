# Assimalign.Cohesion.Logging.Console

## Summary

Console sink for Cohesion logging. Writes structured log entries to a pair of
`System.IO.TextWriter`s (one for general output, one for error-level output). Supports a
caller-supplied formatter for custom rendering and short-circuits the rendering pipeline when
no entry would be emitted.

## Status

- Status: Stable.
- Production source files: 3 (`ConsoleLoggerProvider`, `ConsoleLoggerOptions`, internal
  `ConsoleLogger`) plus the linked `LogEntryTextFormatter`.
- Project references: `Assimalign.Cohesion.Logging`.
- Package references: None.
- `NotImplementedException` markers: 0.
- Tests: 26, covering output routing, compact layout, attribute and exception rendering, custom
  formatter override, scope behavior, lifecycle, and argument validation.

## Primary Responsibilities

- Implement `ILoggerProvider` so the console sink can be registered with
  `LoggerFactoryBuilder.AddProvider`.
- Render a compact line with the entry's local time, padded level, display category, and
  message. Optional details and exceptions use indented continuation lines.
- Route entries at `LogLevel.Error` or above to the error writer; everything else goes to
  the standard writer.

## Configuration

`ConsoleLoggerOptions`:

| Option | Default | Notes |
| --- | --- | --- |
| `Output` | `null` -> `System.Console.Out` at write time | Standard writer. |
| `ErrorOutput` | `null` -> `System.Console.Error` at write time | Error writer. |
| `IncludeAttributes` | `false` | Render structured attributes on an indented line. |
| `IncludeException` | `true` | Render every line of `exception.ToString()` with indentation. |
| `IncludeParentId` | `false` | Render `parentId=…` on the indented details line. |
| `Formatter` | `null` | Overrides the built-in renderer and receives the entry and writer. |

## Source Layout

- `src/ConsoleLoggerProvider.cs` - public registration entry point.
- `src/ConsoleLoggerOptions.cs` - configuration shape.
- `src/Internal/ConsoleLogger.cs` - per-category logger handed to callers.
- `src/Properties/AssemblyInfo.cs` - `InternalsVisibleTo` for tests.
- Built-in renderer linked from the Logging package. [LogEntryTextFormatter.cs](../../Assimalign.Cohesion.Logging/shared/Formatting/LogEntryTextFormatter.cs)
