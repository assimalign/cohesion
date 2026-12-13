# Assimalign.Cohesion.Logging.Debug Design

## Design Intent

The debug sink renders enabled `ILoggerEntry` instances to the debugger with
`System.Diagnostics.Debugger.Log`. An attached debugger with logging enabled can receive
entries from Debug and Release builds. Calls to `Debug.WriteLine` are conditional on
`DEBUG` and were compiled out of the Release provider.

## Render Format

The debugger and console providers compile the same stateless renderer from Logging's
`Formatting` shared-source module. The first line uses invariant `HH:mm:ss.fff` local time,
a level padded on the right to five characters, the display category, and the message.
A leading `Assimalign.Cohesion.` is removed when text remains. The debugger and filter
rules receive the full category.

```text
16:43:16.120 DEBUG Web.Routing: Route GET /books
```

`IncludeAttributes` defaults to `false`. When enabled, it adds a line of comma-separated
`key=value` pairs with `null` for null values. `IncludeException` defaults to `true` and
adds each line of `exception.ToString()` when present. Continuation lines start with 19
spaces. The provider passes the rendered text, including its final newline, in one
`Debugger.Log` call.

## Debugger Gate

`EmitOnlyWhenDebuggerAttached` (default `true`) checks `Debugger.IsAttached` when deciding
whether an entry is enabled. The default path also checks `Debugger.IsLogging()` before
rendering. A configured `DebugLoggerOptions.Writer` receives enabled entries regardless of
debugger attachment.

## Scope Behavior

`BeginScope` emits the seed entry through the write path so scope-open events appear in the
debug stream. Nested scopes work the same way; parent-id stamping is the composite layer's
job.

## Writer Override

`DebugLoggerOptions.Writer` accepts an `Action<ILoggerEntry>` that receives the original
entry once after the provider's enabled check. The callback chooses its own rendering.
`IncludeAttributes` and `IncludeException` apply only to the default debugger text.
The provider isolates callback exceptions from the logging pipeline.

## AOT and Trimming

- No reflection.
- `System.Diagnostics.Debugger.Log` is part of the core BCL surface and trim-safe.
- The provider is suitable for NativeAOT publish without additional roots.

## Layout

```text
Assimalign.Cohesion.Logging.Debug/
  src/
    Assimalign.Cohesion.Logging.Debug.csproj
    DebugLoggerProvider.cs
    DebugLoggerOptions.cs
    Internal/
      DebugLogger.cs
    Properties/
      AssemblyInfo.cs
  tests/
  docs/
    OVERVIEW.md
    DESIGN.md
```

## Example

```csharp
ILoggerFactory factory = new LoggerFactoryBuilder()
    .AddProvider(new DebugLoggerProvider())
    .AddProvider(new ConsoleLoggerProvider())
    .SetMinimumLevel(LogLevel.Information)
    .Build();

ILogger logger = factory.Create("App");
logger.LogInformation("App", "startup",
    attributes: new Dictionary<string, object?> { ["version"] = "1.0" });

// Capture structured entries in a test.
var captured = new List<ILoggerEntry>();
using var debugProvider = new DebugLoggerProvider(new DebugLoggerOptions
{
    Writer = captured.Add,
});
```
