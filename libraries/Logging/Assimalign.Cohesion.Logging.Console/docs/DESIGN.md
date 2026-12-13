# Assimalign.Cohesion.Logging.Console Design

## Design Intent

Console rendering is intentionally simple. The provider's job is to:

1. Decide whether an entry should be written at all (level guard).
2. Pick the appropriate writer (`Output` for non-errors, `ErrorOutput` for errors).
3. Render the entry and flush.

Everything else (filtering, scope chaining, fan-out across multiple providers) is the
factory's responsibility; the console provider does not duplicate that logic.

## Render Format

The console and debugger providers compile the same stateless renderer from Logging's
`Formatting` shared-source module. The first line contains the entry's local timestamp in
invariant `HH:mm:ss.fff` format, the level padded on the right to five characters, the category,
and the message. The renderer drops a leading `Assimalign.Cohesion.` when text remains.
Filter rules use the full category.

```text
16:43:16.123 INFO  Http.Connections: Listener 0HN8… listening on http://127.0.0.1:5080 (HTTP/1.1)
```

When enabled, `IncludeAttributes` adds comma-separated `key=value` pairs with `null` for
null values. `IncludeParentId` adds `parentId=…` on the same line or on its own when there
are no displayed attributes. Both options default to `false`. `IncludeException` defaults to
`true` and writes `exception.ToString()` when present. Each continuation line starts with
19 spaces so it aligns with the category, including each individual exception line.

Custom formatters receive the original entry and selected writer and control the output.

## Concurrency

A single `Lock` instance inside the provider serializes writes so concurrent log calls do not
interleave on the same writer. Writes flush after each entry; callers may share
`Console.Out` / `Console.Error` with other components without worrying about half-written
lines from the logger.

Disposal flushes both writers and flips a disposed flag; further calls become no-ops, and
subsequent `Create` calls throw `ObjectDisposedException`.

## Scope Behavior

`BeginScope` emits the seed entry through the standard write path so the developer sees
"scope opened" events in the console. Scoped loggers also pass through subsequent entries.
The composite layer handles parent-id stamping; the console provider just renders whatever
arrives.

If the supplied `Formatter` throws, the provider swallows the exception so a bad formatter
cannot bring down the logging pipeline.

## AOT and Trimming

- No reflection, no dynamic dispatch.
- The renderer uses `TextWriter` directly; no JSON / serializer assemblies are pulled in.
- Suitable for NativeAOT publish without additional roots.

## Layout

```text
Assimalign.Cohesion.Logging.Console/
  src/
    Assimalign.Cohesion.Logging.Console.csproj
    ConsoleLoggerProvider.cs
    ConsoleLoggerOptions.cs
    Internal/
      ConsoleLogger.cs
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
    .AddProvider(new ConsoleLoggerProvider(new ConsoleLoggerOptions
    {
        IncludeParentId = true,
        IncludeAttributes = true,
    }))
    .SetMinimumLevel(LogLevel.Information)
    .Build();

ILogger logger = factory.Create("App");
logger.LogInformation("App", "started", new Dictionary<string, object?> { ["version"] = "1.0" });

using IScopedLogger scope = logger.BeginScope("App", "request scope");
scope.LogWarning("App", "slow response", attributes: new Dictionary<string, object?> { ["ms"] = 1200 });
```
