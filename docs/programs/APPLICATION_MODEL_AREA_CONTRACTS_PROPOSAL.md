# Application model: area contracts and format-neutral content (proposal, 2026-11-04)

**Status:** Proposal, awaiting the owner · **Created:** 2026-11-04 · **Owner:** Chase Crawford
**Scope:** `libraries/ApplicationModel/**`, `resources/Web/**` as the worked case, then every area's integration, the
platform pairs in `cohesion-platforms`, `.claude/rules/resource-areas.md`, `.claude/rules/build-system.md`, and
`build/Targets/Build.Rules.targets`.
**Relation:** replaces the typed-descriptor part of `APPLICATION_MODEL_TYPED_RESOURCES_PROPOSAL.md`, whose attachment
ledger the owner dropped on 2026-11-03.

Tags: [Certain] read in the code, or compiled where it says so; [Likely] a strong inference; [Guessing] filling a gap.
**Nothing here is built.** Apart from one compiled spike of the API shape (§2) and a hash reproduced by hand (§5), every
claim comes from reading the code.

## 1. Read this first

1. **Typed definitions alone will not make the model declarative.** [Certain] A gateway program cannot say what a
   resource's CORS policy is. `cors` is reachable only at run time, through `gateway.ExecuteAsync("Web", "orders-api",
   "cors", context)`, with content the caller must serialize, for a type (`WebCorsPolicy`) that is internal. Typed verbs
   over that would be nicer strings. The center of this design is a capability the model lacks: **declared state** (§7).
2. **After this whole program, `cors` is the only shipped action you can declare.** [Certain] `WebCorsAction` is the only
   shipped `IApplicationInstanceAction`, and `AddCors` the only verb that registers a setting; an application's own contract
   can declare its own actions (§3). The other 17 contracts start as `Add<Area>` and `Endpoint`: compile-time names, not
   declarations, until their area programs have something to configure (§10). The domains scaffold does not use CORS at all.
   Beyond `issuer` in chunk 7, what it declares (five `AfterDeploy` calls, the `address` output, `WithLoadBalancer`,
   `WithHostNetwork`, `Zones:*`, `Peers:*`) needs a live path, platform work, and area programs that §13 does not schedule.
   This is the foundation for that, not the delivery of it.
3. **Every edit to a resource's own declared state is a rollout, and that is the recommendation.** [Certain] A declared
   value travels as settings with the deployment, so changing a CORS origin rolls the pods and clears operator writes on
   every action of that resource. My first draft wrote values live to running instances instead. Review traced nine classes
   of failure to that path (§12), so I deleted it. Restart-applied by default is also the leaning you recorded on
   2026-10-28. No chunk here builds the live opt-in you paired it with.
4. **One bad value is expensive, and some non-enforcement stays silent.** [Certain] The contract catches only `*` with
   credentials. `Origins = ["shop.example"]` passes declaration, the instance refuses it, and the whole gateway run ends
   (G20), with operator writes on that resource already cleared. Separately, an image older than this work, or a program
   that never calls `UseCors()`, leaves a declared policy unenforced while the gateway reports ready (§11).
5. **Your first rule reverses your own decisions, and I agree with reversing them.** [Certain] Web W5 hid the action
   types, W6 made them JSON per action context, and the area record says "an area ships no definition or provider
   package" (`docs/libraries/ApplicationModel/DESIGN.md` §7). W6's objection was that public content types make a
   platform track every area's types. Format-neutral converters remove that objection (§5). The cost is real:
   `WebCorsPolicy` becomes public API, and its shape becomes a compatibility promise between a gateway and an image
   built at different times.
6. **Two projects puts `ApplicationModel.Definition` in every instance's closure.** [Certain] The contract needs
   Definition for its verbs, and the instance project needs the contract's types. [Likely] It is present but never
   loaded, because nothing an instance touches names a Definition type, and NativeAOT trims it; a test has to prove that
   (§13). Hosting D16 says the instance "loads neither the builder nor the validated model". Decision 1 has the
   alternative.
7. **I disagree with adding converters to the serializer as it stands.** I disagree because `Serialize<T>(T)` makes
   each serializer responsible for each type, so a converter is written once per type per format, and the contract
   package must reference every format. Here's what I'd do instead: converters target one neutral value
   (`ApplicationContentValue`) and the serializer only turns that value into bytes, so N types and M formats cost N + M.
   The risk in your approach is that JSON leaves the interface but stays in every contract package, and the gateway
   program still cannot look inside a value, which it must do to find output bindings (§6).
8. **JSON leaves the contracts; it does not leave the platforms.** [Certain] Every platform still speaks the same JSON, from
   one package, with bytes frozen by Protocol P1. Only a non-JSON test serializer in chunk 1 proves the seam is real.
   [Certain] The build also generates a `[JsonConverter]` and a public converter class on all 14 value types in the root,
   Definition, and Protocol, so taking JSON out of the root takes decision 6, which I recommend. Application authors lose
   the source-generated context on `AddAction` and write one converter per action type, by hand until the generator
   lands in chunk 7.
9. **Review found a live bug unrelated to this design.** [Certain] Out of process, a dropped instance never restores the
   state the gateway recorded. The channel answers its publication for it, so the next renewal returns true and the
   instance keeps its old value while the gateway lists it as registered. This breaks G38's "no instance stays registered
   without the write" today, for operator writes. It needs its own fix in `cohesion-platforms` (§11).
10. **Generic chaining no longer needs a breaking change.** [Certain] Your `IApplicationResourceDefinitionDescriptor` keeps the type
    through a chain with no change to what today's interface declares (§8). It costs a small interface and internal class per
    area. This supersedes what I told you on 2026-11-03.

## 2. Where the current design falls short

| Capability | Infrastructure languages | Cohesion today | Proposed |
| --- | --- | --- | --- |
| Resource type | Bicep `'Microsoft.Network/...@2023-…'`, Pulumi `new Bucket(...)`, Aspire `AddRedis(...)` | Two strings: `AddResource("Web", "orders-api")` | `builder.AddWeb("orders-api")` |
| Inputs | Properties from a schema, checked before deploy | `WithSetting(string, string)`; `WithExtension(..., JsonElement)` | `WebResourceProperties` |
| What a resource holds | The entire language | Cannot be declared (§1.1) | `Cors = new() { ... }` |
| Outputs | Terraform `aws_lb.edge.dns_name`, Bicep `stg.properties...` | `Output("issuer")`: unchecked, fails the run with `OutputMissing` | `users.Endpoint` now; `identity.Issuer` in chunk 7 |
| Composing a value | Terraform and Bicep interpolate; Pulumi `Output.Format($"...")`; CDK string tokens | Impossible: a setting is a value or an output, never both | `$"{users.Endpoint}/v1"` |
| Order from references | All of them | Yes, for settings. Keep it | Same, and state orders the same way |
| A resource someone else deployed | Terraform `data`, Bicep `existing`, Pulumi `StackReference` | `tenant.Output("Web", "orders-api", "endpoint")` | `tenant.Web("orders-api").Endpoint` |
| Deleting a line | Removes or reverts it | Removes a resource; state has no line to delete | Replaced instances return to the program's value (§7) |
| What a plan shows | Attribute-level diff, what-if, preview | `None`, `Create`, or `Update` | Each leaf is a setting, so a diff is cheap; `plan` itself is not built (§11) |

**Before**, as far as it can go today:

```csharp
ApplicationGatewayBuilder builder = ApplicationGateway.CreateBuilder("shop");
builder.UseKubernetes(kubernetes => kubernetes
    .AddImage("Web", "users-api", "registry.example/users-api:1.0")
    .AddImage("Web", "orders-api", "registry.example/orders-api:1.0"));

