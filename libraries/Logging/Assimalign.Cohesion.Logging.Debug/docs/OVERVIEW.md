# Assimalign.Cohesion.Logging.Debug

## Summary

Debugger sink for Cohesion logging. Uses `System.Diagnostics.Debugger.Log` to send compact
text when an attached debugger has logging enabled. The call is available in Debug and
Release builds. A custom writer can consume the original structured entry.

## Status

- Status: Stable.
- Production source files: 3 (`DebugLoggerProvider`, `DebugLoggerOptions`, internal
  `DebugLogger`) plus the linked `LogEntryTextFormatter`.
- Project references: `Assimalign.Cohesion.Logging`.
- Package references: None.
- `NotImplementedException` markers: 0.
- Tests: 11, covering structured entry delivery, debugger and level gating, scope behavior,
  lifecycle, and argument validation.

## Primary Responsibilities

- Implement `ILoggerProvider` for debugger output. The compact line includes local time, a
  padded level, a shortened Cohesion category, and the message.
- Provide `DebugLoggerOptions.Writer` for tests and tools to capture structured entries.
- Check `Debugger.IsLogging()` before rendering debugger text.

## Configuration

`DebugLoggerOptions`:

| Option | Default | Notes |
| --- | --- | --- |
| `EmitOnlyWhenDebuggerAttached` | `true` | Checks `Debugger.IsAttached` in the enabled check for debugger output. |
| `IncludeAttributes` | `false` | Render structured attributes on an indented line in debugger text. |
| `IncludeException` | `true` | Render every line of `exception.ToString()` with indentation in debugger text. |
| `Writer` | `null` | Optional `Action<ILoggerEntry>` that receives the enabled entry directly and controls rendering. |

## Source Layout

- `src/DebugLoggerProvider.cs` - public registration entry point.
- `src/DebugLoggerOptions.cs` - configuration shape.
- `src/Internal/DebugLogger.cs` - per-category logger handed to callers.
- `src/Properties/AssemblyInfo.cs` - `InternalsVisibleTo` for tests.
- Built-in renderer linked from the Logging package. [LogEntryTextFormatter.cs](../../Assimalign.Cohesion.Logging/shared/Formatting/LogEntryTextFormatter.cs)
