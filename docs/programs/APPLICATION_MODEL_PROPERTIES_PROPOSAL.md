# Application model: Properties and Actions (proposal, 2026-11-05)

**Status:** Proposal, awaiting the owner · **Created:** 2026-11-05 · **Owner:** Chase Crawford
**Scope:** `libraries/ApplicationModel/**`, `resources/Web/**`, the 18 area integrations, `cohesion-platforms`, `docs/RUNTIME_CONTRACT.md`.
**Relation:** answers the owner's three items of 2026-11-05 and reworks §4 to §8 of `APPLICATION_MODEL_AREA_CONTRACTS_PROPOSAL.md` ("AC"). AC's §7 failure table, §11 limits, and §12 rejected alternatives still stand except where this says otherwise.

Tags: [Certain] read in the code, or compiled and run where it says so; [Likely] a strong inference; [Guessing] filling a gap.
**The design is scaffolded, unstaged, in the root, Protocol, Definition, and Hosting; nothing else is migrated.** See "State of the scaffold" in §0. The spikes use stand-in types, not the real packages, and ran on no real platform.

## 0. The owner's runtime model (2026-11-06), which overrides the rest

**The owner rejected the reference design and a callback run at the call. Sections 1 to 14 predate this. The last table here lists what it supersedes, and they get rewritten once the findings below are settled.** Spike results elsewhere in this document prove the reference design. `spike7/` (§14) proves this model with the context below, on stand-in types with no real platform.

```csharp
IApplicationResourceDefinition users = builder.AddResource<WebResourceProperties>("users-api", async (context, cancellationToken) =>
{
    context.Properties["Logging:LogLevel:Default"] = "Information";
});

IApplicationResourceDefinition orders = builder.AddResource<WebResourceProperties>("orders-api", async (context, cancellationToken) =>
{
    context.Properties.Cors = new() { Origins = ["https://shop.example"], Methods = ["GET", "POST"] };
    context.Properties["Users:Url"] = $"{context.GetResource(users).Endpoint}/v1";   // the real value: DependsOn waited for users-api
}).DependsOn(users).WithReplicas(2);

IApplicationResourceDefinition logs = builder.AddResource("LogSpace", "logs");
builder.AddResource("ConfigurationStore", "config", async (context, cancellationToken) =>
{
    context.Properties["Telemetry:Endpoint"] = context.GetResource(logs).Endpoint;
}).DependsOn(logs);
```

| The owner's decision | What it means |
|---|---|
| Each `AddResource` adds a provisioning step; steps are ordered by dependency, and independent ones run in parallel | [Certain] This is the existing walk: `_resources` in `ApplicationSetComposition` is the ordered list, `GatewayStep.Order` sorts it by dependency, and `DeployAsync` runs independent steps at once. So there is no new public type: a definition carries its callback. `DependsOn` keeps its job, and G20 holds |
| The callback runs at the resource's step | Everything it depends on has deployed, so a read is the real value and any C# can use it. [Likely] No token is left to resolve |
| Deployed values are read only through the callback's context | `context.GetResource(definition)` and `context.GetParentResource(provider, name)` return `IApplicationResource`, the root interface with `Properties` and `Actions`. At run time that is the gateway's deployment, or a read-only copy of the parent's answer. A definition is the recipe: identity, dependencies, extensions, and its callback, frozen at Build. It has no `Properties` or `Actions`, and `WithProperty` goes. So `users.Properties` is a compile error (CS1061), which replaces the earlier throw for a read before the walk. This narrows item 1, because a definition holds no state, and it restores the separation of logical and physical |
| The callback sets everything on its context and returns nothing | `AddResource<T>(name, async (context, cancellationToken) => { ... })`, plus `AddResource(provider, name, ...)` for an area with no contract type, which also keeps its bare form. Later outputs join the context with no signature change. Costs: T must be named; typed members are `set`, not `init` (CS8852); `IApplicationResourceContext<TProperties>` adds `Properties` to the non-generic reads; rows exist only after the step, so a bad declared value fails mid-walk |
| One callback form: `Func<context, token, ValueTask>` | Decided 2026-11-06. Written `async (context, cancellationToken) => { ... }`, or returning `default` without `async`. `IApplicationSet` has three methods and no guard overloads. [Certain, prototype] A `Task` helper in a non-async lambda, a non-async `new X { ... }`, and a missing `async` are plain compile errors, rows after an `await` are kept, and `Action<T>`'s `async void` bug cannot come back. `Sdk.Gateway` is to set `NoWarn` for CS1998 and make CS4014 an error, for a `Task` helper left unawaited inside an `async` lambda. Not done: outside the scaffold |
| A read outside a resource's `DependsOn` chain fails, every run | `GetResource` throws, with no ambient state, and a resource's read of itself fails the same way. A lambda is opaque, so the steps can only be ordered by what `DependsOn` declares. Without this, a forgotten `DependsOn` is a race: [Likely] some runs read the real value and some read nothing. A later Roslyn analyzer can flag a captured resource with no `DependsOn` at compile time |
| The gateway fingerprint goes; the provider's plan step stays | An unchanged re-run leaves running workloads alone, because the step still asks the platform what runs (G10). Nothing compares declared rows with a record (G12) |
| Removing the token language is expected | `ApplicationResourceOutput`, `OutputName`, `Find`, `Replace`, the reserved `${cohesion:` text, and join scanning |
| Deployed infrastructure is not updated from upstream | After provisioning, the gateway exposes and syncs what runs. [Certain] A new value already waits for the next run (G26, "Change") |
| A child gets the parent's entire state and polls for changes | [Certain] Polling exists: a child joins again three times per lease (`ApplicationGateway.cs:1103`) and discards the answer. A breaking parent change needs a child code change and a redeploy |
| A failure mid-walk is expected | [Certain] Only a resource that missed its startup window is torn down (G6, G20). Earlier resources keep running, so the next run finishes a partial deployment |
| No whole-model plan | No equivalent of `terraform plan` or `what-if`. [Likely] `GetManifest()` holds identities until the walk has run |