IApplicationResourceDefinition users = builder.AddResource("Web", "users-api")
    .WithSetting("Logging:LogLevel:Default", "Information");

IApplicationResourceDefinition orders = builder.AddResource("Web", "orders-api")
    .WithSetting("Users:Url", users.Endpoint)   // "/v1" cannot be appended
    .WithReplicas(2);

await using ApplicationGateway gateway = builder.Build();
await gateway.StartAsync();

// CORS: after the run starts, with the policy's JSON written by hand, and gone at the next new revision (G12).
await gateway.ExecuteAsync("Web", "orders-api", "cors", ApplicationActionContext.Create(
    ApplicationActionOperation.Write, serializer, """{ "origins": [ "https://shop.example" ] }"""u8.ToArray()));
```

**After:**

```csharp
ApplicationGatewayBuilder builder = ApplicationGateway.CreateBuilder("shop");
builder.UseKubernetes(kubernetes => kubernetes
    .AddImage(WebResourceContract.Provider, "users-api", "registry.example/users-api:1.0")
    .AddImage(WebResourceContract.Provider, "orders-api", "registry.example/orders-api:1.0"));

IWebResourceDefinition users = builder.AddWeb("users-api", new()
{
    Settings = { ["Logging:LogLevel:Default"] = "Information" },
});

IWebResourceDefinition orders = builder.AddWeb("orders-api", new()
{
    Cors = new() { Origins = ["https://shop.example"], Methods = ["GET", "POST"] },
    Settings = { ["Users:Url"] = $"{users.Endpoint}/v1" },
}).WithReplicas(2);

await using ApplicationGateway gateway = builder.Build();
await gateway.RunAsync();
```

[Certain] The declaration shape compiles and runs on SDK 10.0.403, the one the repository's `global.json` rolls forward to:
the target-typed literal, the indexer and collection initializers, the output inside an `Origins` list, the interpolation,
and `.WithReplicas(2)` keeping the typed definition. The spike has stand-in types, not the real packages.

**`Cors` replaces the whole default policy.** State is a whole value per action (Hosting D3). A member you do not name
takes the record's default, and `Origins = []` declares no default policy, erasing the program's. It reads like an
overlay, and it is not one.

The resource's own `Program.cs` does not change:

```csharp
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(cors => cors.Options.AddDefaultPolicy(policy => policy.WithOrigins("https://localhost")));
builder.Services.AddResource("orders-api", resource => resource.UseKubernetes());
```

## 3. Two projects in each area

The graph shows who references whom; an arrow means "references". The contract reaches the gateway program without any
Web code, the instance project reaches both the contract and the runtime, and only the platform pair and the gateway
itself touch JSON.

```mermaid
flowchart LR
    Root["ApplicationModel: identity and content vocabulary"]
    Def["ApplicationModel.Definition"] --> Root
    Proto["ApplicationModel.Protocol"] --> Root
    Json["ApplicationModel.Protocol.Json"] --> Proto
    Host["ApplicationModel.Hosting"] --> Proto
    GW["ApplicationModel.Gateway"] --> Def
    GW --> Proto
    GW --> Json
    Contract["Web.ApplicationModel: the contract"] --> Def
    Instance["Web.Hosting.ApplicationModel: the instance publisher"] --> Contract
    Instance --> Host
    Instance --> WH["Web.Hosting, Web.Cors"]
    GatewayProgram["The gateway's Program.cs"] --> Contract
    GatewayProgram --> GW
    Platform["A platform pair, such as Kubernetes"] --> GW
    Platform --> Host
    Platform --> Json
```

| Project | Holds | May reference | Reaches its consumer through |
| --- | --- | --- | --- |
| `Assimalign.Cohesion.Web.ApplicationModel` (new) | Provider name and state contracts, content records and their converters, the typed definition, verbs | `ApplicationModel.Definition` and other areas' contract packages only (COHRES005, new) | A package for a gateway program; a private `App.Web` member for an instance |
| `Assimalign.Cohesion.Web.Hosting.ApplicationModel` (existing) | `AddResource`, the actions, the mapping between `WebCorsPolicy` and `Web.Cors` | As today, plus the contract | `App.Web` |

A gateway image carries the contract and no Web code: not `Web.Hosting`, `Web.Cors`, or the `App.Web` framework. That is
why the contract may not reference its own area's root or features, and why COHRES005 has to exist: [Certain] nothing
stops that reference today, and `Web.Cors` would bring `Web.Routing`, `Http`, and `Web.Server` with it.

**Framework delivery.** [Certain] Only an area-list entry passes the closure tests with no test edit. A kernel root makes
Definition public in every SDK's reference pack and breaks two pinned assertions (`FrameworkManifestTests.cs:42-66`,
`:76`). So both the contract and Definition go in each `App.<Area>` list as `CohesionFrameworkPrivateAssembly`: in the
list's private group if it has one (Database), otherwise in its existing group. A new group trips `:629-633` only where an
existing group mixes kinds. [Likely] Private works because no instance compile names a contract type: `WebCorsAction` is
internal and `Program.cs` does not change.

**What one contract touches.** [Certain] All of these are enforced or required, and the name itself passes COHRES001-004,
COHLIB001, and COHNS001 (with `<RootNamespace>` set):

- The csproj, the `resource-web.yml` matrix, and `CohesionPackaging.psm1`.
- The framework list entries above, and the `Web.Hosting.ApplicationModel` reference.
- `docs/DEPENDENCIES.md`, through its generator.
- `docs/EVENT_SOURCES.md`, for Web only: `WebEventSourceConformanceTests` fails without a row.
- Three `.slnx` files, `docs/OVERVIEW.md`, `docs/DESIGN.md`, the area README's project map, and a test project.
- For other areas, the `sdk-smoke.yml` filter at `:26` and `:72`, which today matches only `.Hosting.ApplicationModel`.
- `sdk-smoke.yml`'s two package lists, for the package-only test in §13.

`ApplicationModel.Protocol.Json` needs the same onboarding plus `tooling-templates.yml` and a package item in
`cohesion-platforms`. COHPLT001 there already rejects `.ApplicationModel` names on shipped platform packages, which
agrees with this design: platforms never see a contract.

The contract pattern is not area-only. An application with actions of its own can ship a contract project that its
gateway and its program both reference.

## 4. The contract and the instance

[Certain] `WebCorsPolicy` moves as is. Its six members and its wire form do not change; only `internal` does.

```csharp
namespace Assimalign.Cohesion.Web.ApplicationModel;

public static class WebResourceContract
{
    public static ProviderName Provider { get; } = "Web";

    public static ApplicationStateContract<WebCorsPolicy> Cors { get; } =
        ApplicationStateContract<WebCorsPolicy>.Create("cors", new WebCorsPolicyConverter());
}

