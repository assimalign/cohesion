# Assimalign.Cohesion.Configuration Design

## Design Intent

This package is the hub for the configuration stack. Providers are composed through builders, loaded through a common context, and surfaced as a hierarchical key and value model.

## Implementation Note

Examples below document the intended public shape; some members still throw NotImplementedException today.

## Architecture

- ConfigurationBuilder gathers provider factories and builds a configuration snapshot.
- ConfigurationManager extends that flow for longer-lived provider orchestration.
- Keys, paths, sections, values, and provider abstractions keep the rest of the configuration family consistent.

## ConfigurationManager lifecycle

`ConfigurationManager` loads providers as they are added. Calling `Build` or `BuildAsync` through
`IConfigurationBuilder` waits for any registration in progress to finish, then closes registration
and returns the manager. `BuildAsync` honors its cancellation token while waiting. Repeated builds
return the same manager, and building a disposed manager throws `ObjectDisposedException`.

Once registration closes, every `AddProvider` overload checks for null arguments first, then
throws `InvalidOperationException` without invoking a factory or loading or disposing a supplied
provider. Reads, indexer writes, provider access, enumeration, and disposal all continue to work
after a build.

## Key Identity

`Key` compares its character span, so `default(Key)`, an empty string, a null string passed to
the string constructor, and an empty span all represent the same empty key. Ordinal hashing
uses that same span, including its empty representation. `KeyComparer` delegates key hashing
to the selected comparison and hashes alternate spans with the matching string comparison,
so dictionary lookups agree for constructed keys, default keys, and alternate spans.

`default(Key)` has the ordinal hash of the empty string. Dictionaries and sets treat default and
constructed-empty keys as one key.

## Key construction and nullable comparisons

Validating a key scans its span before formatting an exception message. A valid string-backed
key retains its immutable input string; the span constructor copies its input once to own it.
Delimiter rejection and the null-as-empty string-constructor behavior remain unchanged.
Exception messages for this path and the key JSON converter live in `Properties/ErrorMessages.resx`.

Nullable comparison operators compare the underlying keys directly, without boxing. Equality
and inequality are complements, including one-null operands and default versus empty keys
(#1679).

## Layout Example

```text
Assimalign.Cohesion.Configuration/
  src/
    Assimalign.Cohesion.Configuration.csproj
    Abstractions/
    Decorators/
    Exceptions/
    Extensions/
    Internal/
    Properties/
    ValueObjects/
  tests/
  docs/
    OVERVIEW.md
    DESIGN.md
```

## Example 1: Build from custom providers

```csharp
var builder = ConfigurationBuilder.Create(options =>
{
    options.LoadTimeout = TimeSpan.FromSeconds(5);
});

builder.AddProvider(context => new MyConfigurationProvider());

Configuration configuration = builder.Build();
```

## Example 2: Async build path

```csharp
var builder = new ConfigurationBuilder();

builder.AddProvider(context => Task.FromResult<IConfigurationProvider>(new MyConfigurationProvider()));

Configuration configuration = await builder.BuildAsync(cancellationToken);
```