**Proposed to follow from these, not yet the owner's:**

- **A roll clears that resource's operator state, whatever caused it.** This replaces the rule that a moved dependency keeps it. [Certain] That rule was Claude's decision on 2026-10-29 (project notes), although G22 sits under an owner-request heading. [Likely] The gateway's fingerprint goes with it.
- **A child waits until the parent's walk finishes,** because with no rows it has no named values to wait on.
- **Callbacks run in parallel with no gate,** as any async code does, which is what the owner described. Claude's earlier gate and exclusive scheduler are withdrawn. [Certain, spike 6 round 2 and prototype] The scheduler deadlocks a callback that blocks on an async helper, fails a callback queued behind a blocked one though it never started, and protects nothing after `ConfigureAwait(false)`. Each callback gets its own thread for its synchronous part (`LongRunning`, on the default scheduler). [Certain, spike 6 round 3] With `Task.Run`, blocked callbacks used up the portable pool's free threads: 48 blocked callbacks on 12 processors delayed an independent one by 24 to 29 seconds of a 30-second window, and the Windows NativeAOT pool hides this. [Likely] A small Linux pod behaves like the portable pool. The cost: [Certain, spike 6 round 3] a plain `next++` in each of eight callbacks lost an update in 7 to 14% of 2,000 trials, so shared mutable state needs the author's own lock. A captured value that is only read is fine. [Likely] A later analyzer can flag a callback that writes a captured local.

**Parked by the owner:** `builder.AddValidation(callback)`, for a later date. Until then, an absent value read from a declared dependency writes `$"{context.GetResource(users).Endpoint}/v1"` as `/v1`, where HEAD fails with `OutputMissing`.

**Risk taken on:** with the parent's entire state readable, a secret in a property reaches every child. There is no marker to stop it, so "no secrets in properties" becomes load-bearing.

**What the build found.** All [Certain] on stand-ins. Open until the owner settles them, in the order they will be raised:

| # | Finding | Recommendation |
|---|---|---|
| 1 | "An unchanged re-run deploys nothing" holds only for a deterministic callback. `Guid.NewGuid()` in a callback rolls on every run. A captured counter can swap values when a dependency's speed changes | Accept as an author's rule. A value that changes every run already rolled at HEAD. Question put to the owner |
| 2 | The owner began asking for a typed overload, `context.GetResource<WebResource...`, and the message was cut off | Nothing built. It connects to the owner's `Resource<TProperties>` draft, which stays in the root with no consumer. Question to raise |

**Changes from the context build that needed no decision:**

- **`Endpoint` moved to `IApplicationResource`:** `context.GetResource(users).Endpoint`. [Certain, prototype] `context.Properties.Endpoint` is CS1061.
- **`ResourceProperties` stays abstract,** as the owner drafted it. Nobody writes `new` now, so the raw verb's object is a private subclass. [Certain] Making it concrete lost CS0534 for a contract that forgets `Provider`.
- **A late write stops throwing,** which withdraws Claude's requirement. [Certain] Refusing it took a public `MakeReadOnly()` and a lock on every member of the literal, and in the case that matters the throw lands on a task nothing observes.
- **`GetResource` returns the same read-only resource `GetParentResource` does.** That is the gateway's to implement, and it is not done: Gateway is outside the scaffold.

**State of the scaffold (2026-11-06).** Written to the working tree on the owner's request, nothing staged. [Certain] Built in a scratch copy: all four projects compile with 0 warnings, and a probe that stands in for a gateway passes 91 checks against the real assemblies, covering the sample, every read rule, the literal's refusals, the descriptor's wire form, and an instance restoring what was delivered. `ApplicationModel.Hosting.InProcess` and `Web.Hosting.ApplicationModel` compile unchanged, because `IApplicationInstance` and `IApplicationInstanceAction` gained only default members. `ApplicationModel.Gateway` does not compile (32 errors on its first pass, more behind them), so nothing has run on a real gateway or platform. Not done: Gateway and its callers, tests, `cohesion-platforms`, examples, project `DESIGN.md` files, `Sdk.Gateway`'s warning settings, chunk 1's shells, and chunk 7.

**Accepted as is.** [Certain] `GetResource` guards the call, not the read, so a resource kept from another callback's context reads with no check. `async (context, cancellationToken) => new X { ... }` compiles and drops the literal, on any overload set tried; an analyzer can catch it. `(context, _)` makes `_` the token, so `_ = x` in that callback does not discard.

**Cleanup for the real build.** `IApplicationModelParent` is an id and a name that nothing reads. `ApplicationResourceManifest.Properties` is empty on every model and filled only in a step's copy. `ApplicationModel.Create`'s row rules guard only a join, and a child sends no rows. `ComposeAsync` sits on what every provider receives, so a provider can run a callback a second time.

**What the context saved.** [Certain] Gateway, Definition, and Root went from 4950 to 4880 lines, with one more public type. [Likely] A gateway author holds 14 concepts instead of 15. The gain is compile errors in place of run-time read rules, not size.

**Fixes accepted without objection.** [Certain] Built in spike 6's second and third rounds:

- **The deployment id takes this platform's extensions.** Without the fingerprint, an extension-only roll reused the old id, because a provider's revision leaves extensions out. [Likely] That would have reopened G34's bug for an extension that changes a pod template.
- **Any deployment clears operator state, `Create` included.** This is the original rule, "state lasts until the next deployment". A workload deleted by hand, with nothing changed, loses the write too, so G12's "created again keeps it" goes.
- **A failed deploy puts back the state it cleared,** keeping any value recorded during the deploy. Limit: a deployment that applied and then threw leaves the record holding the old write, because only the provider knows what it did.
- **A resource's read of itself fails,** on every run.
- **A child's join sends its identity, not its rows,** so a child's values never reach its parent.
- **A snapshot that is not well-formed UTF-8 JSON is refused when it is written,** until chunk 7, so the owner's interface stays exactly enumeration and the indexer. This replaces a fix that needed a public `TryGetValue` and an `Unreadable` list. Limits: [Certain] the instance that sent it has already applied it, so a non-JSON serializer leaves replicas apart, and [Likely] refusing that serializer when the control plane is created would say so at startup. [Certain] Bad bytes already in a stored record still fail a read of that key and every child's join, until a deployment or a good write clears them.