public sealed class WebResourceProperties
{
    public WebCorsPolicy? Cors { get; init; }
    public ApplicationResourceSettings Settings { get; } = new();  // keeps insertion order: order is in the fingerprint
}

public interface IWebResourceDefinition : IApplicationResourceDefinitionDescriptor
{
    ApplicationResourceOutput Endpoint { get; }
}

internal sealed class WebResourceDefinition(IApplicationResourceDefinition definition) : IWebResourceDefinition
{
    public IApplicationResourceDefinition Definition { get; } = definition;
    public ApplicationResourceOutput Endpoint => Definition.Endpoint;
}

public static class WebResourceModelExtensions
{
    extension(IApplicationModelBuilder builder)
    {
        public IWebResourceDefinition AddWeb(ResourceName name, WebResourceProperties? properties = null)
        {
            IApplicationResourceDefinition definition = builder.AddResource(WebResourceContract.Provider, name);
            definition.WithSettings(properties?.Settings);
            if (properties?.Cors is { } cors)
            {
                definition.WithState(WebResourceContract.Cors, cors);
            }

            return new WebResourceDefinition(definition);
        }
    }

    extension(IApplicationModelParent parent)
    {
        public IWebResourceReference Web(ResourceName name) => new WebResourceReference(parent, name);
    }
}
```

`AddResource` stays as the raw path, as `IWebApplicationBuilder.AddFeature` does for a feature no package ships a verb
for. A contract's verbs are built on it, so a resource with no contract can still be declared.

**The converter** reads members by key, takes the record's default when one is absent, accepts `Null` for a list or a
nullable member, range-checks integers, and throws only `ApplicationContentException`. Its `ToContent` also refuses a
literal `*` with credentials, so that mistake fails at declaration, on every platform, before anything deploys. That
duplicates one CORS rule, because the contract cannot call `Web.Cors`. Everything else stays the instance's to refuse.

**Contract changes.** A member added after a contract ships is omitted at its default, so existing declarations keep
their bytes; a new default-valued leaf would otherwise roll every user of the contract. An older image ignores a member it
does not know, so a member whose absence weakens behavior, and any change an older image cannot read, is a new action name,
such as `cors-v2`. There is no version field.

The instance side loses its serialization. `WebCorsAction` goes from 87 lines to this:

```csharp
namespace Assimalign.Cohesion.Web.Hosting.ApplicationModel.Internal;

internal sealed class WebCorsAction(IWebApplicationSetting<CorsPolicy?> setting)
    : ApplicationInstanceStateAction<WebCorsPolicy>(WebResourceContract.Cors)
{
    protected override WebCorsPolicy Current => WebCorsPolicyMapping.FromPolicy(setting.Value);

    protected override ValueTask ApplyAsync(WebCorsPolicy value, CancellationToken cancellationToken)
    {
        setting.Set(WebCorsPolicyMapping.ToPolicy(value));
        return ValueTask.CompletedTask;
    }
}
```

`ApplicationInstanceStateAction<TState>` is new in `ApplicationModel.Hosting`. It implements
`IApplicationInstanceAction` and `IApplicationInstanceActionState` from the contract: name, `ReadWrite`, reads, writes,
snapshots, and restores. It converts `ArgumentException` and `InvalidOperationException` from `ApplyAsync` into
`ApplicationContentException`, as `WebCorsAction` does by hand today, so a refusal reports `Rejected` instead of escaping.
`WebResourceJsonContext` and the `JsonSerializerContext` parameter of `AddAction` are deleted.

**Who converts what:**

| Step | Who | With |
| --- | --- | --- |
| `Cors = new() { ... }` to a value | The contract's verb, then `WithState` flattens it to settings | `WebCorsPolicyConverter` |
| Settings back to a value, then to `WebCorsPolicy`, on the instance | `ApplicationInstanceService`, then `ApplicationInstanceStateAction<T>` | The same converter |
| A typed operator call and its answer | `gateway.WriteAsync(orders, WebResourceContract.Cors, policy)`, `ReadAsync` | The same converter |
| A value to bytes, and back | The platform, if its channel crosses a process | Its `IApplicationContentSerializer` |

Neither the gateway's model nor the instance's actions hold a serializer any more. That is your rule 1 and rule 2 in one
table.

## 5. Content: value, converter, serializer

```csharp
// ApplicationModel (the root), the only package both a contract and Hosting can see.
// ApplicationStateContract<T>, ApplicationActionContract<TInput, TOutput>, ActionName, and
// ApplicationContentException live here too.
public sealed class ApplicationContentValue
{
    public ApplicationContentKind Kind { get; }  // Null, Boolean, Number, Text, List, Map, Untyped
    public bool IsNull { get; }

    public static ApplicationContentValue Null { get; }
    public static ApplicationContentValue Number(string decimalText);  // keeps the text, so it passes through unchanged
    public static ApplicationContentValue List(IEnumerable<ApplicationContentValue> items);
    public static ApplicationContentValue Map(IEnumerable<KeyValuePair<string, ApplicationContentValue>> members);

    public static implicit operator ApplicationContentValue(bool value);
    public static implicit operator ApplicationContentValue(long value);
    public static implicit operator ApplicationContentValue(double value);
    public static implicit operator ApplicationContentValue(string value);

    // Each throws ApplicationContentException on the wrong kind, which a control plane reports as Rejected.
    public bool AsBoolean();
    public long AsInteger();
    public double AsNumber();
    public string AsText();
    public IReadOnlyList<ApplicationContentValue> AsList();
    public IReadOnlyDictionary<string, ApplicationContentValue> AsMap();

    // The settings form (§7). Both directions live here, so they are tested as a pair.
    public IEnumerable<KeyValuePair<string, string>> ToSettings();
    public static ApplicationContentValue FromSettings(IEnumerable<KeyValuePair<string, string>> settings);
}

public interface IApplicationContentConverter<T>
{
    ApplicationContentValue ToContent(T value);
    T FromContent(ApplicationContentValue content);
}

