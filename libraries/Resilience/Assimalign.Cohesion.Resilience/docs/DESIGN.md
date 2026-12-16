# Assimalign.Cohesion.Resilience Design

## Design Intent

The base package focuses on composition rather than policy. It defines how strategies wrap callbacks, how outcomes are represented, and how the pipeline is built so focused sibling packages can contribute concrete behaviors.

## Architecture

- ResiliencePipelineBuilder composes strategies from the outside in and produces executable pipelines.
- Outcome and IResilienceContext give every strategy a shared execution contract.
- Concrete policies such as retry and timeout are intentionally pushed into sibling packages that extend the base builder.

## Layout Example

```text
Assimalign.Cohesion.Resilience/
  src/
    Assimalign.Cohesion.Resilience.csproj
    Abstractions/
    Delegates/
    Exceptions/
    Extensions/
    Internal/
    Properties/
    ValueTypes/
  tests/
  docs/
    OVERVIEW.md
    DESIGN.md
```

## Example 1: Add a custom strategy to the pipeline

```csharp
IResiliencePipeline pipeline = new ResiliencePipelineBuilder()
    .UseStrategy(async (callback, context, state) =>
    {
        try
        {
            await callback(context, state);
            return Outcome.Success;
        }
        catch (Exception exception)
        {
            return Outcome.Failure(exception);
        }
    })
    .Build();
```

## Example 2: Compose the base pipeline with strategy packages

```csharp
IResiliencePipeline pipeline = new ResiliencePipelineBuilder()
    .UseRetry(options =>
    {
        options.MaxRetryAttempts = 3;
    })
    .UseTimeout(options =>
    {
        options.Timeout = TimeSpan.FromSeconds(2);
    })
    .Build();
```

## `Outcome` is a C# 15 custom union (2026-12-11)

`Outcome<TResult>` and `Outcome` are union types in the C# 15 sense: each is a `readonly struct` marked
`[System.Runtime.CompilerServices.Union]` that implements `IUnion`. The compiler gives them what it gives a
`union` declaration: an implicit conversion from each case type, type patterns that test the contents, and an
exhaustiveness check on `switch`.

| Type | Case types | Success | Failure | `default` |
|---|---|---|---|---|
| `Outcome<TResult>` | `TResult`, `Exception` | the result, even `null` | the exception | holds neither |
| `Outcome` | `Exception` | no contents | the exception | a success |

```csharp
Outcome<int> outcome = await strategy(callback, context, state);

string text = outcome switch
{
    int value => $"got {value}",
    Exception exception => $"failed: {exception.Message}",
    null => "no value",
};
```

**Why a hand-written `[Union]` struct and not the `union` keyword.** A `union` declaration cannot declare
instance fields: it stores one `object?`. `Outcome` needs three things that storage cannot hold:

- the `ExceptionDispatchInfo` captured when the failure is created, so `ThrowIfException` rethrows with the
  original stack trace;
- a success flag, so a successful `null` result is still a success. With a single `object?`, a `null` result
  and an empty outcome are the same value;
- a typed `TResult` field, so a value-type result is never boxed. The struct also implements the non-boxing
  access pattern (`HasValue` and one `TryGetValue` per case type), so `outcome is int value` does not box either.

**The `null` arm.** `Value`, `HasValue` and `TryGetValue` follow the compiler's union rules: `Value` is `null`
when there are no contents, and `TryGetValue` succeeds only for non-null contents. So a pattern `switch` reaches
its `null` arm for a successful `null` result and for `default(Outcome<TResult>)`, and for every success of the
non-generic `Outcome`. When every case type is non-nullable (`Outcome`, or `Outcome<TResult>` with a non-nullable
`TResult`), the compiler does not warn when that arm is missing, and the `switch` then throws
`SwitchExpressionException`. Write the `null` arm. `IsSuccess(out TResult result)`
is the member that counts a `null` result as a success; `TryGetValue(out TResult value)` is the member the
compiler uses for patterns, and it does not.

**An empty outcome is an error at the pipeline boundary.** A strategy that returns `default(Outcome<TResult>)`
makes `IResiliencePipeline<TResult>.ExecuteAsync` throw `InvalidOperationException`
(`OutcomeEmpty`).

Union conversion supports an interface `TResult`. Use a `switch` expression or statement over
the case types, or match a case with a type pattern.

## Build-generated resources (#1467)

Exception messages are held in `src/Properties/ErrorMessages.resx`. The internal `ErrorMessages` accessor is generated in the project
root namespace by MSBuild's GenerateResource task through
`build/Targets/Build.ErrorMessages.targets`. The generated source stays under
`obj/`; no checked-in designer or Visual Studio custom tool is required. Ordinary
`dotnet build`, CI and NativeAOT publication use the same embedded resources.
Existing message text is preserved.

## Operation key formatting (#1472)

`OperationKey.ToString()` returns the stored text or an empty string for `default`.