**Costs accepted by this model:** one slow parent resource delays every child, because a child waits for the parent's whole walk. An operator's live write to a dependency rolls the dependent on the next run. `StartupTimeout` now also bounds a callback.

| Superseded | Because |
|---|---|
| §1.3 | Its results prove the reference design |
| §1.4; §2 "Drop outputs"; §5 `Output`, `ApplicationResourceOutput`, `AddResource(name, literal)` | No token, so no reference. `context.GetResource(users).Properties` reads what the deployment holds |
| §4 Definition row; §6 sample | The callback replaces the literal, and a definition's rows exist only after its step |
| §7 Fingerprint, Join, and reference bullets | No fingerprint over declared rows; a join answers everything |
| §8 `GatewayResource.Plan` bullet, patch baseline | A roll clears state, if the proposal above is accepted |
| §9 chunks 3, 5, 6; §10 counts | Rework once the question is answered |
| §12 and §13 token rules | No token |

## 1. Read this first

1. **Properties does not reduce abstraction. It adds types.** [Certain for HEAD; Likely for the rest, from signatures.] Deleting 36 near-identical area shell types is what shrinks the model, and that needs no Properties. A gateway author goes from 7 concepts to 13, level with the proposal you reverted. What Properties buys is one vocabulary, not fewer things to learn.

   | Types | HEAD | Reverted proposal | Shell deletion alone | Properties and Actions alone | Both |
   |---|---|---|---|---|---|
   | All, by the panel's standard | 144 | 277 | 109 | 152 | 114 |

2. **"Complete state" and "patch document" cannot both describe one object.** A patch is incomplete by definition. [Certain] Only 4 of 21 settings in the domains scaffold have a value when the program builds. Program defaults exist only in an instance, platform-reported values exist only at the gateway, and an instance is never told its own endpoint. None of seven surveyed control planes knows complete state at declaration. All three forms can share the *shape*. They cannot share the *values*.

3. **It does work with the declarative model.** [Certain] Compiled and run with stand-ins, SDK 10.0.403: 23 checks, 555 assertions, 48 compile probes, every fingerprint and deployment id pin reproduced byte for byte, and a NativeAOT publish with 0 IL warnings whose output matches `dotnet run` except the text of one failed cast.

4. **The collections go; the mechanisms stay.** `Settings`, `State`, and `Outputs` stop being public collections. [Certain] A flat key-to-string form must stay at the provider seam, and the output reference must stay, or ordering, join scoping, and "a moved dependency is not a new definition" all break.

5. **Your tree does not build, and your revert was partial.** [Certain] `PropertyKey.IsValid` has no body, `ErrorMessages.ActionNameInvalid` is gone from the root, `ActionName` exists in both the root and Protocol (CS0433 in 90 files), and Definition still holds scaffold leftovers naming a deleted `ApplicationContentValue`. [Likely] `ObjectHasJsonConverter="false"` in two csprojs, with the modified build task, breaks the wire and record pins on its own, because Protocol's and the store's JSON contexts rely on those converters.

6. **One of your sentences is still cut off.** "Actions should be": [Guessing] I read it as "known at all three levels". Tell me if not. Your 2026-11-05 answer settles half of "I would expect that on each deployment": an output is a property set after deployment (§4). [Likely] The settings half means resolved and delivered on each deployment.

## 2. Your three items

| Item | Verdict | What changes |
|---|---|---|
| 1. Properties on the base | **Yes** | One read namespace on all three forms |
| 1. Complete state at three levels | **No** | Same shape, three honest views (§4) |
| 1. Acts as a patch document | **Yes** | Sparse, same interface. It already runs as `_state[snapshot.Action] = snapshot` (`ApplicationGatewayDeployment.cs:305`) |
| 1. Keeps track of change | **Gateway only** | The only form with both a baseline and a consumer |
| 1. Each action tied to a key | **Each stateful action** | [Certain] 27 of 33 implementers fit; 6 are imperative, read-only, or platform-owned |
| 2. Base abstraction for actions in the root | **Yes** | Move `ActionName` and `ApplicationActionKind` rather than add new ones. Execution stays below the root |
| 3. Drop settings | **The concept, not the delivery** | `WithSetting` and `.Settings` go. Flat strings stay at the seam |
| 3. Drop outputs | **The read surface, not the reference** | `deployment.Outputs` folds into `Properties`. `Endpoint` leaves the definition and the parent, by your decision: the endpoint is a property the gateway sets after each deployment (§4). `ApplicationResourceOutput` and `OutputName` stay |
| Dependencies and extensions stay | **Yes** | Extension values become `PropertyValue` |

## 3. Where I disagree

**Complete state on every form.** I disagree because of §1.2. Here's what I'd do instead: the same interface answering what each form can know (§4). The risk in your approach is a reader treating a missing `definition.Properties["cors"]` as "no CORS" while the program enforces its own policy, or trusting a gateway value no instance holds.

**`PropertyValue` holding a `WebCorsOptions` as `object`.** I disagree because `.Value as WebCorsOptions` reads null after any process crossing, nested mutation bypasses tracking, and it cannot be diffed. Hosting D11 rejected the same shape as "boxed and had no serialization contract". Here's what I'd do instead: keep your `Kind`, `Value`, and six kinds with a closed payload (dictionary, list, string, bool, number text, null), with typed access through `IPropertyConvertible<T>`. The risk in your approach is a silent null: a policy that compiled reads as absent, which fails open. Note `as` still compiles against the closed form and answers null.