// ApplicationModel.Protocol: a platform's wire format. Nothing above the platform calls it.
public interface IApplicationContentSerializer
{
    string MediaType { get; }
    ReadOnlyMemory<byte> Serialize(ApplicationContentValue value);
    ApplicationContentValue Deserialize(ReadOnlyMemory<byte> content);
}
```

The value is immutable and closed, so it needs no reflection and stays NativeAOT-compatible. Nothing compares two values,
so it defines no equality. [Guessing] Control plane calls are too rare for a tree's allocations to matter; I have not
measured it.

- **`Number` keeps its decimal text,** so a value crossing the gateway stays exact: `1.10`, `1e3`, and an 18446744073709551615
  all pass through unchanged, and `AsInteger` and `AsNumber` parse on demand. Without this the gateway would rewrite numbers it
  relays today as raw JSON.
- **`Untyped` is what `FromSettings` holds at each leaf,** because settings have no kinds. Only on `Untyped` do `AsBoolean`,
  `AsInteger`, and `AsNumber` parse text (with the invariant culture), and `AsList` and `AsMap` read an empty value as empty.
  Every other kind stays strict, so what the control plane refuses on the wire does not move: `{"origins":""}` stays refused.
- **A converter calls `As*` and branches only on `IsNull`,** for a nullable member.
- **`Map` keeps first-seen order** and `AsMap` enumerates in it. A converter must not depend on it; a serializer must preserve
  it, because member order is the wire bytes. A repeated key throws `ApplicationContentException`.
- **The messages change type.** `ApplicationActionContext.Input` and `ApplicationActionResult.Output` go from
  `ReadOnlyMemory<byte>` to a nullable `ApplicationContentValue`, and `ApplicationActionSnapshot.Value` to a non-null one,
  so an envelope embeds its content in one format instead of assuming it is JSON (`WriteRawValue` today). A result's output
  has three wire states (omitted, `null`, a value), and a snapshot's missing value stays refused while `null` stays a value.
- **The platform owns the format.** Kubernetes and Docker keep JSON as a private choice, in the `_json` field they already
  have, and write the messages through `ApplicationProtocolContent` (manifest, publication, result, and snapshot
  converters, in Protocol). Its readers use `TryCreate` or `TryParse` and throw only `ApplicationContentException`: [Certain]
  the generated JSON converters do that translation today, and an escaped `ArgumentException` would wedge the Kubernetes
  channel on one bad Lease.
- **`InstanceControlPlaneListener` moves its parsing up.** [Certain] It deserializes a body before the control plane now,
  so it must answer `Rejected` on `ApplicationContentException`, or a malformed body becomes a 500 the gateway treats as no
  answer. An empty body maps to a null input.
- **In process passes values.** `Hosting.InProcess` no longer carries protocol JSON and calls the control plane directly.
  `Gateway.InProcess` still has JSON through `Gateway`, for the store and the fingerprint.
- **The wire does not move (Protocol P1), through chunk 6.** Keys stay camel case and enumerations stay names, because the
  converters say so, and `WebCorsPolicy` keeps writing `"preflightMaxAgeSeconds":null`. [Certain] Existing tests pin the
  snapshot list, the publication, and the result, but only round-trip the manifest, so golden bytes for the manifest come
  first.
- **The record file keeps its form.** [Certain] Snapshot values stay base64, so old files whose values are JSON read as
  before. `ApplicationGatewayStoreSnapshotJsonConverter` stays, over JSON bytes from `Protocol.Json`, and must translate
  `ApplicationContentException` to `JsonException`. What ends is the promise that any format survives the record: a value that
  is not JSON now fails the record's load, and `JsonFileApplicationGatewayStoreTests.cs:38-48` has to be rewritten. All 18
  area integrations write JSON today, so no in-repo record holds one.
- **Converters are hand-written first.** The generator (`[ApplicationContent]`, in `Assimalign.Cohesion.SourceGeneration`)
  comes in chunk 7, because application authors need it and 18 area test fixtures already need a converter.

**Where each JSON type goes:**

| Today | After |
| --- | --- |
| `IApplicationResourceDefinition.WithExtension(..., JsonElement)`, `ApplicationResourceExtension.Value` | `ApplicationContentValue` |
| `[JsonConverter]` on `ApplicationActionResult` and `ApplicationActionSnapshot`, and their public converters | Deleted; `ApplicationProtocolContent` |
| `JsonApplicationContentSerializer.Create(params JsonSerializerContext[])`, in Protocol | New `ApplicationModel.Protocol.Json`, `Create()` with no contexts, over `Utf8JsonWriter` and `Utf8JsonReader` |
| `ApplicationProtocolJsonContext`, Web's `WebResourceJsonContext` | Deleted |
| `ApplicationInstanceOptions.AddAction(action, JsonSerializerContext?)`, `.JsonContexts` | `AddAction(action)` |
| `JsonApplicationContentSerializer.Create` in all 18 area integrations | Deleted; `ApplicationInstanceControlPlane.Create(resource)` |
| `IApplicationInstanceActionState`: `GetSnapshot(serializer)`, `RestoreAsync(bytes, serializer)` | `GetSnapshot()` returns a value; `RestoreAsync` takes one |
| `ApplicationInstanceActionState<T>.Create(value, apply)` | Gains a converter. `ApplicationInstanceStateAction<T>` is separate: it keeps no copy, and reads `Current` and writes through `ApplyAsync`, so a snapshot is the policy in effect |
| `ApplicationActionContext.Serializer`, `ReadInput<T>()`, `ApplicationActionResult.Success<T>(T, serializer)` | `ReadInput<T>(converter)`, `Success<T>(T, converter)` |
| `ApplicationGateway.Fingerprint` over `ApplicationResourceManifest` | **Stays JSON, privately.** A DTO in Gateway writes today's exact bytes, so **no resource gets a new revision on upgrade**. [Certain] Hashing the expected JSON by hand reproduces both revisions `ApplicationGatewayCompatibilityTests` pins, and a `Number`'s text keeps a custom extension's value as written |
| `JsonFileApplicationGatewayStore` and its internal context | **Stays.** A JSON file store is JSON, internally, by name |
| `[JsonConverter]` the build generates on every value object (`CodeGenerationCreateValueTypeTask.cs:201`, unconditional) | Opted out for this family, with `ObjectHasJsonConverter="false"` on 14 value types (decision 6). The store gets internal converters for the seven types its record holds, including `OutputName`'s dictionary-key form; the protocol and fingerprint rows above cover the rest, and Definition's `ManifestJsonContext` test is rewritten in chunk 3 |

**Enforcement.** Once chunk 4 lands, a check in `Build.Rules.targets` fails the build when the root, Definition, Protocol,
Hosting, or an area contract names `System.Text.Json`. With decision 6 there is nothing generated for it to skip. It sits
outside the resources-only gate, because four of those projects are under `libraries/`.

## 6. Outputs are placeholders inside ordinary strings

```csharp
public sealed record ApplicationResourceOutput(GatewayName Gateway, ProviderName Provider, ResourceName Name, OutputName Output)
{
    public override string ToString() => $"${{cohesion:{Gateway}/{Provider}/{Name}/{Output}}}";

    public static implicit operator string(ApplicationResourceOutput output) => output.ToString();