**`GetPatchDocument` on the interface.** I disagree because only the deployment has both a baseline and a consumer: a definition *is* a patch, and an instance keeps nothing to diff. Here's what I'd do instead: a patch is the same interface, and `GetPatchDocument()` lives on the deployment. The risk in your approach is a member that is meaningless on two forms, or two more members on every action state to fake it.

**Every action tied to a key.** I disagree because `flush-cache`, `drain-queue`, and `restart` have no value. Here's what I'd do instead: `PropertyKey? Property`, null when imperative. A property with an action can change live; a property without one changes only by deployment. That is the Kubernetes `/scale` and `/status` pattern, and it gives the tie a real meaning. The risk in your approach is a fake key that restore replays on every start.

**`Resource<TProperties>`.** I disagree because nothing reads `orders.Properties.Cors` except samples. It costs a generic interface, four `new` members, generic receivers on platform verbs, and a read-only view class, all of which I compiled and then deleted. On an instance a typed store is a second copy of what the action already holds. Here's what I'd do instead: the typed thing is the literal, and `orders.Properties.Get<WebCorsPolicy>("cors")` reads any form. Adding a generic later is non-breaking. The risk in your approach is abstraction with no consumer, which is your complaint.

**This overrules things you decided.** All [Certain]:

- **Decision 9, "add it back in."** `IApplicationResourceDefinitionDescriptor` becomes unnecessary: `AddResource` returns the base, and `IWebResourceDefinition` only ever added `Endpoint`, which no definition has now. New information: your `Resource.T.cs`, and the provider moving onto the properties type. The loss: `hub.Output("isuer")` builds and fails at run time, and `tenant.Web(x)` goes.
- **"Two ApplicationModel projects in each area."** Only where an area has a typed key, which is Web today. The other 17 would each hold one verb.
- **"These would be the typed definitions."** The typed thing is now the properties literal, not the returned definition.
- **Your draft's members.** `IReadOnlyList` becomes `IReadOnlyCollection`, because a list cannot forward 27 existing collections without copying. `IEnumerable` becomes `IReadOnlyDictionary`. `_properties`, the public `PropertyValue` constructor, and `set` on typed members go. `PropertyKey.FromName("Cors")` goes: a typed key is `cors`, because it must also be an action name.
- **D19 and D20,** if you take chunk 1 (§9).

## 4. The model

One read namespace, two delivery classes, three views.

| Form | `Properties` means | `Actions` means |
|---|---|---|
| Definition | What this program declares: literals and output tokens. A patch over the program | What the declaration requires: one per typed key |
| Deployment | Reported, then recorded, then declared with tokens resolved. Computed, in memory, once planned. What a new instance starts with, plus what the platform reports | Infrastructure actions plus the descriptors registered instances published |
| Instance | What was delivered, plus each stateful action's value once chunk 7 lands | What its control plane runs |

- **A plain key** is configuration: set through the indexer, delivered under its own name, read by the program at composition.
- **A typed key** is action state: set through a typed member, delivered as one JSON value under a reserved subtree, restored before publishing, writable by an operator.
- A plain and a typed key of one name are refused in one literal, ignoring case. A plain key named like an action is still plain: it reaches configuration and never the action.
- **A platform-set key** is a fact about a deployment, so only the deployment holds it. `endpoint` is the one that exists today (owner decision, 2026-11-05). All [Certain]:
  - **Who sets it:** the gateway, from what the platform reports, after each resource's step, on every run including a `None` plan (`ApplicationGateway.cs:1408-1414`). InProcess, Kubernetes, and Docker report it once the workload exists (`InProcessInfrastructure.cs:248`, `KubernetesInfrastructure.cs:267`, `DockerInfrastructure.cs:350`).
  - **When it is absent:** before that step, and after a plan that rolls until the step reads it again (`GatewayResource.cs:141-145`).
  - **Who never holds it:** a definition, which is frozen at Build, before anything has deployed; and an instance, which is never told its own endpoint.
  - **If a program declares the name:** a plain key named `Endpoint` stays valid (`ApplicationResourceSettingTests.cs:14`). It reaches the program as configuration, and the reported value wins on the deployment.

The effective value on an instance is three layers, whole value per key: program, then declared, then operator writes.

## 5. The types

### Root

```csharp
public interface IApplicationResource
{
    ResourceId Id => ResourceId.FromName(Provider, Name);
    ResourceName Name { get; }
    ProviderName Provider { get; }
    IApplicationResourceProperties Properties { get; }
    IReadOnlyCollection<IApplicationResourceAction> Actions { get; }
}

public interface IApplicationResourceProperties : IReadOnlyDictionary<PropertyKey, PropertyValue> { }

public interface IApplicationResourceAction
{
    ActionName Name { get; }
    ApplicationActionKind Kind { get; }
    PropertyKey? Property { get; }   // null = imperative; when set it equals Name, so the wire does not change
}

public readonly partial struct PropertyKey;   // SettingName renamed and moved: its grammar, OrdinalIgnoreCase; __ and _ beside a colon refused

public enum PropertyValueKind { Object, Array, String, Number, Boolean, Null }   // yours, unchanged

public sealed class PropertyValue : IEquatable<PropertyValue>   // structural; == and != with it; Number compares its text ordinally
{
    public PropertyValueKind Kind { get; }
    public object? Value { get; }    // closed: IReadOnlyDictionary<string, PropertyValue>, IReadOnlyList<PropertyValue>, string, bool, number text, null
    public static PropertyValue Null { get; }
    public static PropertyValue Number(string decimalText);
    public static PropertyValue Array(IEnumerable<PropertyValue> items);
    public static PropertyValue Array(IEnumerable<string> items);
    public static PropertyValue Object(params ReadOnlySpan<(string Key, PropertyValue Value)> members);
    // implicit from bool, int, long, double, decimal, string?; char refused with an error-level Obsolete operator.
    // AsBoolean, AsInteger, AsString, AsArray, AsObject throw ApplicationContentException on the wrong kind. ToString writes a scalar's delivered text.
}

public interface IPropertyConvertible<TSelf> where TSelf : IPropertyConvertible<TSelf>
{
    PropertyValue ToValue();                    // omits members at their default, so adding a member later moves no bytes
    static abstract TSelf FromValue(PropertyValue value);
}

public abstract class ResourceProperties : IApplicationResourceProperties   // a literal, and nothing else
{
    public abstract ProviderName Provider { get; }
    public PropertyValue this[PropertyKey key] { get; set; }   // plain: scalars only, reserved prefix refused
    public bool IsTyped(PropertyKey key);
    protected T? Get<T>(PropertyKey key) where T : class, IPropertyConvertible<T>;
    protected void Set<T>(PropertyKey key, T? value) where T : class, IPropertyConvertible<T>;   // key must be a valid action name; null = no opinion
    // IReadOnlyDictionary implemented explicitly, in set order, so a contract may name a member Count or Keys
}

public static class ApplicationResourcePropertiesExtensions
{
    extension(IApplicationResourceProperties properties)
    {
        public T? Get<T>(PropertyKey key) where T : class, IPropertyConvertible<T>;   // a typed read. On an instance it answers null until chunk 7
    }
}
```

Moved to the root: your `ActionName` stays and Protocol's copy goes; `ApplicationActionKind` replaces `ActionKind`, because it has the `[Flags]` Protocol P2 requires and 64 files already name it; and `ApplicationContentException`, which `PropertyValue` throws. The reserved prefix and its variable mapping are one shared source file, as `NameGrammar` is, because four assemblies need them.

### Contract: `Web.ApplicationModel`, referencing only the root

```csharp
public class WebResourceProperties : ResourceProperties    // unsealed: an application adds its own typed keys by deriving
{
    public override ProviderName Provider => "Web";

    public WebCorsPolicy? Cors
    {
        get => Get<WebCorsPolicy>("cors");
        init => Set("cors", value);
    }
}

public sealed record WebCorsPolicy : IPropertyConvertible<WebCorsPolicy>   // the one record: the instance references the contract
{
    public IReadOnlyList<string> Origins { get; init => field = value ?? []; } = [];
    // ...the other five members of today's internal record, its keys and wire form unchanged
    public PropertyValue ToValue();                  // refuses * with credentials, so that mistake fails at declaration
    public static WebCorsPolicy FromValue(PropertyValue value);
}
```

That is the whole contract. There is no verb, no per-area definition interface or class, no descriptor, and no converter class. [Certain] Spike: a contract compiled against the root alone, so Definition is out of an instance's closure and Hosting D16 holds literally. A build guard must refuse any other reference from a project named `<Area>.ApplicationModel`, or one `Web.Cors` reference carries `Web.Routing` and `Http` into every gateway. `ToValue` and `FromValue` are hand-written, about 70 lines for this record, until a generator exists. [Certain] The `?? []` accessor is required: the instance's source-generated reader sets every init member, so a member `ToValue` omitted otherwise arrives as null.

An area with no typed key ships no contract:

```csharp
IApplicationResourceDefinition logs = builder.AddResource("LogSpace", "logs");
builder.AddResource("ConfigurationStore", "config").WithProperty("Telemetry:Endpoint", logs.Output(OutputName.Endpoint));
```

### Definition

```csharp
public interface IApplicationResourceDefinition : IApplicationResource
{
    IApplicationSet Set { get; }
    IReadOnlyList<ApplicationResourceDependency> Dependencies { get; }
    IReadOnlyList<ApplicationResourceExtension> Extensions { get; }
    ApplicationResourceOutput Output(OutputName name);                 // unchanged, grammar included
    IApplicationResourceDefinition DependsOn(IApplicationResourceDefinition resource, params Permission[] permissions);
    IApplicationResourceDefinition WithProperty(PropertyKey key, PropertyValue value);   // was WithSetting: plain, scans tokens, adds edges at the call
    IApplicationResourceDefinition WithExtension(PlatformName platform, ExtensionName name, PropertyValue value);
}

// IApplicationSet
IApplicationResourceDefinition AddResource(ProviderName provider, ResourceName name);           // raw, unchanged
IApplicationResourceDefinition AddResource(ResourceName name, ResourceProperties properties);   // the literal; provider from it

public sealed record ApplicationResourceOutput(GatewayName Gateway, ProviderName Provider, ResourceName Name, OutputName Output)   // plus:
{
    public override string ToString();    // ${cohesion:gateway/provider/name/output}
    public static implicit operator string(ApplicationResourceOutput output);
    public static implicit operator PropertyValue(ApplicationResourceOutput output);
    public static IReadOnlyList<ApplicationResourceOutput> Find(string value);
    public static IReadOnlyList<ApplicationResourceOutput> Find(PropertyValue value);     // walks every string
    public static string Replace(string value, Func<ApplicationResourceOutput, string> resolve);
}

// Replaces ApplicationResourceSetting. Manifest: (Provider, Name, Dependencies, Properties, Extensions)
public sealed record ApplicationResourceProperty(PropertyKey Key, PropertyValue Value, bool IsTyped);
```

`AddResource(name, literal)` copies the literal through the same path as `WithProperty`, so edges and cycle errors still happen at the call, and the literal is free afterwards. Rows and edges go plain in set order, then typed sorted by key, so the source order of a typed member and an indexer entry changes nothing. Platform verbs keep their non-generic receiver and pass `(long)replicas` instead of a `JsonDocument`.