    public static bool IsUnresolved(string value);
    public static IEnumerable<ApplicationResourceOutput> Find(string value);
    public static string Replace(string value, Func<ApplicationResourceOutput, string> resolve);
}
```

CDK does this: its tokens are placeholders encoded in strings and resolved later. It gives Cohesion three things at once:

- **Interpolation with no helper.** `$"https://{ingress.Address}/api"` is plain C#, where Pulumi needs `Output.Format`.
- **One record on both sides.** `WebCorsPolicy.Origins` stays `IReadOnlyList<string>`, and the instance never sees a
  gateway type. Pulumi's way, `Input<T>` members, needs an `Args` type and an output type per record.
- **A binding is found without knowing the type.** `WithState` walks the value's text nodes.

The rules:

- A member that can bind an output is a `string`. [Certain] Every output is a string already
  (`GetResourceOutputsAsync` returns `IReadOnlyDictionary<OutputName, string>`), and the grammar of the four names excludes
  `/` and `}`, so a placeholder parses one way.
- A contract record does not validate in `init`. `new Uri(users.Endpoint)` throws at declaration, which is at least
  loud. Code that must inspect a value checks `IsUnresolved` first (CDK's `Token.isUnresolved`).
- Text that contains `${cohesion:` and is not a placeholder fails `Build()`.
- **`ApplicationResourceSetting` keeps `(Name, Value, Output)`,** so existing fingerprints do not change. A whole
  placeholder normalizes to `Output`, in `WithSetting(string)` and in `ApplicationModel.Copy`. `Value` holds a placeholder
  only when it is mixed with text. This narrows Definition D17.
- Mixed text needs teaching at five sites: `WithSetting(string)`, which adds no dependency today; `ApplicationModel.Copy`;
  `JoinAsync`; `JoinParentAsync`; and `ResolveSettings`. Shipped libraries cannot share internals, so `Find` and `Replace`
  are public on the record.
- The existing rules carry over: an output of this gateway's resource orders the deployment, of this resource itself
  fails, and of any gateway other than this one and its parent fails. **A mutual binding fails at the call**, so a
  declared state value that closes a cycle has no form until a live path exists.
- A placeholder in an extension value fails `Build()`. Extensions are part of the definition, so they stay literal.
- `gateway.WriteAsync` refuses a value holding a placeholder before the call. Otherwise the literal text could be recorded
  and restored on every instance.

A browser origin is a literal until an ingress output exists: [Certain] on Kubernetes the only output is cluster DNS
(`KubernetesWorkload.cs:253-256`).

**A contract names its outputs**, so `identity.Issuer` replaces `Output("issuer")`. [Certain] Every provider reports only
`endpoint` today, which is why the scaffold's `issuer` fails with `OutputMissing`. Instance-reported outputs are what make
it real, and they are not in Web's scope. They come in chunk 7 with their own decisions: `ApplicationInstanceManifest`
gains an optional key, which needs Protocol P1 amended to allow optional additive keys and the record's writer to omit it
when empty; only manifests repeating the plan's deployment count; and a `None` plan has to wait for one, because its gate
opens with no publication.

## 7. Declared state is typed settings

A typed property becomes ordinary settings, one per leaf, under a reserved prefix:

```text
Cohesion:State:cors:allowCredentials  = false
Cohesion:State:cors:exposedHeaders    =
Cohesion:State:cors:headers           =
Cohesion:State:cors:methods:0         = GET
Cohesion:State:cors:methods:1         = POST
Cohesion:State:cors:origins:0         = https://shop.example
```

**The gateway side is one method.** `WithState` converts the value, flattens it with `ToSettings`, and writes the settings:

- Map members are sorted ordinally and list items go by index, so a converter that reorders its members changes nothing. Booleans
  are written in lower case and numbers keep their text.
- An empty list or map, or a map whose members are all omitted, writes its key with an empty value, so `Cors = new()` still
  declares something and a list keeps its indexes. A null member is omitted, so a nullable member must default to null, or
  `WithState` throws naming the action and the member. A null list item fails.
- A map key must match `[A-Za-z][A-Za-z0-9]*` and be unique ignoring case, or `WithState` throws naming the action and the
  key. [Certain] Other keys come back wrong: `a__b` reads as nesting, `404` as a list, and `Foo` overwrites `foo`. A contract
  with data-keyed entries uses a list of records.
- Calling `WithState` again removes everything under that action first.
- Both `WithSetting` overloads refuse the prefix, comparing ignoring case with `__` read as `:`, because
  `Cohesion__State__x` maps to the same variable. `ApplicationModel.Copy` refuses two settings that map to one variable. The
  prefix check stays out of `Create`, because a child's manifest legitimately carries these settings.

**The manifest shape, the record, and the protocol do not change, and the gateway gains no state logic.** [Certain] Each
provider already delivers a setting as `COHESION_CONFIG__<Section>__<Key>` and compares setting values, so a changed value
plans `Update` with a new deployment id on all three platforms. `ResolveSettings` fills placeholders, `DependsOn` orders them,
and `JoinAsync` hands over parent outputs, as for any setting. The G12 refinement in chunk 4 is a separate fix.

**The instance side is one step.** `ApplicationInstanceService.StartingAsync`, before it publishes, reads the variables with
that prefix, calls `FromSettings` for one value per action, and calls `ControlPlane.RestoreAsync` for each. Any status but
`Succeeded` fails the start, naming the action and the reason. Then it publishes as today, and operator snapshots in the answer
restore on top.

- It reads `AppEnvironment.GetValues()`, not `IConfiguration`. [Certain] Only Web and Database load `COHESION_CONFIG__`
  into configuration, and `GetValues` works in all 18 areas and inside an in-process scope, which flows to `StartingAsync`.
- The prefix comes from `AppEnvironment.Variables.Configuration`, because `RuntimeContractTests` rejects the literal in that
  source tree. `docs/RUNTIME_CONTRACT.md:48` will reserve the subtree (§9).
- Grammar: the segment after the prefix is the action; a numeric child must be canonical, contiguous from 0, and sorted
  numerically; a gap, a mix of numeric and named children, or a leaf that also has children fails the start, naming the path.
- The read sits inside the existing `try`, so a refusal resets the lifecycle. It needs a new message, because
  `ResourceStateRestoreFailed` blames the gateway client and `NotFound` carries no reason.

| When | What happens |
| --- | --- |
| First deploy | The variables exist before the process starts, and the restore runs before any service starts, so **the first request has the policy** |
| A value is added or edited | A literal is in the fingerprint, so it is a new definition (G12) and operator writes on **every action of that resource** clear. The plan is `Update`. New instances hold the value before serving; old ones serve until replaced |
| The line is deleted | Its settings disappear, and the plan is `Update`. New instances restore nothing and keep the program's own policy, predicates included. There is no reset, no null, and no tombstone |
| A bound output moves | The value changes and the fingerprint does not, so the plan is `Update` at the gateway's next run and operator state stays (G22). An action an operator wrote keeps the operator's text on top |
| A value binds a parent output | As a setting: the child waits at its join, and a changed value applies at the child's next run (G26). Joins exist only in process (G9), so this does too |
| The gateway restarts | Nothing happens. The values live in the pod spec, the container, or the scope, so losing the record loses operator state only |
| An instance restarts | It restores from its environment, publishes, and restores operator snapshots on top. An old pod has its old environment, so a value it would refuse cannot reach it |
| An operator writes at run time | G38 is unchanged and applies at once. The write lasts until the next new definition that rolls the workload |
| The program has no such action | `RestoreAsync` answers `NotFound`, and the start fails before publishing, naming the action and the likely verb. [Certain] No `AddCors` means no `cors` action (`WebResource.cs:43`) |
| The instance refuses the value | The start fails **before publishing**, so the gate stays shut and the watch fails the step (G36). On Kubernetes and Docker old instances keep serving. In process the old program stopped first, so nothing serves, and the run reports the exception |

**Restoring before publishing is what makes refusal simple.** [Certain] A publication opens the gate before the instance
restores its answer, and on Docker it completes the rollout and removes old containers. Restoring from the environment first
means a refusing instance is never counted anywhere, on any platform.

**Two small platform changes are needed after all.** Neither changes an existing resource's pod template, so neither bumps
`TemplateVersion` and nothing rolls on upgrade:

- **Kubernetes keeps the reason.** [Certain] The watch reads only `Waiting.Reason` and `Waiting.Message`, so the gateway says
  `CrashLoopBackOff` and the action exists only in the pod's log, which a failed `Create` then deletes. Before it throws, the
  watch makes a best-effort `ReadNamespacedPodLogAsync(previous: true, tailLines: 50)` and appends it, as Docker does. The
  gateway's credential needs `get` on `pods/log`. Docker's tail goes from 20 lines to 50, because a refusal's stack nearly
  fills it. A termination message would change the template and keeps only 2048 bytes, which loses the first line.
- **Kubernetes escapes `$` under the reserved prefix.** [Certain] `V1EnvVar.Value` expands `$(VAR)` and reduces `$$`, while
  Docker and in process deliver the text exactly, so one declared value would mean different things per platform. For a
  setting under `Cohesion:State`, write `setting.Value.Replace("$", "$$")` at `KubernetesWorkload.cs:364`. See decision 7.

`ApplicationActionKind.Write` with no state (`flush-cache`) stays imperative and cannot be declared: nothing replays it.
A contract exposes it as `ApplicationActionContract<TInput, TOutput>`, for typed operator calls only.

## 8. Typed definitions, platform verbs, and shared chaining

[Certain] `WithSetting`, `DependsOn`, and `WithExtension` are instance members of `IApplicationResourceDefinition`, and C# binds
them before any extension, so anything derived from it drops to the base interface partway through a chain. The descriptor avoids
that: a typed definition **has** an `IApplicationResourceDefinition` rather than being one, so nothing leaves the interface:

```csharp
public interface IApplicationResourceDefinitionDescriptor
{
    IApplicationResourceDefinition Definition { get; }
}

public interface IApplicationResourceDefinition : IApplicationResource, IApplicationResourceDefinitionDescriptor
{
    IApplicationResourceDefinition IApplicationResourceDefinitionDescriptor.Definition => this;
    // Everything it declares today stays.
}

// ApplicationModel.Definition: the target is a descriptor too, so typed and raw definitions mix.
extension<T>(T resource) where T : IApplicationResourceDefinitionDescriptor
{
    public T DependsOn(IApplicationResourceDefinitionDescriptor target, params Permission[] permissions);
    public T WithSetting(SettingName name, string value);
    public T WithSetting(SettingName name, ApplicationResourceOutput output);
    public T WithExtension(PlatformName platform, ExtensionName name, ApplicationContentValue value);
}

// cohesion-platforms, Gateway.Kubernetes
extension<T>(T resource) where T : IApplicationResourceDefinitionDescriptor
{
    public T WithReplicas(int replicas)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(replicas, 1);
        resource.Definition.WithExtension(KubernetesProtocol.PlatformName, KubernetesWorkload.ReplicasExtension, (long)replicas);
        return resource;
    }
}
```

- **Nothing breaks.** Today's members and raw `AddResource(provider, name)` compile as they are. On a raw definition, an instance
  member still wins, and `raw.DependsOn(typed)` falls through to the extension. `DependsOn` forwards `target.Definition`, so its
  check that the target is a definition of this set passes unchanged.
- **An area writes a small interface and an internal class,** as §4 shows, and repository rule "public APIs use interfaces" holds.
  It gives the area a named place for what only it has: `IIdentityHubResourceDefinition.Issuer`, which a Web definition does not have.
- **The typed definition wraps.** `Set.Resources` holds the inner definition, and `orders.Definition.Name` is how you reach identity.
  A call that takes a resource, such as `gateway.WriteAsync(orders, ...)`, takes the descriptor.
- `WithState` and `WithSettings` are extensions with the same generic receiver. This removes today's
  `JsonDocument.Parse(replicas.ToString(...))`, and the readers at `KubernetesWorkload.cs:309` and `DockerWorkload.cs:276` change with it.

[Certain] Compiled and run with stand-ins that mirror today's interface, on SDK 10.0.403: the literal, then `.WithReplicas(2)`, both
`WithSetting` overloads, and `.DependsOn(users, "users.read")`, ending in an `IWebResourceDefinition`; and typed to raw, raw to typed, and
raw to raw in `DependsOn`. The AOT analyzers report nothing. The native link could not run on this machine, which has no linker
toolchain. The typed parent reference was not in the spike.

## 9. Decisions this changes

[Likely] Reviewers traced each of these; the owning records get updated in the chunk that changes them.

| Decision | Change |
| --- | --- |
| Area DESIGN §7 and §1, `resource-areas.md`, `build-system.md:320`, Sdk.Gateway Tasks DESIGN | Every area ships a contract, and a gateway takes it as a package. The sides "share only the identity and the wire" no longer holds: they share the contract's types. `ApplicationModel.Hosting` itself still never references Definition |
| Web W5, W6; Hosting D12, D21 | Action types are public in the contract. Values and converters replace JSON per action context |
| Root C1, C4, C5 (content), Purpose; Definition D19, D20; Protocol P4; Hosting.InProcess H5; Gateway.InProcess I12 | The root holds the content vocabulary and `ApplicationContentException`. Extensions stop being opaque JSON. In process, content no longer crosses as bytes |
| Definition D17, D16 | A setting's `Value` may mix text and placeholders. State reads back outside configuration binding |
| Definition D23 | Holds. `ActionName` moves to the root so a contract and Hosting both see it; Definition's own output and extension names stay |
| Hosting D4, D11, D16 | A second startup source, the environment, comes before the publication's answer. D16's "loads neither" needs the test in §13 |
| Gateway G11 | Refined: the base64 form stays for compatibility, its reason retires, and every value inside it is JSON |
| Gateway G12 | Refined: clear operator state only when a new definition rolls the workload (§13, chunk 4) |
| Gateway G18, Protocol P1 | Chunk 7 only: a `None` plan waits for an instance-reported output, and P1 allows optional additive keys |
| Gateway G29 | Narrowed: skew stays filtered, except that a declared action an instance lacks fails its start |
| `docs/RUNTIME_CONTRACT.md:48` | Reserves `Cohesion:State` under `COHESION_CONFIG__`. The provider contract also tightens "for example as environment variables" into a requirement |
| Gateway G38, G41; Protocol P1 through chunk 6; Web W4 | **Hold.** Recorded snapshots, fingerprint bytes, wire bytes, and actions from registered settings |

## 10. Beyond Web

Each of the 18 areas gets a contract from a template, as EmailHub templates integrations today: `Add<Area>`,
`parent.<Area>(name)`, and `Endpoint`.

**Typed configuration is the same flatten, once an area has configuration to read.** A contract member need not be an action.
The same `ToSettings` under an area's own keys could turn `WithSetting("Peers:0:Endpoint", "198.51.100.10")` into typed data,
with no instance-side action at all:

```csharp
builder.AddVpnGateway("site-vpn", new()
{
    Peers = [new() { Endpoint = "198.51.100.10", Routes = ["10.20.0.0/16"] }],
});
```

This is what would make the other contracts more than nicer strings, and it is not available yet. [Certain] Only Web and
Database load `COHESION_CONFIG__` into configuration. The other 16 builders have no configuration surface, and VpnGateway and
Rezolvr read no `Peers` or `Zones` key at all: their DESIGN documents say those arrive with each area's program, which this
proposal does not schedule. So the scaffold's `Zones:0:Name` and `Peers:0:*` reach the environment today and nothing reads them.
An area needs a configuration surface, the environment source, and code that reads the keys before a typed member means anything.
The keys also change shape: `Routes = [...]` flattens to `Peers:0:Routes:0`, while the scaffold writes `Peers:0:Routes`.

**A child changing a parent's resource cannot be a setting,** because the target must not redeploy. This is the live path, and
it is the only place one is needed. `AfterDeploy` could stop being a separate verb:

```csharp
// Today's scaffold
api.AfterDeploy(ingress.SetRoutes(routes => routes.AddPath("/api/orders/*", path => path.StripPrefix())));