Neither `IApplicationResourceDefinition` nor `IApplicationModelParent` has an `Endpoint` member (§4). A dependent names a value that does not exist yet with `users.Output(OutputName.Endpoint)` or `parent.Output("Web", "shared", OutputName.Endpoint)`, and any other output with `hub.Output("issuer")`. `OutputName` converts to `PropertyKey`, so `deployment.Properties[OutputName.Endpoint]` reads the value once the gateway has set it. [Certain] An earlier draft claimed that conversion without building it; `spike3/` builds and runs it.

### Actions

`IApplicationInstanceAction` and `IApplicationGatewayDeploymentAction` derive from `IApplicationResourceAction` and inherit `Name` and `Kind` (8 lines in 4 test classes with explicit members). `Property` defaults to `Name` on an instance action with state that accepts writes, and to null otherwise. `ApplicationActionDescriptor` implements it explicitly, `Name` when `IsStateful`, so nothing enters the wire. `IApplicationInstance` re-declares `Actions` with `new` and forwards to the base with no copy, and defaults `Properties`, so its implementers need no edit. `ControlPlane.Create` refuses a `Property` that differs from `Name`, and a mismatch between having state and having a `Property`.

Instance controls run through `gateway.ExecuteAsync`, and infrastructure actions through `deployment.ExecuteAsync`. The base `Actions` lists both, and does not say which route each takes.

## 6. The gateway program

```csharp
ApplicationGatewayBuilder builder = ApplicationGateway.CreateBuilder("shop");
builder.UseKubernetes(kubernetes => kubernetes
    .AddImage("Web", "users-api", "registry.example/users-api:1.0")
    .AddImage("Web", "orders-api", "registry.example/orders-api:1.0"));

IApplicationResourceDefinition users = builder.AddResource("users-api", new WebResourceProperties
{
    ["Logging:LogLevel:Default"] = "Information",
});

IApplicationResourceDefinition orders = builder.AddResource("orders-api", new WebResourceProperties
{
    Cors = new() { Origins = ["https://shop.example"], Methods = ["GET", "POST"] },
    ["Users:Url"] = $"{users.Output(OutputName.Endpoint)}/v1",
}).WithReplicas(2);

await using ApplicationGateway gateway = builder.Build();
await gateway.StartAsync();

// An operator's write. Whole value per key: a member not named here takes its default.
await gateway.PatchAsync(orders, new WebResourceProperties
{
    Cors = new() { Origins = ["https://partner.example"], Methods = ["GET", "POST"] },
});

// A typed read, on any form that holds the key.
WebCorsPolicy? declared = orders.Properties.Get<WebCorsPolicy>("cors");
```

The type names the provider, so the literal reads like Bicep's `resource orders 'Web' = { properties: { ... } }`. Spell the type: `AddResource("x", new() { ... })` is CS0121 between the two overloads.

## 7. Delivery

The provider seam keeps resolved flat strings, `IReadOnlyDictionary<PropertyKey, string>`, because providers compare what the platform runs and the environment is flat. Workload hashes and their `"setting:"` prefix do not change, so nothing rolls on upgrade.

```text
COHESION_CONFIG__Users__Url=http://users-api.shop.svc.cluster.local/v1
COHESION_CONFIG__Cohesion__State__cors={"methods":["GET","POST"],"origins":["https://shop.example"]}
COHESION_CONFIG__Cohesion__State__log_level={"level":"Debug"}
```

- **Plain row:** its text, tokens replaced.
- **Typed row:** one JSON string, keys sorted, tokens replaced in the tree before writing. This replaces AC §7's flatten: no `Untyped` kind, no map-key limits, real kinds kept, and your six kinds stand as written.
- **`$` writes as its JSON unicode escape** (a backslash, then `u0024`) in a typed row, delivery only, so Kubernetes `$(VAR)` expansion cannot touch it and no platform edit is needed. [Certain] Spike: `$(COHESION_RESOURCE)`, `$$`, and a backslash before `$` all round-trip past a stand-in of the expansion.
- **`-` in a key maps to `_` in the variable,** and back on read. [Certain, run by a reviewer] A shell entrypoint drops a variable with `-`, so nothing restores and the gateway says ready. Action names have no `_`, so the mapping is lossless.
- **A typed row over 32,000 characters is refused** at the step, naming the key. [Certain] Linux refuses a variable over 131,071 characters. [Likely] Windows holds 32,767.
- **Restore.** That string parses to a snapshot's bytes, so `ApplicationInstanceService.StartingAsync` restores it through today's `RestoreAsync`, inside its existing `try`, before publishing. Anything but `Succeeded` fails the start, naming the action. Operator snapshots then restore on top. AC §7's table of what happens when applies.
- **Fingerprint.** A private writer in Gateway emits today's `"settings":[{"name","value","output"}]` from rows, a whole token as `output`, a typed row under its reserved name. [Certain] The pins reproduce, and a differential against HEAD's source-generated contract is byte-identical on hostile text and number forms. Deployment id: resolved values in row order, as today.
- **Join.** `JoinAsync` and `JoinParentAsync` list references with `Find` over rows, so mixed text and typed values are requested, not only whole tokens. A join still answers only named outputs.
- **A reference resolves only against platform-reported values,** never a declared key. Within a gateway, an `OutputMissing` for a key the target declares says so.

## 8. The patch

- `deployment.GetPatchDocument()` returns `IApplicationResourceProperties` over today's `_state`. Baseline: the last new definition that rolled.
- `PatchAsync(IApplicationResource resource, IApplicationResourceProperties patch, CancellationToken cancellationToken = default)` runs one `ExecuteAsync` write per key under `Writes`, recorded and restored as today. It is not atomic: it stops at the first refusal, and earlier keys stay.
- It refuses, with a new `ActionRefused` code: a literal naming another provider, a plain key, a key that is a plain row in the manifest, a key no registered instance declares stateful, a token, and an empty patch. With no instance registered it falls through to today's transient `InstanceUnavailable`. A write answering with no state is refused, so an older stateless action cannot pass as recorded.
- Set only, whole value per key. No sub-key patches, no tombstones, no old values. The record gains nothing, so secrets do not spread. Hosting D3 and G38 hold.
- `deployment.Properties` is computed over the stores that exist, and **no gateway, provider, or join code reads it**, which is why it cannot disturb a pin. `Outputs` and `State` leave the public interface, `Actions` there renames to `InfrastructureActions`, and record keys `state` and `outputs` stay byte for byte.
- `GatewayResource.Plan`: the state clear and the output and carried-instance clear both require `change != None`. [Certain] Today a new definition with a `None` plan, such as a bare `DependsOn`, leaves pods holding a write that later pods never get.
- Declared edits never push to running instances. Every change to a declared value rolls. AC §12 stands.

## 9. Chunks

One library per chunk. Chunks 2 to 6 land as one branch, reviewed by chunk, because platforms re-pin once. The base members carry temporary defaults until chunk 5, so each chunk builds and its tests run.

| # | Chunk | Done when |
|---|---|---|
| 0 | **Tree and pin.** Finish your root types, or pause them; remove `ObjectHasJsonConverter="false"` and the build-task change; remove Definition's leftovers. Re-pin cohesion-platforms from `ci.185` now: [Certain] it is 4th newest of a 20-build feed, and no ApplicationModel commit has landed since | Root and everything downstream build; compatibility pins green |
| 1 | **Area shells, independent, recommended first.** A shared instance registration and `AddActions(factory, jsonContext)` in `ApplicationModel.Hosting`, which gains a DependencyInjection reference. `ApplicationInstanceOptions` stays abstract, unsealed, with a private leaf. Deletes 18 `<Area>Resource` and 18 `<Area>ResourceOptions`. Each area keeps its one-line `AddResource(name, configure)`, because in-process provider detection and future area verbs need it. [Guessing] A distinct shared name avoids `AddResource("Web", name)` silently having no `cors` | [Certain] Built on a scratch copy of HEAD: 27 test projects, 636 passed, 0 failed, identical to baseline; 21 real programs unchanged; NativeAOT publishes. Not run: Linux, macOS, packaged SDK tests, `TemplateTests`, kind, Docker |
| 2 | **Root.** §5 | `PropertyValue` and `PropertyKey` tests |
| 3 | **Definition.** `AddResource(name, literal)`, `WithProperty`, rows, tokens, `Copy` | Definition tests, including a mixed-text and a typed binding |
| 4 | **Hosting.** Environment restore before publishing, `IApplicationInstance` defaults | Restore, missing action, and refusal tests, inside an `AppEnvironment` scope |
| 5 | **Gateway and Gateway.InProcess.** Private fingerprint writer, delivery, view, `GetPatchDocument`, `PatchAsync`, `change != None`, join scanning | Compatibility pins unchanged; a pinned typed-row revision; a test for a new definition with a `None` plan; mixed and typed join tests |
| 6 | **Web contract and platforms, in one window.** Contract, guard, `App.Web` membership, AC §3's touch list. Seam key type, extension readers (`KubernetesWorkload.cs:309`, `DockerWorkload.cs:276`), Kubernetes pod-log read with `get` on `pods/log`, Docker tail 50, or a refusal surfaces only as `CrashLoopBackOff`. An AOT guard in `samples/`. Callers: 54 `WithSetting` sites (cohesion 28, platforms 3, examples 23), the template, `GatewayInProcessConsumer`, about 45 `.State` and `.Outputs` readers. Both `Endpoint` members go here with their 37 callers: 27 on definitions, 10 on the parent, all tests and examples, 0 in shipped `src`. The samples at `docs/libraries/ApplicationModel/DESIGN.md:75` and Definition's `DESIGN.md:176` and `OVERVIEW.md:35-36` change with them | Kind and Docker runs, including a refused value leaving old instances serving. A test that `ToValue`'s keys equal the instance's wire keys, because a wrong-case key otherwise empties the policy with the gateway ready |
| 7 | **Format neutrality, your 2026-11-04 rule 2.** Messages and `IApplicationContentSerializer` move to `PropertyValue`, `Protocol.Json`, the value-object JSON opt-out with the store's converters, `AddAction(action)` with no `JsonSerializerContext`, `ApplicationInstanceProperty<T>` replacing the state helpers, typed values in an instance's view. [Certain] About 126 files. Chunks 2 to 6 do not wait for it, because the delivered JSON is a snapshot's bytes. Rule 2 and an instance's typed reads do | AC §13 chunks 1 and 2's acceptance |

Not here: AC chunk 4's other two fixes. Save before deploy needs a rollback when the deploy throws: [Certain] a Docker bump to a missing tag would otherwise save a new revision with empty state. `Writes` around `Plan` needs a bounded wait, or a hung action stalls the walk.

## 10. Counts

By the panel's standard: public library types, plus area types with internals. A renamed concept stays one.

| Types | HEAD | Reverted | Chunk 1 alone | Chunks 2-6 alone | Plus chunk 7 | All |
|---|---|---|---|---|---|---|
| Library | 86 | 93 | 87 | 93 | 92 | 93 |
| Web / each other area | 7 / 3 | 14 / 10 | 5 / 1 | 8 / 3 | 6 / 3 | 4 / 1 |
| 18 areas | 58 | 184 | 22 | 59 | 57 | 21 |
| **All** | **144** | **277** | **109** | **152** | **149** | **114** |

| Concepts to learn | HEAD | Reverted | Chunks 2-6 | All |
|---|---|---|---|---|
| Gateway author | 7 | 13 | 13 | 13 |
| Area author with a typed key | 7 | 13 | 12 | 9 |
| Area author with none | 3 | 9 | 3 | 1 |
| Platform author | 7 | 11 | 8 | 10 |
| Application author with its own action | 3 | 8 | 8 | 7 |

[Likely] from signatures, and concept counts are judgment. The standard hides chunk 1's new internal instance class, so its honest net is about 33 types. Against the reverted proposal this design halves the types and cuts area authors' load; it does not cut the gateway author's.