// A possible form: the backend binding gives the order, so no "after" is needed
ingress.Routes["orders"] = new() { Path = "/api/orders/*", Backend = api.Endpoint, StripPrefix = true };
```

The mechanism stays what you approved: the whole set per caller and action, a leaf step, a refusal fails no resource, sent
again because G12 clears action state. [Certain] Its real cost is more than the verb: a caller on the action context, a parent
call on the join, and a place for the set that G12 does not clear. Without that last part, new ingress pods serve without the
child's routes until its next tick, up to a third of a lease. It also depends on the channel fix in §11 and on G9, which leaves
joins in process only. **I am not designing it here, and §13 does not schedule it.** It needs its own pass; the re-scaffold
keeps it `[proposed]` in whichever form you prefer.

## 11. Limits

- **The live bug.** [Certain] When a renewal comes back unknown, the Kubernetes channel clears the answer, its own watch event
  sees an unanswered Lease, and it publishes for the instance (`KubernetesLeaseChannel.cs:172-175`, `:198-206`). The instance's
  next renewal finds its key and returns true, and the snapshots sit in an annotation nothing reads. Docker has the same shape
  (`DockerChannel.cs:252-255`, `:283-287`). Declared state does not depend on this path, and operator writes do.
- **A refused value ends the whole run,** not one resource (G20). Dependents skip, the channel stops, and any instance that
  restarts waits 60 seconds and fails its start until a run returns. Operator writes are refused too. [Certain] Any crashing
  rollout does this today; a value can now cause it. The converter's check at declaration catches what it can see. Operator
  writes on that resource were already cleared and saved, so reverting the value does not bring them back.
- **An image built before this ships silently ignores a declaration.** [Certain] It never reads the variables, and it publishes
  with the right deployment id, so the gate opens with the policy unenforced. An instance cannot tell "nothing declared" from
  "nothing delivered". See decision 8.
- **A contract cannot promise what a program registered.** The start check catches a missing `AddCors`. It cannot see that
  `UseCors()` was never placed: the action exists, the restore succeeds, and nothing enforces it. [Certain] That gap exists today.
- **Ready means one instance took the value.** [Certain] The gate opens on the first instance, so a tightened policy is not in
  force everywhere when the gateway says ready, and during a rollout a preflight and its request can hit different policies.
- **A stopped rollout can lose capacity.** [Certain] `CreateDeployment` sets no strategy, so a refused value on four or more
  replicas leaves it stopped with 25% fewer old pods. See decision 8.
- **Values are visible** in the pod spec, the container environment, and the program's configuration as `Cohesion:State:*`.
  [Certain] Nothing in the repository reads that section. Secrets stay out, as for any setting; the record holds only the
  fingerprint's hash.
- **The image stays on the platform builder.** `AddImage` is not part of the literal, because it belongs to one platform.
- **`$` outside the reserved prefix stays platform-dependent.** Typed configuration and ordinary settings still expand on
  Kubernetes only (decision 7).
- **Size.** [Likely] About 7,000 leaves reach etcd's default limit, and failure is loud at the apply. CORS is far inside it.
- **A hyphenated action name** becomes a variable name with `-`. [Guessing] Kubernetes accepts it; the pinned client's docs say
  otherwise. `cors` has none, so Web is unaffected. The kind run should cover one before another area relies on it.
- **Predicate CORS policies** read as no origins (Web open question 2), so an operator read and write can still replace one
  silently. A deleted declaration no longer has this problem.
- **Reach does not change.** `tenant.Web("x")` is a typed name. G9 and open question 3 are exactly as they were.
- **`plan` is not built, and no chunk builds it.** Each leaf being a setting makes a useful diff cheap, and it can say what rolls:

  ```text
  ~ Web/orders-api
      cors.origins[1]   + "https://partner.example"       rollout, operator writes clear
      Users:Url         "http://a/v1" -> "http://b/v1"    rollout, state kept (G22)
  ```

## 12. Alternatives rejected

A panel designed four mechanisms, a judge scored them against the code, and two rounds of reviewers tried to break the result.

| Mechanism | Why not |
| --- | --- |
| **Live writes to running instances** (my first draft) | [Certain] A seed recorded for a `None` plan reaches no running pod, and the next run sees no difference. A reset has no durable carrier. A refused value poisons old pods. A pre-plan publisher misses it. No instance, `NotFound`, and no client were unspecified. Binding it to a not-yet-ready output needed a leaf step that could not fail its step. A normalized echo diffs every run, and the fingerprint rollover was false |
| **Per-instance acknowledgement** | A table plus a reconcile loop is a ledger in spirit, which you rejected, and it reverses G38's rejection of keep-and-retry |
| **Pull on renewal** | A lost record resets every running instance, and every gateway restart republishes the fleet |
| **Digest setting plus per-deployment slots** (the panel's winner) | Sound on rollouts, but [Certain] two overlapping gateways on the default store can answer a pod with no value and report it ready. Its fixes pointed to putting the value in the deployment, which removes the slots, the pruning, and the gate change. It is the real alternative in decision 4 |

What the digest design does better: an old image's refusal reaches the gateway by name, values keep their real kinds and arbitrary
map keys, they stay out of the pod spec, and an edit leaves unrelated operator writes alone. What settings do better: no record
growth, old pods hold their own values by construction, and it matches your rule that dependency outputs arrive with the
deployment. Your "gateway changes are a top layer over `appsettings.json`" is met in delivery only: the value replaces a whole
action, and nothing layers.

## 13. Phasing

One library per chunk, but [Certain] `main` cannot stay green between them: the serializer and message changes break Hosting
until chunk 2, Definition's tests until chunk 3, Gateway until chunk 4, and Web's integration and the area tests until chunk 5.
**Chunks 1 to 5 land as one branch, reviewed by chunk.**
[Likely] Blast radius, counting the types §5 changes: about 51 sources in `cohesion`, 11 in `cohesion-platforms`, and at least 63
test files. The re-scaffold does not wait for any of this, because it marks what is unbuilt `[proposed]`.

| # | Chunk | Done when |
| --- | --- | --- |
| 0 | Re-scaffold `examples/architecture/domains` on this design | Reads end to end; nothing builds, as before |
| 1 | Root, Protocol, Protocol.Json: value, settings form, converter, serializer, message converters, onboarding; the generator's opt-out | Golden tests written first show today's wire bytes unchanged, and a non-JSON test serializer round-trips every message, including a result's three output states |
| 2 | Hosting and Hosting.InProcess: value-based control plane, `ApplicationInstanceStateAction<T>`, the environment read, no JSON contexts; each of the 18 areas' `Create` line and two `cref`s | Hosting tests pass |
| 3 | Definition: value-based extensions, `IApplicationResourceDefinitionDescriptor`, placeholders, `WithState`, the prefix guards | Definition tests pass |
| 4 | Gateway and Gateway.InProcess: fingerprint DTO, the store's converters, placeholder scanning, typed `ReadAsync` and `WriteAsync`, the JSON check, and three small fixes: clear state only when a new definition rolls (`GatewayResource.cs:136`, because today a `None` plan splits replicas), save before deploying (closes a crash window and narrows a G35 race), and hold `Writes` around `Plan` (an in-flight write can land across the clear) | Compatibility test pins unchanged, plus a pinned declared-state revision |
| 5 | `Web.ApplicationModel`, COHRES005, §3's touch list, Web's integration moved onto it, and each area's `GreetingAction` test fixture given a converter | Area tests pass, and the acceptance tests below |
| 6 | Platforms: value-based, re-pinned in the same window, the listener, `$` escaping, the Kubernetes log read, the Docker tail | The kind and Docker end-to-end runs pass, including a refused value leaving old instances serving |
| 7 | The other 17 contracts (`Add<Area>`, `parent.<Area>`, `Endpoint`), the converter generator, instance-reported outputs, IdentityHub's `Issuer` | The scaffold's typed names and `issuer` lose `[proposed]` |
| Not scheduled | §10's live path, area programs and their configuration, the `address` output, `WithLoadBalancer`, `WithHostNetwork`, `plan` | The scaffold's five `AfterDeploy` calls, `Zones:*`, `Peers:*`, and its edge verbs stay `[proposed]` |
| Separate | The channel fix (§11), in `cohesion-platforms` | Its own PR; a two-poll test that fails today |

**Acceptance for chunk 5.** A gateway test has to enter an `AppEnvironment` scope built from the settings, because
[Certain] `TestInfrastructure.cs:308` creates the service with no scope and would pass with nothing restored.

1. A gateway declares `Cors`, and the instance's first request has the policy.
2. Changing the value plans `Update` with a new deployment id, and new instances hold it before serving.
3. An operator's write survives a gateway restart on the same definition and clears on a new one.
4. Deleting the line gives replaced instances the program's own policy, including a predicate policy.
5. A program with no `AddCors` fails its start, naming `cors`.
6. `*` with credentials fails at declaration. A value only the instance refuses fails the run naming the action and the reason,
   in process. Old instances surviving a refusal is chunk 6's to prove, on Docker and kind.
7. A fixture in its own process, managed through a stub `IApplicationInstanceGatewayClient` with a declared `cors` in its
   environment, serves a request and then shows no `ApplicationModel.Definition` in `AppDomain.CurrentDomain.GetAssemblies()`.
   An unmanaged fixture would pass with nothing having run, and in process cannot show this: the gateway shares the process.
8. An AOT guard sample publishes with the contract and instance projects, plus a trim-map check for Definition.
9. A package-only consumer on `Sdk.Gateway` takes `Web.ApplicationModel` and has no `Web` or `App` assembly in its output. No
   in-process test can show this, because a resource's frameworks flow into an in-process gateway.

## 14. Decisions for the owner

1. **Two projects, with Definition and the contract as private framework members per area.** Recommended: as you asked. One new
   package per area, 18 in all, and two framework-list lines each. Alternative: a third project for the content types alone,
   which keeps D16 literally true at 36 new packages.
2. **Converters target a neutral value (§5).** Recommended. The alternative is one converter per type per format.
3. **A property literal over fluent verbs for what the area knows.** Recommended: `new() { Cors = ... }`, because the whole
   resource is one expression like HCL or Bicep, with fluent verbs only for platforms, which a contract cannot know.
   Alternative: `.WithCors(...)`, closer to Aspire and today's code, but order-dependent and one verb per property.
4. **Declared state travels as settings, is restart-applied, and orders like a setting.** Recommended: every edit rolls, an
   operator write lasts until the next new definition that rolls, and a mutual binding fails at the call. Alternative: the
   digest and per-deployment slots of §12, which keeps real kinds and arbitrary map keys, keeps values out of the pod spec, and
   leaves unrelated operator writes alone, at the cost of record growth, slot pruning, a gate change, and an open overlap bug.
5. **Placeholders in strings over `Input<T>` members (§6).** Recommended. The risk is a string that is not yet its value.
   `Input<T>` is safer and needs a second type per record, or a generator.
6. **Take the generated `[JsonConverter]` off this family's value objects.** Recommended, because you named JSON in root contracts
   and this is the only JSON the root has: [Certain] its authored source names none. It costs generator metadata and its test, 14 csproj
   attributes, and internal converters for the store. Alternative: leave it, which is cheap and leaves a public
   `ResourceNameJsonConverter` in the root, so your second rule is met for authored signatures only.
7. **Kubernetes escapes `$` only under `Cohesion:State`.** Recommended: nothing existing changes, so nothing rolls. Platform rule 3
   read literally asks for a `TemplateVersion` bump; this skips it because no earlier Deployment can carry the prefix, which is
   the rule's purpose, so it needs your confirmation. Typed configuration and ordinary settings still expand on Kubernetes only.
   Alternative: escape every setting, so one setting means one thing everywhere, with the bump, which rolls every Kubernetes
   resource once and clears its operator writes. [Certain] No code in `platforms/` uses expansion, but a customer's setting could.
8. **Accept two gaps for now.** Recommended, while there are no images older than this in production: an old image silently
   ignoring a declaration, with a minimum framework version stated instead; and 25% lost capacity on a stopped rollout.
   Alternatives: one reserved descriptor in every manifest plus a check in `PublishAsync`, the only gate change Web's scope
   would need; and `MaxUnavailable = 0` on the Deployment.
9. **Decided (owner, 2026-11-05): typed definitions carry their definition through the descriptor (§8).** Recorded because the
   alternative also compiled: a generic `IApplicationResourceDefinition<TContract>`, implemented once in Definition, needs no per-area
   definition type and no wrapper, at the cost of a long type name. It is the fallback if 18 small interface-and-class pairs start to hurt.

## Sources

- Terraform: [references and implicit dependencies](https://developer.hashicorp.com/terraform/tutorials/configuration-language/dependencies), [references to values](https://developer.hashicorp.com/terraform/language/expressions/references)
- Bicep: [resource dependencies](https://learn.microsoft.com/azure/azure-resource-manager/bicep/resource-dependencies), [existing resources](https://learn.microsoft.com/azure/azure-resource-manager/bicep/existing-resource), [best practices](https://learn.microsoft.com/azure/azure-resource-manager/bicep/best-practices)
- Pulumi: [inputs and outputs](https://www.pulumi.com/docs/iac/concepts/inputs-outputs/), [`Output.Format`](https://www.pulumi.com/docs/reference/pkg/dotnet/Pulumi/Pulumi.Output.html), [stack references](https://www.pulumi.com/docs/iac/concepts/stacks/)
- AWS CDK: [tokens](https://docs.aws.amazon.com/cdk/v2/guide/tokens.html), [`Token.isUnresolved`](https://docs.aws.amazon.com/cdk/api/v2/docs/aws-cdk-lib.Token.html)
- Aspire: [connection configuration, `WithReference` and `WithEnvironment`](https://learn.microsoft.com/azure/azure-functions/aspire-integration#connection-configuration-with-aspire)