## 11. Recorded decisions

| Decision | Effect |
|---|---|
| Owner, 2026-11-05: "drop both", "a property that is set after deployment" | `Endpoint` leaves `IApplicationResourceDefinition` and `IApplicationModelParent`, and the value lands on the deployment's `Properties` (§4). `Output(...)` and `OutputName.Endpoint` stay |
| Decision 9 (descriptor); rule 1 "each area"; "typed definitions" | Overruled or narrowed, §3. Yours to confirm |
| D19, D20 (Hosting references only Protocol and Hosting; options are every area's base) | Chunk 1 changes both; closure unchanged, because DependencyInjection is already a kernel root |
| Root purpose, C2, C4 | The root stops being identity-only. `Resource*` and `Property*` names leave the `Application` prefix you asked for in C4; your call |
| Definition D17 | The `WithSetting` surface goes; a setting's delivery holds |
| Definition D16 | Refined by your decision: a definition hands out a placeholder only through `Output(name)`, and the gateway records the value on `Properties` rather than `Outputs`. Its meaning holds: outputs are placeholders until the platform reports them, and belong to the logical resource |
| Hosting D4, G29 | Environment before the answer; a declared action an instance lacks fails its start |
| G12, G23 | A new definition clears only when it rolls |
| `RUNTIME_CONTRACT.md:48` | **Your sign-off froze this.** The subtree must be reserved: JSON value, restore or fail. A non-.NET workload following the table would otherwise drop `cors` silently |
| Hosting D3, D11; G22, G26, G38, G41; Protocol P1 through chunk 6 | Hold |

## 12. Limits

- **`routes`-class values are not solved.** Multi-writer, no-roll, cross-gateway: a key has one value and no caller. The scaffold's five `AfterDeploy` calls stay `[proposed]`.
- **Secrets:** no marker, excluded by rule as settings are today.
- **Instance-reported outputs** (`issuer`) need a manifest key, a P1 amendment, and a multi-instance rule. Unscheduled.
- **The typed stack serves one key, `cors`,** which the domains scaffold does not use.
- From AC §11, unchanged: a declared bad value ends the run (G20); an old image ignores a declaration; a refused value on 4 or more replicas can lose up to 25% of old pods.
- **The live channel bug:** out of process, a dropped instance never restores. `PatchAsync` inherits it. Separate fix.
- **Snapshots are JSON-only** until chunk 7, because the deployment's view parses them.
- **With a token in a typed value,** an operator's snapshot restores over a moved value, so `cors` keeps the old address silently.
- **Any string holding `${cohesion:` is a reference or refused,** with no escape, so text from outside, such as a CI variable pasted into a value, can bind an output.
- **Kinds do not survive delivery:** `["Replicas"] = 3` is `Number` on the definition and the string `"3"` on an instance.
- **A reported string under a typed key's name** makes `deployment.Properties.Get<T>` throw, by the precedence in §4.
- **The instance's default `Properties` reads the current flow,** so read from a gateway's flow in process it lists the gateway's variables.
- **Per-key G12** (keeping unrelated operator writes across a rollout) needs digests in the record and reverses `ApplicationGatewaySettingTests.cs:81-97`. Your choice, later.

## 13. Rules chosen where this was silent

[Certain] Each is compiled and exercised in the spike. Object equality ignores member order; array order counts. A patch's whole-literal rules refuse before the first write; key rules refuse at that key's turn. Write order is the literal's set order. A malformed token in a patch is `ActionRefused`. A token in an object key is refused. A plain `Null` is refused, because an environment has no null. A token in an extension value is accepted and never replaced, as at HEAD. A reserved variable naming no action fails the start. `ApplicationModel.Create` also refuses a typed row that is no action name, a plain row holding a tree, and a plain row under the prefix, because a join builds a model from rows alone. `Definition/tests/ApplicationModelTests.cs` needs rewriting: the manifest loses its source-generated JSON round trip.

## 14. Evidence

Under `C:\Users\chase\AppData\Local\Temp\claude\a684447d594784e4\f6f919eb-0c88-41ca-8981-1d5625f8a944\scratchpad\am-properties`:

- `spike7/`, `spike7-report.md`, `run-spike7.sh`: the context form of §0, compiled and run: 25 checks, 1071 assertions, 117 compile probes, NativeAOT 0 IL warnings.
- `probe-context-set/`, `probe-context-one/`: prototypes of the sync and async forms, and of one async form.

Under `C:\Users\chase\AppData\Local\Temp\claude\a684447d594784e4\71e68332-bec1-413a-a0fc-d8d673c4ef8d\scratchpad\am-properties`:

- `1-settings.md` to `7-precedent.md`: fact maps, with sources for every external claim.
- `design-1.md` to `design-4.md`, `judge-a.md`, `judge-b.md`: four blind designs, two anonymous judges.
- `spike-report.md`, `attack-*.md`: the first compile and four attacks.
- `spike6/`, `spike6-report.md`, `run-spike6.sh`: the owner's runtime model (§0), compiled and run: 24 checks, 950 assertions, 85 compile probes. `probe-async/` compares the withdrawn scheduler with no scheduler.
- `spike5/`, `run-spike5.sh`: the reference design, which §0 replaces, with a callback run at the call.
- `spike2/`, `spike2-report.md`: this shape before your `Endpoint` decision, compiled and run. `dotnet run` reproduces it, from inside `spike2/`.
- `spike3/`: spike 2 without either `Endpoint` member, with `OutputName`'s conversion to `PropertyKey` built, check P, and probes P47 and P48. `run-spike3.sh` runs the probes, the checks, and the NativeAOT publish, and writes `spike3/_final.log`.
- `verify-closure.md`, `verify-shells.md`, `verify-counts.md`: closure of every finding, the shell deletion across 18 areas, and the counts.
