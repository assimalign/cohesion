# Application model: typed resources and contributions (proposal, 2026-11-03)

**Status:** Proposal, awaiting the owner · **Created:** 2026-11-03 · **Owner:** Chase Crawford
**Scope:** `libraries/ApplicationModel/**`, `resources/LoadBalancer/**`, `build/Targets/Build.Rules.targets`,
`.claude/rules/resource-areas.md`, `.claude/rules/build-system.md`, and the platform pairs in `cohesion-platforms`.

## 1. Summary

Build it as **attachments**: a downstream resource declares, in the gateway program's model, entries it owns on
a named point of an upstream resource (`orders.AttachTo(edge, routes => routes.AddPathRule("/orders/*"))`), and
the gateway keeps them in a ledger (in its record, so as durable as its store) that neither resource's revision
touches and delivers the whole set to every running and future instance of the upstream, whose own code accepts
or rejects each entry and acknowledges what it applied. A refusal stops nothing; a program that must not report
success with a rule missing asks `EnsureAttachmentsApplied()`. Typed descriptors are the thin part: an area that
accepts entries adds one NuGet-only package, `Assimalign.Cohesion.<Area>.ApplicationModel.Definition`, whose verbs
reduce to one generic record, so Web and every other area with nothing to accept ship nothing. **It is not the
data plane:** adding a path rule to a
deployed gateway is a control-plane (management-plane) write in Azure, in Kubernetes Gateway API, and in
Cohesion's own vocabulary (`ApplicationInstanceControlPlane`, `ProxyDataPlaneService`), while the data plane is
the HTTP traffic the rule then routes. The first slice proves the mechanism in process within one gateway, the
literal `/orders/x` demo waits for the LoadBalancer area's route table, and your word "contribution" becomes
*attachment* in code (decision 1, §9).

### Read this first

1. **Typed descriptors are not the feature.** [Certain] They are 10–15% of the work. The rest is one generic
   mechanism across Definition, Protocol, Hosting and Gateway: an owned record (durable when the store is) that
   says "orders-api adds `/orders/*` to edge", plus delivery to edge's instances and their acknowledgements. The
   typed methods exist only because they reduce to that record.
2. **The design of record already promises your example, and the code cannot build it.** [Certain] D4 says a
   Web resource adds its path rule "through an action the other exposes". §2 lists why that cannot work today.
3. **The upstream in your example cannot route anything yet.** [Certain] `ILoadBalancerApplicationBuilder` has
   only `Build()`, and `ProxyDataPlaneService` is a placeholder that nothing registers. "A request to
   `/orders/x` reaches orders-api" needs the LoadBalancer area to get a route table and forwarding first. The
   attachment mechanism can ship and be proven without it.
4. **An edge that is "already deployed" still needs one upgrade.** [Certain] The upstream opts in to accepting
   entries in its own `Program.cs` (`AcceptPathRules`). An edge image built before that answers every entry
   `PointUnavailable` until it is redeployed once with the new image. After that, attaching never redeploys it.
   It also needs two things that are not defaults: [Certain] a platform whose workloads outlive the gateway
   (Kubernetes GK8; in process only over infrastructure the caller keeps across runs, Gateway.InProcess I7/I14),
   and a store that survives between runs (`UseStore`; the default record is in memory, G11). Without either,
   the second run plans edge `Create` (I8) with no action state and an empty ledger.
5. **"The platform team's gateway owns edge" ships last.** [Certain] Reach is the parent gateway only, joins
   exist only in process (G9), gateway identity is unauthenticated (Gateway open question 6), and a duplicate
   child name (Definition open question 11) would let one child overwrite another's entries. [Certain] All three
   claims in the BookStore zone examples (Rezolvr DNS, NatGateway egress, IdentityHub) target a *sibling* zone
   under the tenant, so none is reachable even after slice 4: they wait for open question 3's relay.
6. **Strict is a check, not a failure.** [Certain] Failing `StartAsync` on a refused rule ends the run: in
   process every program stops, and out of process the target cannot restart or scale out and no withdrawal or
   retirement runs. So a refusal fails no step, and the program asks `EnsureAttachmentsApplied()`. Decision 4
   is reopened on that basis.

## 2. The problem

**The example.** A platform runs an application gateway (`edge`). Later, a team deploys `orders-api` and wants
`/orders/*` on edge routed to it; another team deploys `catalog-api` with `/catalog/*` on the public host. Edge
was deployed by an earlier run and must not be redeployed or lose its state. Each rule belongs to the team that
added it: it survives edge's upgrades, disappears when its owner removes it, and a second team that asks for
`/orders/*` is refused, not silently given it.

**What the model cannot express today:**

| Gap | Where it shows |
| --- | --- |
| The model's answer is "the downstream calls an action of the upstream at run time" | D4 in `libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Definition/docs/DESIGN.md`; the `DependsOn` remarks in `…Definition/src/Abstractions/IApplicationResourceDefinition.cs` |
| An instance has no way to call another resource: its client only publishes, renews, and accepts the gateway's calls | `…Hosting/src/Abstractions/IApplicationInstanceGatewayClient.cs` |
| An action does not know who called it, so an entry has no owner | `…Protocol/src/ApplicationActionContext.cs` (operation, serializer, input; no caller) |
| Action state is one unowned snapshot per action, and the upstream's next revision clears it | G12 in `…Gateway/docs/DESIGN.md`; `GatewayResource.Plan` calls `Aggregate.ClearState()` (`…Gateway/src/Internal/GatewayResource.cs`) |
| Retiring the downstream withdraws nothing it added | G14 tears down the retired resource only |
| A child cannot name its parent's resource, only an output of it | `…Definition/src/Abstractions/IApplicationModelParent.cs` (`Endpoint`, `Output`); D21 keeps dependencies inside a gateway |
| The LoadBalancer area has no routes | `resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer/src/Abstractions/ILoadBalancerApplicationBuilder.cs` (only `Build()`); `…LoadBalancer.Hosting/src/Internal/ProxyDataPlaneService.cs` (`Run` waits for stop; no registration in the area) |

**Terminology.** [Certain] Azure defines the control plane as managing the resources in a subscription and the
data plane as using the capabilities one instance of a resource exposes
([Azure control plane and data plane](https://learn.microsoft.com/azure/azure-resource-manager/management/control-plane-and-data-plane)).
An Application Gateway's `urlPathMaps[].pathRules[]` are properties of the `Microsoft.Network/applicationGateways`
resource, written through ARM. In Kubernetes Gateway API, an `HTTPRoute` attaches to a `Gateway`; both are
API objects a controller compiles into proxy configuration. RFC 7426 calls configuring a device the management
plane. Cohesion already agrees: `ProxyDataPlaneService` is the forwarding loop, `resource-areas.md` says
"data-plane services register `IHostService`", and `ApplicationInstanceControlPlane` is the management endpoint
the gateway calls. [Likely] The pull toward "data plane" comes from ARM's other test: a call to an endpoint
specific to one instance is a data-plane call. D4's path, where the downstream calls edge's instance directly,
is exactly that, and it is why it is ungoverned and unowned. This design routes the write through the gateway,
Cohesion's resource manager, so it stays a control-plane write with an owner.

## 3. The design

### Concepts

| Term | Meaning |
| --- | --- |
| **attachment** | One keyed entry owned by a downstream resource and applied to an upstream resource. Gateway API's word for route and policy attachment. |
| **attachment point** | The named slot on the upstream that accepts entries: name `routes`, kind `loadbalancer.route/v1`. The upstream's instances declare it; the model never does. |
| **owner** | The resource that declares the attachment (`Web/orders-api`), identified by its gateway, provider and name. |
| **target** | The resource that holds the point (`LoadBalancer/edge`), in the owner's gateway or its parent. |
| **attachment key** | The area-normalized key two owners conflict on: `*\|prefix\|/orders`. One key per entry. |
| **admission** | The target's model consenting to owners from other gateways. Same-gateway owners are admitted by default. |
| **ledger** | The gateway's record of attachments, beside (not inside) each resource's deployment record, saved with the gateway's record and as durable as its store. |
| **generation** | `(Ledger, Epoch, Sequence)` stamped on every delivered set: the ledger's incarnation id, then the run's epoch and a sequence. An instance applies a set from another ledger, or a newer one from its own, and answers any other with its last decision. |
| **acknowledgement** | What an instance applied and its verdicts. A live delivery answers in its call; a set from a publication answer is reported over the publisher channel the instance already uses. The gateway counts an instance only once it has heard from it. |

Rejected names: *contribution* (`ApplicationInstanceHealthContribution` and `IApplicationInstanceHealthContributor`
already live in `ApplicationModel.Hosting`), *claim* (Crossplane and PVCs use it for "a request for your own
instance", and Crossplane v2 dropped claims for new types), *route* as the generic word (collides with
Web.Routing), and "App Gateway" in code ("gateway" already means `ApplicationGateway`, so the upstream is an
`edge` LoadBalancer resource).

### Rules

1. **Declared in the gateway program, on its own line.** `owner.AttachTo(target, ...)`. `DependsOn` keeps its
   meaning (order and permissions) and gains nothing.
2. **Recorded outside every resource manifest.** Attachments go in `ApplicationModelManifest.Attachments`, never
   in an `ApplicationResourceManifest`. No revision and no `DeploymentId` moves on either side when an
   attachment changes, so neither resource redeploys or loses state (G12).
3. **Run as a leaf step.** Each (owner, target, point) group becomes a step that waits for its owner, its
   same-gateway target, and every resource whose output it binds. Nothing waits for it. A refused rule never
   skips the owner's dependents and can never close a cycle.
4. **Held in a ledger the target's revision never clears.** `ClearState` clears action state only.
5. **One key per entry, owner-scoped replace.** A group step adds new keys, updates changed values in place,
   and removes keys the group no longer declares, in one generation.
6. **Conflicts: oldest admitted holds the key.** A later owner of the same key is kept as `Conflicted` desired
   state and promoted, in the same generation, when the holder withdraws. Within one model a duplicate key is a
   `Build()` error. A same-gateway holder whose current model no longer declares the key hands it over at once
   (one program is authoritative over both owners); a holder from another gateway is never taken over.
7. **The target decides.** The instance validates each entry with its own code and answers a verdict per entry.
   Its own routes win an exact collision (`OwnedByTarget`). Shape constraints (allowed prefixes, caps) live only
   in the target's code; the model declares only consent (admission).
8. **Whole set plus generation, never deltas.** Delivered in the publication answer to new instances (atomic with
   `Register`, G28) and live to running ones through a new platform capability. Replaying a set is harmless.
   Every applied set is acknowledged: in the live call's answer, or, for a publication answer, through
   `IApplicationInstanceAttachmentReporter` on the instance's publisher channel, retried each renewal tick until
   the gateway records it.
9. **Withdrawn by its owner only.** Keys dropped from a surviving group leave in that group's step. A vanished
   group or a retired owner is withdrawn after startup succeeds and before teardown, mirroring G14. A lapsed
   instance lease or join lease never withdraws anything. A retired target's rows are dropped with it.
10. **A refusal stops nothing; strictness is a check.** A group step always ends: a refused entry is a status
    and event 17, never a failed step, a failed run, or a failed instance start (an area point that throws
    answers `Rejected`, rule 12). `EnsureAttachmentsApplied()` throws `AttachmentRefused` naming each required
    entry that is not Accepted and Programmed, its reason, and a conflict's holder. `.Optional()` entries are
    left out of it.
11. **Typed verbs are sugar.** An area's typed package produces exactly the record the generic
    `Attach(...)` produces, and an equivalence test pins that.
12. **The target's code cannot fail its own start.** Entries are read strictly (required members, nullable
    annotations), and the control plane answers anything an area point throws as `Rejected` for every entry of
    that set, with the previous set still in effect.
13. **Durable only with a durable store.** The ledger, its admission order, and action state live in the gateway's
    record; with the default in-memory store a new gateway process has none of them. A lost record starts a new
    ledger incarnation, which surviving instances accept, so none keeps serving a withdrawn rule.

### Flow

The diagram follows one attachment from the gateway program to edge's instances. Arrows are messages in time
order; a dashed arrow is a reply. The rules above and the step list below state every step in prose.

```mermaid
sequenceDiagram
    participant Program as Gateway program
    participant Gateway as ApplicationGateway shop
    participant Store as Gateway record store
    participant Client as Platform attachment client
    participant Edge as Running edge instance
    participant NewEdge as New edge instance
    Program->>Gateway: Build and StartAsync, model with one attachment group
    Note over Gateway: orders-api step ready, then leaf step orders-api to edge routes
    Gateway->>Gateway: fill /backend from the orders-api endpoint output
    Gateway->>Store: save owner-scoped rows, generation L.7.3
    Gateway->>Client: ApplyAttachmentsAsync for each edge instance declaring routes, set L.7.3
    Client->>Edge: ApplyAttachmentsAsync, routes set L.7.3
    Edge->>Edge: AcceptPathRules checks, then one route table swap
    Edge-->>Client: one verdict per entry, applied L.7.3
    Client-->>Gateway: verdicts
    Gateway->>Store: save statuses Accepted and Programmed
    Program->>Gateway: EnsureAttachmentsApplied
    NewEdge->>Gateway: PublishAsync, manifest declares the routes point
    Gateway-->>NewEdge: snapshots, lease, and routes set L.7.3
    NewEdge->>Gateway: ReportAttachmentsAsync, applied L.7.3, one verdict per entry
    Gateway->>Store: save statuses with the new instance counted
```

### What the gateway does at each group step

1. Resolve bindings: rewrite each bound JSON pointer with the output's value (`Utf8JsonReader`/`Utf8JsonWriter`,
   AOT-safe).
2. Take the target's write gate, which operator writes share (G38).
3. Under the target aggregate's lock, then the ledger's own lock (always in that order; §4e): do the owner-scoped
   replace and the handover, mark keys held by other owners `Conflicted` (recorded, not delivered), stamp the
   point `(Ledger, Epoch, ++Sequence)` if its set changed, compose the set, and take the **delivery set**: every
   registered instance of the target, whatever its deployment, that
   declares the point with the same kind (the G29 filter, which already handles version skew). Holding the
   target's lock makes this atomic with `Register` (G28): a new instance is in the delivery set or gets the new
   set in its answer, never neither.
4. Save, so the change is durable before any delivery.
5. Deliver the point's whole set to every instance in the delivery set that has not acknowledged its generation,
   then release the write gate. An instance that does not answer is unregistered (G38 heal); it publishes again,
   takes the set from its answer, and reports it.
6. Wait, holding no lock and within the startup window, until every instance in the delivery set has
   acknowledged this generation. The wait happens even when step 3 changed nothing, so a target's new instances
   are always heard from. Then aggregate over that same set: with no registered instance, **Pending**; with
   registered instances but none that declares the point, **PointUnavailable**; otherwise **Accepted** when
   every one accepted the entry and **Programmed** when every one applied this generation. An instance still
   silent when the window ends leaves the entry Pending. Instances that disagree produce `Rejected` with a
   "verdicts differ" message.
7. Save, then raise event 16 (`AttachmentApplied`) or 17 (`AttachmentRefused`). The step ends either way.

Acknowledgements keep arriving after startup (scale-out, restarts, a target's rollout); each one updates the
statuses and raises event 16 or 17. At the end of each target's own step, the gateway re-delivers the current
sets to every instance in the delivery set whose acknowledged generation is older. The generation makes that
idempotent and closes the crash window between save and delivery in an earlier run. Version skew: entries for a
target whose registered instances all dropped the point, or changed its kind, are held and reported
`PointUnavailable` until a declaring version publishes.

### Admission layers, outermost first

Each layer reports a status; none drops an entry silently.

1. The owner's program declares the attachment, and `ApplicationModel.Create` validates it.
2. **Model admission** on the target's gateway: same-gateway owners are admitted, other gateways are not, unless
   the target declares an admission (`Children` or `FromGateways`, plus `AllowProviders`). Recorded outside the
   fingerprint, so changing it never redeploys the target. Otherwise `NotAdmitted`.
3. **Capability:** a registered target instance declares the point with the same kind. Otherwise
   `PointUnavailable`.
4. **The target's guard** (`AcceptPathRules`: prefixes, per-owner cap, bound backends). Otherwise `Rejected`.
5. **The target's own configuration** wins an exact collision: `OwnedByTarget`.

[Certain] None of this is a security boundary yet: publications, joins and the gateway's calls are anonymous
(Gateway open question 6, Hosting D9). Owner identity always comes from the declaring gateway or the channel,
never from the payload. No platform carries attachment sets out of process until it binds instance identity
(on Kubernetes: the Lease's owner reference leads to the pod, and the pod's service account and resource label
match the manifest's provider and name). Values are plain text in the record and in publications, so they carry
no secrets (Definition open question 9).

### Not in scope

- **Per-instance durable catalogs** (Database `add-database`, principals). Delivering the whole set to every
  instance fits replicated serving configuration only; Database's §2.4 principles and
  Database.Hosting.ApplicationModel D3 stand.
- **Attaching at run time from a resource's own code.** An instance adds one message to the publisher channel it
  already uses, the acknowledgement of what it applied, and nothing that changes another resource.
- **Targets that are siblings, grandparents, or unrelated gateways** (open question 3; this includes every claim
  in the BookStore zone examples), out-of-process joins (G9), authentication (Gateway open question 6), the
  permission vocabulary (open question 2).
- **Typed definitions for areas with nothing to accept** (`AddWebResource`).
- **Force, takeover across gateways, shared ownership of equal values, priority by hierarchy.**
- **Snapshot versioning for action state** (Hosting open question 6) outside this channel.

## 4. Sample code (the scaffold)

Every block names the file it would live in. Repository files follow `general-rules.md`: file-scoped
namespaces, `extension(...)` members, value objects for validated names, no primary constructors, `_camelCase`
fields, exception messages from `ErrorMessages`, verdict messages (not exceptions) from `Resources`. XML
documentation is complete on public members, trimmed to one line where tags would only repeat the summary.
Bodies are shown where they carry the design; `// ...` marks forwarding or plumbing.

### 4a. The gateway program: one gateway, edge already deployed by an earlier run

"Already deployed" is a property of the platform and the store, not of this design, so the sample uses the
platform where it holds: Kubernetes, whose workloads outlive the gateway (GK8). Delivery there lands in slice 3;
slice 1 proves the same guarantee in process (below).

`Shop.Gateway/Shop.Gateway.csproj` (the customer's project)

```xml
<Project Sdk="Assimalign.Cohesion.Sdk.Gateway">
	<!-- Sdk.Gateway references Assimalign.Cohesion.ApplicationModel.Gateway only. A platform's gateway half and an
	     area's typed verbs are explicit references (build-system.md, "What Sdk.Gateway references"); the typed
	     package is a member of no shared framework. -->
	<ItemGroup>
		<PackageReference Include="Assimalign.Cohesion.ApplicationModel.Gateway.Kubernetes" Version="$(CohesionPlatformsVersion)" />
		<PackageReference Include="Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition" Version="$(CohesionVersion)" />
	</ItemGroup>
</Project>
```

`Shop.Gateway/Program.cs`

```csharp
// Run 1 shipped only the edge line. Run 2 is this program, a new process. Edge's line is unchanged, so edge plans
// None and keeps its pods, its operator state, and its own routes, because both preconditions hold:
//   - its workloads outlive the gateway (Kubernetes GK8). In process they do only over infrastructure the caller
//     keeps across runs (Gateway.InProcess I7, I14); otherwise edge's program is gone and it plans Create (I8);
//   - the record survives between runs (G11). Without UseStore it lives in memory, so run 2 would have no
//     revisions, no action state, and no ledger. No platform-backed store exists yet, so the file must sit on
//     storage that outlives the gateway's process or pod.
using System;

using Assimalign.Cohesion.ApplicationModel;
using Assimalign.Cohesion.ApplicationModel.Gateway;
using Assimalign.Cohesion.ApplicationModel.Gateway.Kubernetes;
using Assimalign.Cohesion.LoadBalancer.ApplicationModel;

ApplicationGatewayBuilder builder = ApplicationGateway.CreateBuilder("shop")
    .UseStore(JsonFileApplicationGatewayStore.Create("/var/lib/cohesion/gateways"))
    .UseKubernetes(kubernetes => kubernetes
        .AddImage("LoadBalancer", "edge", "registry.example.com/shop-edge:1.4.0")
        .AddImage("Web", "orders-api", "registry.example.com/orders-api:2.0.1")
        .AddImage("Web", "catalog-api", "registry.example.com/catalog-api:3.2.0"));

// Exactly the manifest entry AddResource("LoadBalancer", "edge") produces; an equivalence test pins it.
ILoadBalancerResourceDefinition edge = builder.AddLoadBalancer("edge");

// orders-api OWNS /orders/*. No dependency edge is added and no revision moves. The backend defaults to
// orders-api's endpoint output, which the gateway fills in at the leaf step.
builder.AddResource("Web", "orders-api")
    .AttachTo(edge, routes => routes
        .AddPathRule("/orders/*", rule => rule.StripPrefix()));

// catalog-api owns two rules on the public host. The legacy one is optional: EnsureAttachmentsApplied skips it.
builder.AddResource("Web", "catalog-api")
    .AttachTo(edge, routes => routes
        .AddPathRule("/catalog/*", rule => rule.Host("shop.example.com"))
        .AddPathRule("/products/*", rule => rule.Host("shop.example.com").Optional()));

await using ApplicationGateway gateway = builder.Build();
await gateway.StartAsync();

// A refused rule fails no step and stops nothing: every resource keeps running, and withdrawals, retirements, and
// renewals carry on. Strictness is asked for: this throws AttachmentRefused naming each required rule that is not
// Accepted and Programmed (Conflicted, NotAdmitted, Rejected, OwnedByTarget, PointUnavailable, TargetNotFound,
// or still Pending), its reason, and a conflict's holder. This gateway reports it and keeps managing; a pipeline
// that stops the gateway after deploying lets it throw, and the pods keep running (GK8).
try
{
    gateway.EnsureAttachmentsApplied();
}
catch (ApplicationGatewayException refused) when (refused.ErrorCode == ApplicationGatewayErrorCode.AttachmentRefused)
{
    Console.Error.WriteLine(refused.Message);
    Environment.ExitCode = 1;
}

await gateway.Completion;
```

In process, workloads end with the infrastructure that runs them, so "an earlier run" can only be an earlier
gateway over caller-owned infrastructure in the same process. That is the shape of slice 1's end-to-end test
(with its fixture point in place of edge's), and the only in-process form of this guarantee:

```csharp
// Gateway.InProcess tests: the test owns the infrastructure, so edge's program outlives the first gateway (I7).
await using InProcessInfrastructure infrastructure = new InProcessInfrastructureBuilder().Build();
JsonFileApplicationGatewayStore store = JsonFileApplicationGatewayStore.Create(directory);

ApplicationGatewayBuilder first = ApplicationGateway.CreateBuilder("shop").UseInProcess(infrastructure).UseStore(store);
first.AddLoadBalancer("edge");
await using (ApplicationGateway run1 = first.Build())
{
    await run1.StartAsync();
    await run1.StopAsync();          // edge keeps running: the gateway only borrowed the infrastructure (I14)
}

ApplicationGatewayBuilder second = ApplicationGateway.CreateBuilder("shop").UseInProcess(infrastructure).UseStore(store);
DeclareShop(second);                 // the model in Program.cs above
await using ApplicationGateway run2 = second.Build();
await run2.StartAsync();             // edge plans None and keeps its state; orders-api and catalog-api attach
run2.EnsureAttachmentsApplied();
```

The same declaration without the typed package. It shows the package is only sugar:

```csharp
using System.Text.Json;

IApplicationResourceDefinition edge = builder.AddResource("LoadBalancer", "edge");
IApplicationResourceDefinition orders = builder.AddResource("Web", "orders-api");

using JsonDocument rule = JsonDocument.Parse(
    """{"host":null,"match":"prefix","path":"/orders","backend":null,"stripPrefix":true}""");

orders.Attach(edge, "routes", "loadbalancer.route/v1", "*|prefix|/orders", rule.RootElement,
    new ApplicationAttachmentBinding("/backend", orders.Endpoint));   // the value is copied; the document may go
```

### 4b. The gateway programs: edge in a parent gateway (phase 4, in process only)

Joins have no transport yet (G9), so both gateways run in one process, as the in-process tests do.

`Shop.Host/Shop.Host.csproj`

```xml
<Project Sdk="Assimalign.Cohesion.Sdk.Gateway">
	<ItemGroup>
		<PackageReference Include="Assimalign.Cohesion.ApplicationModel.Gateway.InProcess" Version="$(CohesionVersion)" />
		<PackageReference Include="Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition" Version="$(CohesionVersion)" />
	</ItemGroup>
	<ItemGroup>
		<!-- The build binds both programs; each gateway deploys only the resources its own model declares. -->
		<ProjectReference Include="..\Shop.Edge\Shop.Edge.csproj" CohesionResource="edge" />
		<ProjectReference Include="..\Orders.Api\Orders.Api.csproj" CohesionResource="orders-api" />
	</ItemGroup>
</Project>
```

`Shop.Host/Program.cs`

```csharp
using System.Threading.Tasks;

using Assimalign.Cohesion.ApplicationModel;
using Assimalign.Cohesion.ApplicationModel.Gateway;
using Assimalign.Cohesion.ApplicationModel.Gateway.InProcess;
using Assimalign.Cohesion.LoadBalancer.ApplicationModel;

// The platform team's gateway owns edge and admits route attachments from the orders gateway's Web resources.
// The admission is recorded in ApplicationModelManifest.Admissions, outside edge's fingerprint: never a redeploy.
ApplicationGatewayBuilder platformBuilder = ApplicationGateway.CreateBuilder("platform").UseInProcess();
platformBuilder.AddLoadBalancer("edge")
    .AdmitRoutes(ApplicationAttachmentAdmission.FromGateways("orders").AllowProviders("Web"));

await using ApplicationGateway platform = platformBuilder.Build();
await platform.StartAsync();

// The orders team's gateway: a child that attaches to its parent's edge.
ApplicationGatewayBuilder ordersBuilder = ApplicationGateway.CreateBuilder("orders").UseInProcess();
IApplicationModelParent parent = ordersBuilder.UseParent(platform);
ILoadBalancerResourceReference parentEdge = parent.LoadBalancer("edge");      // a reference, not a definition

ordersBuilder.AddResource("Web", "orders-api")
    .DependsOn(parentEdge, "routes.attach")      // optional: permissions only; orders nothing (D21 amended)
    .AttachTo(parentEdge, routes => routes.AddPathRule("/orders/*"));

await using ApplicationGateway orders = ordersBuilder.Build();

// The parent checks the attachment when the child joins, before the child deploys anything, and answers its
// status in the membership. A refusal (not admitted, unknown target) stops neither gateway; it is reported here.
await orders.StartAsync();
orders.EnsureAttachmentsApplied();
await Task.WhenAll(platform.Completion, orders.Completion);
```

### 4c. The downstream resource program (orders-api): unchanged

`Orders.Api/Program.cs`

```csharp
// Nothing here knows orders-api is routed. The owner of the rule is the gateway program's model, not this code,
// so no Web package changes and no AddWebResource exists.
using Assimalign.Cohesion.ApplicationModel.Hosting.InProcess;
using Assimalign.Cohesion.Web.Hosting;
using Assimalign.Cohesion.Web.Hosting.ApplicationModel;

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.Services.AddResource("orders-api", resource => resource.UseInProcess());

await using WebApplication application = builder.Build();
await application.RunAsync();
```

With `StripPrefix()`, edge forwards `/orders/42` as `/42`; without it, orders-api maps its routes under
`/orders`. That is the only coupling, and it is the owner's choice in the gateway program.

### 4d. The upstream resource program (edge)

`Shop.Edge/Program.cs` (the customer's Sdk.LoadBalancer executable)

```csharp
using System;

using Assimalign.Cohesion.ApplicationModel.Hosting.InProcess;
using Assimalign.Cohesion.ApplicationModel.Hosting.Kubernetes;
using Assimalign.Cohesion.LoadBalancer;
using Assimalign.Cohesion.LoadBalancer.Hosting;
using Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel;

LoadBalancerApplicationBuilder builder = LoadBalancerApplication.CreateBuilder(args);

// Edge's own routes, written in code. They always win an exact collision.   [LoadBalancer area program]
builder.AddRoute(new LoadBalancerRoute(
    Host: null, LoadBalancerPathMatch.Prefix("/"), new Uri("http://storefront:8080"), StripPrefix: false));

builder.Services.AddResource("edge", resource => resource
    .UseInProcess()          // §4b and the slice 1 test
    .UseKubernetes()         // §4a; the platform's instance client also reports what edge applied (rule 8)
    .AcceptPathRules(rules =>      // without this, no routes point is published: every entry answers PointUnavailable
    {
        rules.AllowedPrefixes.Add("/orders");
        rules.AllowedPrefixes.Add("/catalog");
        rules.AllowedPrefixes.Add("/products");
        rules.MaxRulesPerOwner = 16;
        // RequireBoundBackends stays true: a backend must be an output the gateway filled in, never a literal URL.
    }));

await using LoadBalancerApplication application = builder.Build();
await application.RunAsync();
```

How edge receives the rules: `AcceptPathRules` adds an attachment point (§4f, `LoadBalancerRoutesAttachmentPoint`)
to the resource. Its descriptor (`routes`, `loadbalancer.route/v1`) rides in the instance manifest. On
publication, `ApplicationInstanceService.StartingAsync` restores action snapshots, then applies the attachment
sets the answer carries, before any service starts serving, and reports the results to the gateway. After that,
the gateway's live deliveries arrive through the platform's control-plane channel into
`ApplicationInstanceControlPlane.ApplyAttachmentsAsync`, and the call's answer is the acknowledgement. Either way
the point validates every entry and swaps the route table's attached routes in one step, and nothing a rule
contains can fail edge's start (rule 12).

### 4e. Core types

#### Identity root: `Assimalign.Cohesion.ApplicationModel`

`GatewayName` moves here from Definition, in the same namespace: source compatible, binary breaking (in-repo and
`cohesion-platforms` rebuild). Protocol needs it for owner identity, and the identity root is what both sides
share (D23).

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel/src/Assimalign.Cohesion.ApplicationModel.csproj` (added items)

```xml
<ItemGroup>
	<CohesionValueType Include="ValueObjects\GatewayName.cs" ObjectRuntimeType="String" ObjectNamespace="Assimalign.Cohesion.ApplicationModel" ObjectAccessModifier="public" ObjectHasImplicitOperators="true" ObjectHasIsValidMethod="true" ObjectComparison="Ordinal" />
	<CohesionValueType Include="ValueObjects\AttachmentPointName.cs" ObjectRuntimeType="String" ObjectNamespace="Assimalign.Cohesion.ApplicationModel" ObjectAccessModifier="public" ObjectHasImplicitOperators="true" ObjectHasIsValidMethod="true" ObjectComparison="Ordinal" />
	<CohesionValueType Include="ValueObjects\AttachmentKind.cs" ObjectRuntimeType="String" ObjectNamespace="Assimalign.Cohesion.ApplicationModel" ObjectAccessModifier="public" ObjectHasImplicitOperators="true" ObjectHasIsValidMethod="true" ObjectComparison="Ordinal" />
	<CohesionValueType Include="ValueObjects\AttachmentKey.cs" ObjectRuntimeType="String" ObjectNamespace="Assimalign.Cohesion.ApplicationModel" ObjectAccessModifier="public" ObjectHasImplicitOperators="true" ObjectHasIsValidMethod="true" ObjectComparison="Ordinal" />
</ItemGroup>
```

`AttachmentPointName` uses the shared hyphenated-words grammar (`routes`, `path-rules`, at most 64).
`AttachmentKind` is `<area>.<entry>/v<major>`, lowercase (`loadbalancer.route/v1`, at most 128). The key:

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel/src/ValueObjects/AttachmentKey.cs`

```csharp
namespace Assimalign.Cohesion.ApplicationModel;

/// <summary>
/// Names one entry on an attachment point, the unit an owner holds and two owners conflict on, such as
/// <c>*|prefix|/orders</c>.
/// </summary>
/// <remarks>
/// The target's area derives the key from the entry, so two spellings of one rule have one key. A key is 1 to 253
/// printable ASCII characters (0x21 to 0x7E) and compares ordinally.
/// </remarks>
public readonly partial struct AttachmentKey
{
    /// <summary>Validates the attachment key grammar.</summary>
    /// <param name="value">The candidate value.</param>
    /// <param name="message">The rejection reason, if any.</param>
    /// <returns>Whether the candidate is valid.</returns>
    public static partial bool IsValid(string value, out string? message)
    {
        message = ErrorMessages.AttachmentKeyInvalid;
        if (value is null || value.Length is 0 or > 253)
        {
            return false;
        }

        foreach (char character in value)
        {
            if (character is < '!' or > '~')
            {
                return false;
            }
        }

        message = null;
        return true;
    }
}
```

#### Definition: `Assimalign.Cohesion.ApplicationModel` (references the identity root only, D23)

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Definition/src/Abstractions/IApplicationResourceReference.cs`

```csharp
namespace Assimalign.Cohesion.ApplicationModel;

/// <summary>
/// Refers to an application resource by where it is declared: its gateway, provider, and name.
/// </summary>
/// <remarks>
/// A definition is a reference to a resource of its own gateway. A child gateway's model gets a reference to one
/// of its parent's resources from <see cref="IApplicationModelParent.Resource"/>; the reference declares nothing,
/// because the parent's model declares the resource. An attachment targets a reference.
/// </remarks>
public interface IApplicationResourceReference : IApplicationResource
{
    /// <summary>Gets the name of the gateway whose model declares the resource.</summary>
    GatewayName Gateway { get; }

    /// <summary>Gets the placeholder for the endpoint the resource's platform gives it.</summary>
    ApplicationResourceOutput Endpoint => Output(OutputName.Endpoint);

    /// <summary>Gets the placeholder for one of the resource's outputs.</summary>
    /// <param name="name">The output's name.</param>
    /// <returns>The placeholder.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="name"/> is <see langword="default"/>.</exception>
    ApplicationResourceOutput Output(OutputName name);
}
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Definition/src/Abstractions/IApplicationResourceDefinition.cs` (changes only)

```csharp
using System.Collections.Generic;
using System.Text.Json;

namespace Assimalign.Cohesion.ApplicationModel;

// CHANGED: a definition is now a reference to a resource of its own gateway. Output and Endpoint move up to
// IApplicationResourceReference; callers are unaffected.
public interface IApplicationResourceDefinition : IApplicationResourceReference
{
    /// <inheritdoc/>
    GatewayName IApplicationResourceReference.Gateway => Set.Name;

    /// <summary>
    /// Gets the entries this resource owns on other resources' attachment points, in declaration order.
    /// </summary>
    IReadOnlyList<ApplicationResourceAttachment> Attachments { get; }

    /// <summary>
    /// Declares an entry this resource owns on an attachment point of another resource.
    /// </summary>
    /// <remarks>
    /// The entry is desired state the gateway holds in its ledger, outside both resources' manifests: declaring,
    /// changing, or removing it redeploys neither resource and orders nothing. The gateway applies it once this
    /// resource, the target, and every resource a binding names are ready, and withdraws it when this resource
    /// stops declaring it. The target is a resource of this gateway or a reference to one of the parent's. The
    /// key is the unit of ownership: another owner's entry under the same key conflicts. Declaring the same
    /// target, point, and key again replaces the entry. Area packages call this from typed verbs, such as
    /// <c>AddPathRule</c>; the value is copied.
    /// </remarks>
    /// <param name="target">The resource whose point accepts the entry.</param>
    /// <param name="point">The point's name, such as <c>routes</c>.</param>
    /// <param name="kind">The entry's kind, such as <c>loadbalancer.route/v1</c>; one kind per target and point.</param>
    /// <param name="key">The entry's key, normalized by the target's area.</param>
    /// <param name="value">The entry, a JSON object of at most 16 KiB.</param>
    /// <param name="isOptional">Whether <c>EnsureAttachmentsApplied</c> leaves the entry out; a refusal never stops anything either way.</param>
    /// <param name="bindings">Outputs the gateway writes into the value before it delivers it.</param>
    /// <returns>This definition.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="target"/> or <paramref name="bindings"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.ArgumentException">
    /// <paramref name="target"/> is this resource, is in this gateway but not declared, or is in a gateway that is
    /// neither this one nor its parent; a name is <see langword="default"/>; the value is not a JSON object or is
    /// too large; the group already has another kind or 64 entries; or a binding's pointer does not address a
    /// JSON null.
    /// </exception>
    /// <exception cref="System.InvalidOperationException">The model is built.</exception>
    IApplicationResourceDefinition Attach(IApplicationResourceReference target, AttachmentPointName point, AttachmentKind kind,
        AttachmentKey key, JsonElement value, bool isOptional, params ApplicationAttachmentBinding[] bindings);

    /// <summary>Declares a required entry on another resource's attachment point.</summary>
    /// <param name="target">The resource whose point accepts the entry.</param>
    /// <param name="point">The point's name.</param>
    /// <param name="kind">The entry's kind.</param>
    /// <param name="key">The entry's key.</param>
    /// <param name="value">The entry.</param>
    /// <param name="bindings">Outputs the gateway writes into the value.</param>
    /// <returns>This definition.</returns>
    IApplicationResourceDefinition Attach(IApplicationResourceReference target, AttachmentPointName point, AttachmentKind kind,
        AttachmentKey key, JsonElement value, params ApplicationAttachmentBinding[] bindings)
        => Attach(target, point, kind, key, value, false, bindings);

    /// <summary>
    /// Admits entries on one of this resource's points from owners outside this gateway.
    /// </summary>
    /// <remarks>
    /// Without an admission, owners in this gateway are admitted and no other owner is. The admission is recorded
    /// outside the resource's manifest, so changing it does not redeploy the resource. Declaring the same point
    /// again replaces the admission.
    /// </remarks>
    /// <param name="point">The point.</param>
    /// <param name="admission">Who may attach.</param>
    /// <returns>This definition.</returns>
    /// <exception cref="System.ArgumentNullException"><paramref name="admission"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.ArgumentException"><paramref name="point"/> is <see langword="default"/>.</exception>
    IApplicationResourceDefinition AdmitAttachments(AttachmentPointName point, ApplicationAttachmentAdmission admission);

    /// <summary>
    /// Declares the permissions this resource needs on one of the parent gateway's resources.   [Phase 4]
    /// </summary>
    /// <remarks>A dependency on a parent's resource orders nothing: joining already orders the child after it (G26).</remarks>
    /// <param name="resource">The parent's resource, from <see cref="IApplicationModelParent.Resource"/>.</param>
    /// <param name="permissions">The permissions this resource needs on it.</param>
    /// <returns>This definition.</returns>
    IApplicationResourceDefinition DependsOn(IApplicationResourceReference resource, params Permission[] permissions);

    // Existing members unchanged. DependsOn(IApplicationResourceDefinition, ...) now locates its target through
    // the set's index and ReferenceEquals(target.Set, Set), not `is ApplicationResourceDefinition`, so an area's
    // typed wrapper is accepted wherever a definition is.
}
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Definition/src/Abstractions/IApplicationAttachments.cs`

```csharp
using System.Text.Json;

namespace Assimalign.Cohesion.ApplicationModel;

/// <summary>
/// The entries one owner attaches to one target, inside <c>AttachTo</c>'s callback, where an area's typed verbs
/// add them.
/// </summary>
/// <remarks>
/// <typeparamref name="TTarget"/> is covariant, so an area's verb on <c>IApplicationAttachments&lt;ILoadBalancerResource&gt;</c>
/// applies to a typed LoadBalancer definition and to a reference to the parent's alike.
/// </remarks>
/// <typeparam name="TTarget">The target's type.</typeparam>
public interface IApplicationAttachments<out TTarget>
    where TTarget : IApplicationResourceReference
{
    /// <summary>Gets the resource that owns the entries.</summary>
    IApplicationResourceDefinition Owner { get; }

    /// <summary>Gets the resource whose point accepts them.</summary>
    TTarget Target { get; }

    /// <summary>Declares one entry; see <see cref="IApplicationResourceDefinition.Attach(IApplicationResourceReference, AttachmentPointName, AttachmentKind, AttachmentKey, JsonElement, bool, ApplicationAttachmentBinding[])"/>.</summary>
    /// <param name="point">The point's name.</param>
    /// <param name="kind">The entry's kind.</param>
    /// <param name="key">The entry's key.</param>
    /// <param name="value">The entry.</param>
    /// <param name="isOptional">Whether a refusal is only reported.</param>
    /// <param name="bindings">Outputs the gateway writes into the value.</param>
    /// <returns>These attachments, for chaining.</returns>
    IApplicationAttachments<TTarget> Attach(AttachmentPointName point, AttachmentKind kind, AttachmentKey key,
        JsonElement value, bool isOptional, params ApplicationAttachmentBinding[] bindings);
}
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Definition/src/Extensions/ApplicationResourceAttachmentExtensions.cs`

```csharp
using System;

using Assimalign.Cohesion.ApplicationModel.Internal;

namespace Assimalign.Cohesion.ApplicationModel;

/// <summary>
/// Declares the entries a resource attaches to another, in one callback per target.
/// </summary>
public static class ApplicationResourceAttachmentExtensions
{
    extension<TOwner>(TOwner owner)
        where TOwner : IApplicationResourceDefinition
    {
        /// <summary>
        /// Declares the entries this resource owns on <paramref name="target"/>'s attachment points.
        /// </summary>
        /// <param name="target">The resource whose points accept the entries.</param>
        /// <param name="attach">Adds the entries, typically with the target area's typed verbs.</param>
        /// <typeparam name="TTarget">The target's type, which selects the area's verbs.</typeparam>
        /// <returns>The owner, keeping its own type for chaining.</returns>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="owner"/>, <paramref name="target"/>, or <paramref name="attach"/> is <see langword="null"/>.
        /// </exception>
        public TOwner AttachTo<TTarget>(TTarget target, Action<IApplicationAttachments<TTarget>> attach)
            where TTarget : IApplicationResourceReference
        {
            ArgumentNullException.ThrowIfNull(owner);
            ArgumentNullException.ThrowIfNull(target);
            ArgumentNullException.ThrowIfNull(attach);

            // The generic builder only forwards to owner.Attach, so no generic virtual method is involved.
            attach(new ApplicationAttachments<TTarget>(owner, target));
            return owner;
        }
    }
}
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Definition/src/ApplicationResourceAttachment.cs`
and its companions, one file each in `src/`:

```csharp
using System.Collections.Generic;
using System.Text.Json;

namespace Assimalign.Cohesion.ApplicationModel;

/// <summary>One entry a resource owns on another resource's attachment point, as manifest data.</summary>
/// <param name="Provider">The owner's provider, in this gateway.</param>
/// <param name="Name">The owner's name.</param>
/// <param name="TargetGateway">The target's gateway: this one or its parent.</param>
/// <param name="TargetProvider">The target's provider.</param>
/// <param name="TargetName">The target's name.</param>
/// <param name="Point">The point that accepts the entry.</param>
/// <param name="Kind">The entry's kind.</param>
/// <param name="Key">The entry's key, unique per target and point across the model.</param>
/// <param name="Value">The entry, with JSON nulls where bindings write outputs.</param>
/// <param name="Bindings">The outputs the gateway writes into the value.</param>
public sealed record ApplicationResourceAttachment(
    ProviderName Provider,
    ResourceName Name,
    GatewayName TargetGateway,
    ProviderName TargetProvider,
    ResourceName TargetName,
    AttachmentPointName Point,
    AttachmentKind Kind,
    AttachmentKey Key,
    JsonElement Value,
    IReadOnlyList<ApplicationAttachmentBinding> Bindings)
{
    /// <summary>Gets whether <c>EnsureAttachmentsApplied</c> leaves the entry out.</summary>
    public bool IsOptional { get; init; }
}

/// <summary>An output the gateway writes into an attachment's value before it delivers it.</summary>
/// <param name="Pointer">An RFC 6901 JSON pointer into the value that addresses a JSON null, such as <c>/backend</c>.</param>
/// <param name="Output">The output whose value is written there.</param>
public sealed record ApplicationAttachmentBinding(string Pointer, ApplicationResourceOutput Output);

/// <summary>Who may attach to a point, beyond the target's own gateway.</summary>
/// <param name="Scope">Whose owners are admitted.</param>
/// <param name="Gateways">The gateways admitted when <paramref name="Scope"/> is <see cref="ApplicationAttachmentScope.Gateways"/>.</param>
/// <param name="Providers">The owners' providers admitted; empty for every provider.</param>
public sealed record ApplicationAttachmentAdmission(
    ApplicationAttachmentScope Scope,
    IReadOnlyList<GatewayName> Gateways,
    IReadOnlyList<ProviderName> Providers)
{
    /// <summary>Gets an admission of every child gateway's owners.</summary>
    public static ApplicationAttachmentAdmission Children { get; } = new(ApplicationAttachmentScope.Children, [], []);

    /// <summary>Admits the owners of the named gateways.</summary>
    /// <param name="gateways">The gateways; at least one.</param>
    /// <returns>The admission.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="gateways"/> is empty or has a <see langword="default"/> name.</exception>
    public static ApplicationAttachmentAdmission FromGateways(params GatewayName[] gateways) { /* ... */ }

    /// <summary>Narrows the admission to owners of the named providers.</summary>
    /// <param name="providers">The providers; at least one.</param>
    /// <returns>A narrowed copy.</returns>
    public ApplicationAttachmentAdmission AllowProviders(params ProviderName[] providers) { /* ... */ }
}

/// <summary>Whose owners an admission covers.</summary>
public enum ApplicationAttachmentScope
{
    /// <summary>Owners in the target's own gateway; the default with no admission.</summary>
    Gateway = 0,

    /// <summary>Owners in the target's gateway and in every child that joins it.</summary>
    Children = 1,

    /// <summary>Owners in the target's gateway and in the named gateways.</summary>
    Gateways = 2,
}

/// <summary>One resource's admission on one of its points, as manifest data.</summary>
/// <param name="Provider">The target's provider.</param>
/// <param name="Name">The target's name.</param>
/// <param name="Point">The point.</param>
/// <param name="Admission">Who may attach.</param>
public sealed record ApplicationResourceAdmission(ProviderName Provider, ResourceName Name, AttachmentPointName Point, ApplicationAttachmentAdmission Admission);
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Definition/src/ApplicationModelManifest.cs` (amended)

```csharp
using System.Collections.Generic;

namespace Assimalign.Cohesion.ApplicationModel;

public sealed record ApplicationModelManifest(
    GatewayName Name,
    GatewayName? Parent,
    IReadOnlyList<ApplicationResourceManifest> Resources)
{
    /// <summary>
    /// Gets the entries the gateway's resources own on other resources' points. They sit outside every resource
    /// manifest, so no resource's revision depends on them.
    /// </summary>
    public IReadOnlyList<ApplicationResourceAttachment> Attachments { get; init; } = [];

    /// <summary>Gets the admissions the gateway's resources declare on their points.</summary>
    public IReadOnlyList<ApplicationResourceAdmission> Admissions { get; init; } = [];
}
```

[Certain] `ApplicationModelManifest` is serialized nowhere today (`ApplicationGatewayManifestJsonContext` covers
only `ApplicationResourceManifest`), so the init lists touch no compatibility pin. `IApplicationModelParent`
gains `IApplicationResourceReference Resource(ProviderName provider, ResourceName name)` in phase 4.

**`ApplicationModel.Create` adds these checks** (D11, one `ErrorMessages` entry each):

- The owner is declared, and is not the target.
- The target's gateway is this one or the parent; a cross-gateway target without a parent is refused, and a
  same-gateway target must be declared.
- (target gateway, target, point, key) is unique across the manifest: `ApplicationAttachmentDuplicate` names
  both owners.
- One kind per (owner, target, point) group; at most 64 entries per group.
- The value is a JSON object of at most 16 KiB UTF-8; each binding pointer is valid RFC 6901 and addresses a
  JSON null; each binding's output belongs to a declared resource of this gateway or to the parent.
- At most one admission per (resource, point), on a declared resource; `Gateways` scope names at least one
  gateway, the other scopes name none.

#### Protocol: `Assimalign.Cohesion.ApplicationModel` (wire records; additive under P1)

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Protocol/src/ApplicationAttachmentSet.cs` and
companions, one file each:

```csharp
using System;
using System.Collections.Generic;
using System.Text.Json;

namespace Assimalign.Cohesion.ApplicationModel;

/// <summary>The resource that owns an attachment, as the gateway that holds it identifies it.</summary>
/// <param name="Gateway">The owner's gateway.</param>
/// <param name="Provider">The owner's provider.</param>
/// <param name="Name">The owner's name.</param>
public sealed record ApplicationAttachmentOwner(GatewayName Gateway, ProviderName Provider, ResourceName Name);

/// <summary>
/// Identifies one set a gateway delivers to a point: the ledger that composed it, then the run's epoch (G35) and a
/// sequence within the run.
/// </summary>
/// <remarks>
/// Epochs and sequences order sets only within one ledger. A gateway whose record was lost (the in-memory default
/// store, a recreated file) starts a new ledger with a new id and restarts both numbers, so an instance that
/// outlived the old record must take the new ledger's first set instead of comparing numbers across ledgers.
/// </remarks>
/// <param name="Ledger">The ledger's incarnation id: created with the ledger and saved with the gateway's record.</param>
/// <param name="Epoch">The epoch of the gateway run that composed the set.</param>
/// <param name="Sequence">The set's sequence within the run.</param>
public readonly record struct AttachmentGeneration(Guid Ledger, long Epoch, long Sequence)
{
    /// <summary>Gets whether a set of this generation replaces one of <paramref name="applied"/>.</summary>
    /// <param name="applied">The generation in effect.</param>
    /// <returns><see langword="true"/> for another ledger, or a newer epoch or sequence in the same one.</returns>
    public bool Supersedes(AttachmentGeneration applied)
    {
        if (Ledger != applied.Ledger)
        {
            return true;
        }

        return Epoch != applied.Epoch ? Epoch > applied.Epoch : Sequence > applied.Sequence;
    }
}

/// <summary>An attachment point an instance declares in its manifest.</summary>
/// <param name="Name">The point's name.</param>
/// <param name="Kind">The kind of entry it accepts.</param>
public sealed record ApplicationAttachmentPointDescriptor(AttachmentPointName Name, AttachmentKind Kind);

/// <summary>One entry of a delivered set.</summary>
/// <param name="Id">The entry's id, derived from its owner, target, point, and key.</param>
/// <param name="Owner">The entry's owner.</param>
/// <param name="Key">The entry's key.</param>
/// <param name="Value">The entry, with its bindings filled in.</param>
/// <param name="Bound">The JSON pointers the gateway filled in from outputs.</param>
public sealed record ApplicationAttachmentEntry(
    AttachmentId Id,
    ApplicationAttachmentOwner Owner,
    AttachmentKey Key,
    JsonElement Value,
    IReadOnlyList<string> Bound);

/// <summary>
/// A point's whole set: the entries that hold their keys, oldest admitted first. Applying it replaces the previous
/// set; an empty set withdraws every entry.
/// </summary>
/// <param name="Point">The point.</param>
/// <param name="Kind">The entries' kind.</param>
/// <param name="Generation">The set's generation.</param>
/// <param name="Entries">The entries.</param>
public sealed record ApplicationAttachmentSet(
    AttachmentPointName Point,
    AttachmentKind Kind,
    AttachmentGeneration Generation,
    IReadOnlyList<ApplicationAttachmentEntry> Entries);

/// <summary>Why an entry is or is not in effect.</summary>
public enum ApplicationAttachmentReason
{
    /// <summary>Not yet delivered, or the target is not yet ready.</summary>
    Pending = 0,
    /// <summary>The target applied the entry.</summary>
    Accepted,
    /// <summary>The target's code refused the entry.</summary>
    Rejected,
    /// <summary>The target's own configuration holds the same rule.</summary>
    OwnedByTarget,
    /// <summary>The target's gateway does not admit the owner.</summary>
    NotAdmitted,
    /// <summary>No registered instance of the target declares the point with the entry's kind.</summary>
    PointUnavailable,
    /// <summary>The target is not declared, or was retired.</summary>
    TargetNotFound,
    /// <summary>An earlier admitted owner holds the key.</summary>
    Conflicted,
}

/// <summary>A target's answer for one entry.</summary>
/// <param name="Id">The entry.</param>
/// <param name="Reason">The answer.</param>
/// <param name="Message">Why, for a refusal.</param>
public sealed record ApplicationAttachmentVerdict(AttachmentId Id, ApplicationAttachmentReason Reason, string? Message);

/// <summary>A target instance's answer to one set: its acknowledgement.</summary>
/// <param name="Point">The point.</param>
/// <param name="Applied">The generation now in effect; still the previous one when the point failed to apply the set.</param>
/// <param name="Verdicts">One verdict per entry of the set answered; all <c>Rejected</c> when the point failed to apply it.</param>
public sealed record ApplicationAttachmentResult(AttachmentPointName Point, AttachmentGeneration Applied, IReadOnlyList<ApplicationAttachmentVerdict> Verdicts);
```

`AttachmentId` is a Guid value object (`ValueObjects/AttachmentId.cs`) with
`AttachmentId.FromAttachment(owner, targetGateway, targetProvider, targetName, point, key)`: an RFC 9562 version 5
UUID in its own namespace, derived and never declared, like `ResourceId.FromName`.

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Protocol/src/ApplicationInstanceManifest.cs` and
`ApplicationInstancePublication.cs` (amended)

```csharp
using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Assimalign.Cohesion.ApplicationModel;

public sealed record ApplicationInstanceManifest(
    ProviderName Provider,
    ResourceName Name,
    InstanceKey Key,
    DeploymentId? Deployment,
    Uri? ControlPlaneEndpoint,
    IReadOnlyList<ApplicationActionDescriptor> Actions)
{
    /// <summary>
    /// Gets the attachment points the instance accepts entries on, or <see langword="null"/> for none.
    /// </summary>
    /// <remarks>
    /// Null, not empty, and omitted when null: instance manifests are persisted in the gateway's record, which
    /// <c>ApplicationGatewayCompatibilityTests</c> pins byte for byte.
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ApplicationAttachmentPointDescriptor>? AttachmentPoints { get; init; }
}

public sealed record ApplicationInstancePublication(IReadOnlyList<ApplicationActionSnapshot> Snapshots, TimeSpan? Lease)
{
    /// <summary>
    /// Gets the current set of each point the instance declared, or <see langword="null"/> for none. The instance
    /// applies them after it restores its snapshots and before it serves.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ApplicationAttachmentSet>? Attachments { get; init; }
}
```

`ApplicationProtocolJsonContext` gains `[JsonSerializable(typeof(ApplicationAttachmentSet))]` and
`[JsonSerializable(typeof(ApplicationAttachmentResult))]`.

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Protocol/src/Abstractions/IApplicationInstanceAttachmentReporter.cs`
(beside `IApplicationInstancePublisher`, the same capability pattern as the gateway's attachment client)

```csharp
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.ApplicationModel;

/// <summary>
/// Reports to the gateway what an instance applied from a publication answer. A platform's instance client
/// implements it beside <see cref="IApplicationInstancePublisher"/>, over the same channel, and the gateway's
/// endpoint logic implements both.
/// </summary>
/// <remarks>
/// A live delivery is answered in its own call and needs no report. Without a report, an instance that took its
/// set from a publication answer (every new, scaled-out, restarted, or healed instance) could refuse an entry and
/// the gateway would never learn it. A resource that declares an attachment point fails to build on a platform
/// client that does not implement this, so a platform without support fails at build, not at the first rule.
/// </remarks>
public interface IApplicationInstanceAttachmentReporter
{
    /// <summary>Reports the results of the sets one publication answer carried.</summary>
    /// <param name="manifest">The instance's manifest, as it published.</param>
    /// <param name="results">One result per set.</param>
    /// <param name="cancellationToken">Cancels the report.</param>
    /// <returns>
    /// <see langword="true"/> when the gateway recorded the results; <see langword="false"/> when it does not know
    /// the instance, which then publishes again, as after a renewal answered <see langword="false"/>.
    /// </returns>
    ValueTask<bool> ReportAttachmentsAsync(ApplicationInstanceManifest manifest, IReadOnlyList<ApplicationAttachmentResult> results, CancellationToken cancellationToken = default);
}
```

#### Hosting: `Assimalign.Cohesion.ApplicationModel.Hosting` (never references Definition, Hosting D16)

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Hosting/src/Abstractions/IApplicationInstanceAttachmentPoint.cs`

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.ApplicationModel.Hosting;

/// <summary>
/// An attachment point of one running instance: it accepts the entries other resources own and applies them.
/// </summary>
public interface IApplicationInstanceAttachmentPoint
{
    /// <summary>Gets the point's name and the kind of entry it accepts, as the instance's manifest declares them.</summary>
    ApplicationAttachmentPointDescriptor Descriptor { get; }

    /// <summary>
    /// Validates every entry of <paramref name="set"/> and applies the accepted ones in place of the previous set.
    /// </summary>
    /// <remarks>
    /// A refused entry is a verdict. The control plane answers anything this method throws, other than for
    /// cancellation, as <c>Rejected</c> for every entry of the set with the previous set still in effect, so a
    /// throw never fails the instance's start (Hosting D5) or a delivery. A set that does not supersede the one in
    /// effect is answered with the verdicts already given.
    /// </remarks>
    /// <param name="set">The point's whole set.</param>
    /// <param name="cancellationToken">Cancels the application.</param>
    /// <returns>The generation in effect and a verdict per entry.</returns>
    /// <exception cref="System.ArgumentException"><paramref name="set"/> is for another point or kind.</exception>
    ValueTask<ApplicationAttachmentResult> ApplyAsync(ApplicationAttachmentSet set, CancellationToken cancellationToken = default);
}
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Hosting/src/ApplicationInstanceAttachmentPoint.T.cs`
(the D11 pattern: an interface plus a sealed generic)

```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.ApplicationModel.Hosting;

/// <summary>
/// An attachment point over typed entries: it reads each entry through a source-generated contract, lets the
/// area's code check the whole set, and applies the accepted entries in one call.
/// </summary>
/// <remarks>
/// <see cref="ApplicationInstanceControlPlane"/> calls it one set at a time, under its mutation gate; it is not
/// safe for concurrent calls of its own.
/// </remarks>
/// <typeparam name="TEntry">The entry's type.</typeparam>
public sealed class ApplicationInstanceAttachmentPoint<TEntry> : IApplicationInstanceAttachmentPoint
{
    private readonly JsonTypeInfo<TEntry> _entryType;
    private readonly ApplicationInstanceAttachmentValidator<TEntry> _validate;
    private readonly Func<IReadOnlyList<ApplicationInstanceAttachment<TEntry>>, CancellationToken, ValueTask> _apply;
    private ApplicationAttachmentResult? _last;
    private IReadOnlyList<ApplicationInstanceAttachment<TEntry>> _current = [];

    private ApplicationInstanceAttachmentPoint(
        ApplicationAttachmentPointDescriptor descriptor,
        JsonTypeInfo<TEntry> entryType,
        ApplicationInstanceAttachmentValidator<TEntry> validate,
        Func<IReadOnlyList<ApplicationInstanceAttachment<TEntry>>, CancellationToken, ValueTask> apply)
    {
        Descriptor = descriptor;
        _entryType = entryType;
        _validate = validate;
        _apply = apply;
    }

    /// <inheritdoc/>
    public ApplicationAttachmentPointDescriptor Descriptor { get; }

    /// <summary>Gets the generation in effect, or <see langword="default"/> before the first set.</summary>
    public AttachmentGeneration Applied => _last?.Applied ?? default;

    /// <summary>Gets the accepted entries in effect, oldest admitted first.</summary>
    public IReadOnlyList<ApplicationInstanceAttachment<TEntry>> Current => _current;

    /// <summary>Creates a point.</summary>
    /// <param name="name">The point's name.</param>
    /// <param name="kind">The kind of entry it accepts.</param>
    /// <param name="entryType">The entry's source-generated JSON contract.</param>
    /// <param name="validate">Checks the readable entries of a set, one check per entry.</param>
    /// <param name="apply">Puts the accepted entries in effect, replacing the previous ones.</param>
    /// <returns>The point.</returns>
    /// <exception cref="ArgumentException">
    /// <paramref name="name"/> or <paramref name="kind"/> is <see langword="default"/>, or the contract's options do
    /// not respect required constructor parameters and nullable annotations.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="entryType"/>, <paramref name="validate"/>, or <paramref name="apply"/> is <see langword="null"/>.</exception>
    public static ApplicationInstanceAttachmentPoint<TEntry> Create(
        AttachmentPointName name,
        AttachmentKind kind,
        JsonTypeInfo<TEntry> entryType,
        ApplicationInstanceAttachmentValidator<TEntry> validate,
        Func<IReadOnlyList<ApplicationInstanceAttachment<TEntry>>, CancellationToken, ValueTask> apply)
    {
        // Guards for each argument. Entries come from other teams' programs, so reads are strict: a missing or null
        // non-nullable member is a JsonException, an unreadable entry, never a null the area's code meets.
        if (!entryType.Options.RespectRequiredConstructorParameters || !entryType.Options.RespectNullableAnnotations)
        {
            throw new ArgumentException(ErrorMessages.AttachmentContractNotStrict, nameof(entryType));
        }

        return new ApplicationInstanceAttachmentPoint<TEntry>(new ApplicationAttachmentPointDescriptor(name, kind), entryType, validate, apply);
    }

    /// <inheritdoc/>
    public async ValueTask<ApplicationAttachmentResult> ApplyAsync(ApplicationAttachmentSet set, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(set);
        if (set.Point != Descriptor.Name || set.Kind != Descriptor.Kind)
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.AttachmentSetMismatch,
                set.Point, set.Kind, Descriptor.Name, Descriptor.Kind), nameof(set));
        }

        // A late or repeated delivery from the same ledger: answer what that decision was. A set from another
        // ledger always supersedes, so a reset gateway record never leaves a withdrawn rule in effect here.
        if (_last is { } last && !set.Generation.Supersedes(last.Applied))
        {
            return last;
        }

        var verdicts = new ApplicationAttachmentVerdict[set.Entries.Count];
        var readable = new List<ApplicationInstanceAttachment<TEntry>>(set.Entries.Count);
        var positions = new List<int>(set.Entries.Count);
        for (int index = 0; index < set.Entries.Count; index++)
        {
            ApplicationAttachmentEntry entry = set.Entries[index];
            if (TryRead(entry.Value, out TEntry? value))
            {
                readable.Add(new ApplicationInstanceAttachment<TEntry>(entry.Id, entry.Owner, entry.Key, value!, entry.Bound));
                positions.Add(index);
            }
            else
            {
                verdicts[index] = new ApplicationAttachmentVerdict(entry.Id, ApplicationAttachmentReason.Rejected, Resources.AttachmentEntryUnreadable);
            }
        }

        // The area's code sees the whole set, oldest admitted first, so caps and cross-entry checks are possible.
        ApplicationInstanceAttachmentCheck[] checks = new ApplicationInstanceAttachmentCheck[readable.Count];
        checks.AsSpan().Fill(ApplicationInstanceAttachmentCheck.Accept);
        _validate(readable, checks);

        var accepted = new List<ApplicationInstanceAttachment<TEntry>>(readable.Count);
        for (int index = 0; index < readable.Count; index++)
        {
            ApplicationInstanceAttachmentCheck check = checks[index];
            ApplicationAttachmentReason reason = check.Reason is ApplicationAttachmentReason.Accepted
                or ApplicationAttachmentReason.Rejected or ApplicationAttachmentReason.OwnedByTarget
                ? check.Reason
                : ApplicationAttachmentReason.Rejected;   // a default check is a validator bug, never an acceptance
            verdicts[positions[index]] = new ApplicationAttachmentVerdict(readable[index].Id, reason, check.Message);
            if (reason == ApplicationAttachmentReason.Accepted)
            {
                accepted.Add(readable[index]);
            }
        }

        // A validator or apply that throws leaves the previous set and decision in effect (nothing above is
        // assigned yet), and the control plane answers the throw as Rejected for every entry. The instance starts,
        // and a later delivery of this or a newer generation tries again.
        await _apply(accepted, cancellationToken).ConfigureAwait(false);
        _current = accepted.AsReadOnly();
        _last = new ApplicationAttachmentResult(set.Point, set.Generation, verdicts);
        return _last;
    }

    private bool TryRead(JsonElement value, out TEntry? entry)
    {
        try
        {
            entry = value.Deserialize(_entryType);
            return entry is not null;
        }
        catch (JsonException)
        {
            // Malformed JSON, a missing required member, or a null non-nullable one (strict options, see Create):
            // the entry is refused, never handed to the area's code.
            entry = default;
            return false;
        }
    }
}
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Hosting/src/ApplicationInstanceAttachmentValidator.cs`,
`ApplicationInstanceAttachmentCheck.cs`, `ApplicationInstanceAttachment.T.cs`

```csharp
using System;
using System.Collections.Generic;

namespace Assimalign.Cohesion.ApplicationModel.Hosting;

/// <summary>Checks the readable entries of one set; each entry's check starts as <see cref="ApplicationInstanceAttachmentCheck.Accept"/>.</summary>
/// <param name="entries">The entries, oldest admitted first.</param>
/// <param name="checks">One check per entry, at the same position.</param>
/// <typeparam name="TEntry">The entry's type.</typeparam>
public delegate void ApplicationInstanceAttachmentValidator<TEntry>(
    IReadOnlyList<ApplicationInstanceAttachment<TEntry>> entries,
    Span<ApplicationInstanceAttachmentCheck> checks);

/// <summary>A point's answer for one entry: accepted, refused, or held by the target's own configuration.</summary>
public readonly record struct ApplicationInstanceAttachmentCheck
{
    private ApplicationInstanceAttachmentCheck(ApplicationAttachmentReason reason, string? message)
    {
        Reason = reason;
        Message = message;
    }

    /// <summary>Gets the answer.</summary>
    public ApplicationAttachmentReason Reason { get; }

    /// <summary>Gets why, for a refusal.</summary>
    public string? Message { get; }

    /// <summary>Gets the acceptance.</summary>
    public static ApplicationInstanceAttachmentCheck Accept { get; } = new(ApplicationAttachmentReason.Accepted, null);

    /// <summary>Refuses an entry.</summary>
    /// <param name="message">Why, without echoing secrets.</param>
    /// <returns>The refusal.</returns>
    /// <exception cref="ArgumentException"><paramref name="message"/> is <see langword="null"/> or empty.</exception>
    public static ApplicationInstanceAttachmentCheck Reject(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        return new ApplicationInstanceAttachmentCheck(ApplicationAttachmentReason.Rejected, message);
    }

    /// <summary>Answers that the target's own configuration holds the same rule.</summary>
    /// <param name="message">Which rule.</param>
    /// <returns>The answer.</returns>
    /// <exception cref="ArgumentException"><paramref name="message"/> is <see langword="null"/> or empty.</exception>
    public static ApplicationInstanceAttachmentCheck OwnedByTarget(string message)
    {
        ArgumentException.ThrowIfNullOrEmpty(message);
        return new ApplicationInstanceAttachmentCheck(ApplicationAttachmentReason.OwnedByTarget, message);
    }
}

/// <summary>One typed entry as the point sees it.</summary>
/// <param name="Id">The entry's id.</param>
/// <param name="Owner">The entry's owner.</param>
/// <param name="Key">The entry's key.</param>
/// <param name="Value">The entry.</param>
/// <param name="Bound">The JSON pointers the gateway filled in from outputs.</param>
/// <typeparam name="TEntry">The entry's type.</typeparam>
public sealed record ApplicationInstanceAttachment<TEntry>(
    AttachmentId Id,
    ApplicationAttachmentOwner Owner,
    AttachmentKey Key,
    TEntry Value,
    IReadOnlyList<string> Bound);
```

Amended Hosting members (signatures; existing members unchanged):

```csharp
// src/Abstractions/IApplicationInstance.cs
/// <summary>Gets the instance's attachment points; none unless the area adds them.</summary>
/// <remarks>A default member, so the 18 area integrations compile unchanged.</remarks>
IReadOnlyCollection<IApplicationInstanceAttachmentPoint> AttachmentPoints => [];

// src/Abstractions/IApplicationInstanceControlPlane.cs
/// <summary>Applies one point's set from the gateway, from a publication answer or a live delivery.</summary>
/// <remarks>
/// Never throws but for cancellation, so neither path can fail the instance's start or a delivery: a point the
/// instance does not declare, or declares with another kind, answers every entry <c>PointUnavailable</c>, and a point
/// that throws answers every entry <c>Rejected</c> (<c>Resources.AttachmentPointFailed</c>) with the previous set in
/// effect. The guard sits here, not in the sealed generic, so it also covers a point an area implements itself.
/// </remarks>
/// <param name="set">The point's whole set.</param>
/// <param name="cancellationToken">Cancels the application.</param>
/// <returns>The point's answer.</returns>
ValueTask<ApplicationAttachmentResult> ApplyAttachmentsAsync(ApplicationAttachmentSet set, CancellationToken cancellationToken = default);
// Implementers: ApplicationInstanceControlPlane (under its _mutations gate, so a set never interleaves with a
// restore or an operator write) and InProcessControlPlane (forwards). No platform implements the interface.

// src/ApplicationInstanceOptions.cs, mirroring AddAction
/// <summary>Adds an attachment point the instance accepts entries on.</summary>
/// <param name="point">The point; the caller keeps it.</param>
/// <returns>These options.</returns>
public ApplicationInstanceOptions AddAttachmentPoint(IApplicationInstanceAttachmentPoint point);

/// <summary>Adds an attachment point created from the application's services once they exist.</summary>
/// <param name="factory">Creates the point.</param>
/// <returns>These options.</returns>
public ApplicationInstanceOptions AddAttachmentPoint(Func<IServiceProvider, IApplicationInstanceAttachmentPoint> factory);

/// <summary>Creates the added points, in the order they were added.</summary>
/// <param name="provider">The application's services.</param>
/// <returns>The points.</returns>
/// <exception cref="InvalidOperationException">Two points share a name.</exception>
public IReadOnlyList<IApplicationInstanceAttachmentPoint> CreateAttachmentPoints(IServiceProvider provider);
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Hosting/src/ApplicationInstanceService.cs`
(inside the existing `PublishAsync`, after the snapshot loop)

```csharp
// Restore snapshots, then apply each point's set, then serve (Hosting D4): routes are live before the first
// request. ApplyAttachmentsAsync answers every failure as verdicts, so applying never fails the instance's start.
var results = new List<ApplicationAttachmentResult>(publication.Attachments?.Count ?? 0);
foreach (ApplicationAttachmentSet set in publication.Attachments ?? [])
{
    results.Add(await ControlPlane.ApplyAttachmentsAsync(set, cancellationToken).ConfigureAwait(false));
}

// Kept, not thrown away: the gateway counts this instance only once it has heard what it applied. TryReportAsync
// never throws but for cancellation: a failed report is sent again on the next renewal tick, and one answered
// false (the gateway does not know the instance) leads to a new publication then, as a false renewal does.
Volatile.Write(ref _unreported, results.Count == 0 ? null : results);
await TryReportAsync(cancellationToken).ConfigureAwait(false);
```

The constructor refuses a client that is not an `IApplicationInstanceAttachmentReporter` when the instance declares
a point (`ErrorMessages.AttachmentReporterMissing`). The renewal path that publishes again applies and reports the
answer's sets the same way, and every renewal tick first sends `_unreported` if it is set.

#### Gateway: `Assimalign.Cohesion.ApplicationModel.Gateway`

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Gateway/src/Abstractions/IApplicationGatewayAttachmentClient.cs`

```csharp
using System.Threading;
using System.Threading.Tasks;

namespace Assimalign.Cohesion.ApplicationModel.Gateway;

/// <summary>
/// The gateway's client to an instance's attachment points: a capability a platform's instance client implements
/// beside <see cref="IApplicationGatewayInstanceClient"/>.
/// </summary>
/// <remarks>
/// A gateway whose model declares attachments or admissions refuses to build with an instance client that does not
/// implement it, so a platform without support fails at build, not at the first rule. The same platform's channel
/// (G39) carries its instances' reports to <c>ApplicationGateway.ReportAttachmentsAsync</c>, as it carries publications.
/// </remarks>
public interface IApplicationGatewayAttachmentClient
{
    /// <summary>Delivers one point's whole set to one instance.</summary>
    /// <param name="instance">The instance, as it published.</param>
    /// <param name="set">The set.</param>
    /// <param name="cancellationToken">Cancels the delivery.</param>
    /// <returns>The instance's acknowledgement.</returns>
    ValueTask<ApplicationAttachmentResult> ApplyAttachmentsAsync(ApplicationInstanceManifest instance, ApplicationAttachmentSet set, CancellationToken cancellationToken = default);
}
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Gateway/src/ApplicationGatewayAttachmentStatus.cs`
and `ApplicationGatewayAttachmentRecord.cs`

```csharp
using System.Collections.Generic;
using System.Text.Json;

namespace Assimalign.Cohesion.ApplicationModel.Gateway;

/// <summary>Where one attachment stands, as the gateway that holds it last saw it.</summary>
/// <param name="Id">The attachment.</param>
/// <param name="Reason">Why it is or is not in effect.</param>
/// <param name="Programmed">
/// Whether every registered instance of the target that declares the point, whatever its deployment, acknowledged
/// this generation; <see langword="false"/> while no such instance is registered.
/// </param>
/// <param name="Generation">The generation the status is for.</param>
/// <param name="Message">The target's or the gateway's reason, for a refusal.</param>
/// <param name="ConflictsWith">The holder of the key, when <paramref name="Reason"/> is <see cref="ApplicationAttachmentReason.Conflicted"/>.</param>
public sealed record ApplicationGatewayAttachmentStatus(
    AttachmentId Id,
    ApplicationAttachmentReason Reason,
    bool Programmed,
    AttachmentGeneration Generation,
    string? Message,
    AttachmentId? ConflictsWith)
{
    /// <summary>Gets whether the target accepted the attachment.</summary>
    public bool Accepted => Reason == ApplicationAttachmentReason.Accepted;
}

/// <summary>One attachment in the gateway's ledger, with its value resolved.</summary>
/// <param name="Id">The attachment's id.</param>
/// <param name="Owner">Its owner.</param>
/// <param name="TargetProvider">The target's provider, in this gateway.</param>
/// <param name="TargetName">The target's name.</param>
/// <param name="Point">The point.</param>
/// <param name="Kind">The entry's kind.</param>
/// <param name="Key">The entry's key.</param>
/// <param name="Value">The entry, with its bindings filled in.</param>
/// <param name="Bound">The pointers filled in.</param>
/// <param name="Admitted">Its admission order, gateway-wide; the oldest holds a key.</param>
/// <param name="IsOptional">Whether a refusal is only reported.</param>
/// <param name="Status">Where it stands.</param>
public sealed record ApplicationGatewayAttachmentRecord(
    AttachmentId Id,
    ApplicationAttachmentOwner Owner,
    ProviderName TargetProvider,
    ResourceName TargetName,
    AttachmentPointName Point,
    AttachmentKind Kind,
    AttachmentKey Key,
    JsonElement Value,
    IReadOnlyList<string> Bound,
    long Admitted,
    bool IsOptional,
    ApplicationGatewayAttachmentStatus Status);
```

Amended Gateway members:

```csharp
// src/ApplicationGatewayRecord.cs: all omitted when empty, so today's record bytes (G41) are unchanged.
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
public IReadOnlyList<ApplicationGatewayAttachmentRecord>? Attachments { get; init; }

[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
public long AttachmentSequence { get; init; }

// The ledger's incarnation id: created when a record has none, so a lost record means a new id (Protocol
// AttachmentGeneration).
[JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
public Guid? AttachmentLedger { get; init; }

// src/ApplicationGateway.cs
/// <summary>Gets the attachments the gateway holds, with their statuses; a lock-free view (G31).</summary>
public IReadOnlyCollection<ApplicationGatewayAttachmentRecord> Attachments { get; }

/// <summary>
/// Throws when a required attachment is not in effect, for a program or pipeline that must not report success with
/// a rule missing. The run is unaffected: nothing stops, and withdrawals, retirements, and renewals carry on.
/// </summary>
/// <remarks>
/// Reads the statuses as they stand. After <c>StartAsync</c> completes, every group step of the run has ended, so
/// each status reflects the acknowledgements its step waited for. Optional attachments are left out.
/// </remarks>
/// <exception cref="ApplicationGatewayException">
/// <c>AttachmentRefused</c>: an attachment is not Accepted and Programmed; the message names each, its reason, and
/// a conflict's holder.
/// </exception>
/// <exception cref="InvalidOperationException">The gateway has not started.</exception>
public void EnsureAttachmentsApplied();

/// <inheritdoc cref="IApplicationInstanceAttachmentReporter.ReportAttachmentsAsync"/>
/// <remarks>The endpoint logic the platform's channel calls, as for <c>PublishAsync</c> and <c>RenewAsync</c>.</remarks>
public ValueTask<bool> ReportAttachmentsAsync(ApplicationInstanceManifest manifest, IReadOnlyList<ApplicationAttachmentResult> results, CancellationToken cancellationToken = default);

/// <summary>Withdraws one attachment as an operator: its target receives the set without it, and a conflicted owner of the key is promoted.</summary>
/// <param name="id">The attachment.</param>
/// <param name="cancellationToken">Cancels the withdrawal.</param>
/// <returns>A task that completes when the new set is delivered.</returns>
/// <exception cref="ApplicationGatewayException">The gateway is not running.</exception>
public ValueTask DetachAsync(AttachmentId id, CancellationToken cancellationToken = default);

/// <summary>Withdraws every attachment a child gateway owns (break-glass).   [Phase 4]</summary>
/// <param name="owner">The child gateway.</param>
/// <param name="cancellationToken">Cancels the withdrawal.</param>
/// <returns>How many attachments were withdrawn.</returns>
public ValueTask<int> DetachAsync(GatewayName owner, CancellationToken cancellationToken = default);

// src/ApplicationGatewayBuilder.cs, in Build(), once the client is known (from UseInstanceClient or UsePlatform's factory):
if (RequiresAttachmentClient(model) && client is not IApplicationGatewayAttachmentClient)
{
    DisposeCreated(owned);
    throw new InvalidOperationException(Format(ErrorMessages.GatewayAttachmentClientMissing, Name, infrastructure!.Platform));
}

// [Phase 4] How long a lapsed child's attachments stay applied; null (the default) keeps them until the child
// rejoins without them or an operator detaches them.
public TimeSpan? OrphanedAttachmentRetention { get; set; }

// src/Exceptions/ApplicationGatewayErrorCode.cs
/// <summary>
/// A required attachment is not in effect; the message names the reason and, for a conflict, the holder. Only
/// <c>EnsureAttachmentsApplied</c> throws it: it never ends a run.
/// </summary>
AttachmentRefused,
```

`libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Gateway/src/Internal/GatewayAttachmentLedger.cs`
(a new file, so `ApplicationGateway.cs` does not grow; the essential replace)

```csharp
using System;
using System.Collections.Generic;
using System.Threading;

namespace Assimalign.Cohesion.ApplicationModel.Gateway.Internal;

// The gateway's attachments, one row list per (target, point), shared by every target's steps.
//
// Two locks, always taken in this order, never the reverse:
//   1. The target aggregate's lock, held by the caller: makes a replace (and the compose and delivery-set snapshot
//      that follow it) atomic with Register (G28), so a new instance gets the set before or after, never half of it.
//   2. _lock, held here: protects _rows and _sequence across targets. Group steps for different targets run at once
//      (G17) under different aggregate locks, so the aggregate lock alone would let two of them mutate the shared
//      dictionary and roll the sequence back, which would break "oldest admitted holds the key".
// Reads take neither: every change publishes a new read-only view (G31), which Attachments and the record's save
// (under _saves, holding no target lock) read.
internal sealed class GatewayAttachmentLedger
{
    private readonly GatewayName _gateway;
    private readonly Guid _ledger;
    private readonly Lock _lock = new();
    private readonly Dictionary<(ResourceId Target, AttachmentPointName Point), List<ApplicationGatewayAttachmentRecord>> _rows = [];
    private long _sequence;
    private LedgerView _view = new([], 0);   // replaced whole, never mutated

    public GatewayAttachmentLedger(GatewayName gateway, ApplicationGatewayRecord record)
    {
        _gateway = gateway;

        // A record without a ledger id, the first or a lost one, starts a new incarnation (rule 13).
        _ledger = record.AttachmentLedger ?? Guid.NewGuid();
        _sequence = record.AttachmentLedger is null ? 0 : record.AttachmentSequence;
        // ... load record.Attachments into _rows, then Publish()
    }

    // The rows as of the last change, for Attachments and Snapshot(); never torn, never locked.
    public IReadOnlyList<ApplicationGatewayAttachmentRecord> View => Volatile.Read(ref _view).Rows;

    // One group's owner-scoped replace, under the target's aggregate lock. Returns whether the point's set changed;
    // a change stamps the point's next generation.
    public bool Replace(ApplicationGatewayAttachmentGroup group, Func<ApplicationAttachmentOwner, AttachmentKey, bool> stillDeclared, long epoch)
    {
        lock (_lock)
        {
            bool changed = ReplaceCore(group, stillDeclared);
            if (changed)
            {
                Stamp(group.TargetProvider, group.TargetName, group.Point, epoch);
                Publish();
            }

            return changed;
        }
    }

    private bool ReplaceCore(ApplicationGatewayAttachmentGroup group, Func<ApplicationAttachmentOwner, AttachmentKey, bool> stillDeclared)
    {
        List<ApplicationGatewayAttachmentRecord> rows = RowsOf(group.TargetProvider, group.TargetName, group.Point);
        var declared = new HashSet<AttachmentKey>();
        bool changed = false;

        foreach (ApplicationGatewayAttachmentValue entry in group.Entries)
        {
            declared.Add(entry.Key);
            int mine = rows.FindIndex(row => row.Owner == group.Owner && row.Key == entry.Key);
            if (mine >= 0)
            {
                // A changed value is updated in place and keeps its admitted order, so it keeps its key.
                changed |= Update(rows, mine, entry);
                continue;
            }

            AttachmentId id = AttachmentId.FromAttachment(group.Owner, _gateway, group.TargetProvider, group.TargetName, group.Point, entry.Key);
            rows.Add(new ApplicationGatewayAttachmentRecord(id, group.Owner, group.TargetProvider, group.TargetName,
                group.Point, group.Kind, entry.Key, entry.Value, entry.Bound, ++_sequence, entry.IsOptional, Pending(id)));
            changed = true;
        }

        // Keys this owner stopped declaring in the group leave in the same generation, so a key change is atomic.
        changed |= rows.RemoveAll(row => row.Owner == group.Owner && !declared.Contains(row.Key)) > 0;

        // Same-gateway handover: a holder whose current model no longer declares the key yields it now. A holder
        // from another gateway is never taken over.
        changed |= rows.RemoveAll(row => row.Owner.Gateway == _gateway && row.Owner != group.Owner
            && declared.Contains(row.Key) && !stillDeclared(row.Owner, row.Key)) > 0;

        return changed;
    }

    // The point's whole set with its current generation: per key, the earliest admitted row holds it and every later
    // one is Conflicted and kept, so it is promoted in the generation its holder leaves. A change (Replace, Withdraw,
    // DropTarget) stamps the point (_ledger, epoch, ++_sequence) under _lock; a point last stamped in an earlier run
    // is stamped on its first compose in this one. Register calls it too, under the same aggregate lock, for a new
    // instance's publication answer, so running and new instances share one generation per content.
    public ApplicationAttachmentSet Compose(ProviderName provider, ResourceName name, AttachmentPointName point, AttachmentKind kind, long epoch)
    {
        lock (_lock)
        {
            // ... order rows by Admitted, take the first row per key (and per admitted owner), map to ApplicationAttachmentEntry
        }
    }

    // Replaces _view with a read-only copy of every row; called under _lock after each change.
    private void Publish() { /* ... */ }

    // ... RowsOf, Update, Pending, Stamp, and under _lock: Withdraw(owner), DropTarget(provider, name),
    // Acknowledge(...) for statuses. Publish() stores the sequence beside the rows in the same view, so Snapshot()
    // gives the record rows, _ledger, and a sequence that belong together.

    private sealed record LedgerView(ApplicationGatewayAttachmentRecord[] Rows, long Sequence);
}
```

`ApplicationGatewayAttachmentGroup(Owner, TargetProvider, TargetName, Point, Kind, Entries)` and
`ApplicationGatewayAttachmentValue(Key, Value, Bound, IsOptional)` are public records: the internal unit of a
group step, and the payload of phase 4's `IApplicationGatewayParent.AttachAsync`. `GatewayStep` gains an
attachment-group kind whose dependencies are the owner, the same-gateway target, and every bound output's
resource, and on which nothing depends. A group step never fails: `DeployAsync` awaits it like any step, so
`StartAsync` completes once every group has its statuses, and a refusal reaches the run only as a status
(rule 10). Group steps for different targets run at once (G17), which is why the ledger has a lock of its own.

**Events** (the gateway's existing source, ids 1–15 taken):

| Id | Event | Level | Payload |
| --- | --- | --- | --- |
| 16 | `AttachmentApplied` | Informational | `gateway`, `owner`, `target`, `point`, `entries`, `generation` |
| 17 | `AttachmentRefused` | Warning | `gateway`, `owner`, `target`, `point`, `key`, `reason` |
| 18 | `AttachmentWithdrawn` | Informational | `gateway`, `owner`, `target`, `point`, `entries` |
| 19 | `AttachmentPromoted` | Informational | `gateway`, `owner`, `target`, `point`, `key` |
| 20 | `AttachmentOrphaned` (phase 4) | Warning | `gateway`, `child`, `entries` |

No event carries a value. Keys are the area's normalized form, owned by the model's author, not request input.

**In-process pair.** `InProcessInfrastructure` implements `IApplicationGatewayAttachmentClient` the way it already
implements `RestoreAsync`:

```csharp
// libraries/ApplicationModel/Assimalign.Cohesion.ApplicationModel.Gateway.InProcess/src/InProcessInfrastructure.cs
ValueTask<ApplicationAttachmentResult> IApplicationGatewayAttachmentClient.ApplyAttachmentsAsync(
    ApplicationInstanceManifest instance, ApplicationAttachmentSet set, CancellationToken cancellationToken)
{
    ArgumentNullException.ThrowIfNull(instance);
    ArgumentNullException.ThrowIfNull(set);

    return FindControlPlane(instance).ApplyAttachmentsAsync(set, cancellationToken);
}
```

`FindControlPlane` throws (`ErrorMessages.InstanceNotAttached`) for an instance that published but has not attached its control
plane yet (G38's window, Hosting open question 7); the gateway heals it like any unanswered delivery. The instance
half's client (`Hosting.InProcess`) implements `IApplicationInstanceAttachmentReporter` by forwarding through
the in-process channel to `ApplicationGateway.ReportAttachmentsAsync`, as it forwards publications.

### 4f. The LoadBalancer area

#### New package: `Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition`

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition/src/Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition.csproj`

```xml
<Project Sdk="Microsoft.NET.Sdk">
	<PropertyGroup>
		<RootNamespace>Assimalign.Cohesion.LoadBalancer.ApplicationModel</RootNamespace>
		<Description>Declares LoadBalancer resources in a gateway program's model, and the path rules other resources attach to them. NuGet only: a gateway program references it explicitly; no shared framework carries it.</Description>
	</PropertyGroup>
	<ItemGroup>
		<!-- COHRES005: the Definition closure only (ApplicationModel.Definition, ApplicationModel, Core). -->
		<CohesionProjectReference Include="Assimalign.Cohesion.ApplicationModel.Definition" />
	</ItemGroup>
	<ItemGroup>
		<!-- The entry contract, also compiled into LoadBalancer.Hosting.ApplicationModel. -->
		<CohesionSharedSource Include="Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition" Module="Contract" />
	</ItemGroup>
	<ItemGroup>
		<CohesionValueType Include="ValueObjects\PathRulePattern.cs" ObjectRuntimeType="String" ObjectNamespace="Assimalign.Cohesion.LoadBalancer.ApplicationModel" ObjectAccessModifier="public" ObjectHasImplicitOperators="true" ObjectHasIsValidMethod="true" ObjectComparison="Ordinal" />
		<!-- RFC 1123 host names compare case-insensitively (RFC 4343). -->
		<CohesionValueType Include="ValueObjects\PathRuleHost.cs" ObjectRuntimeType="String" ObjectNamespace="Assimalign.Cohesion.LoadBalancer.ApplicationModel" ObjectAccessModifier="public" ObjectHasImplicitOperators="true" ObjectHasIsValidMethod="true" ObjectComparison="OrdinalIgnoreCase" />
	</ItemGroup>
</Project>
```

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition/src/Abstractions/ILoadBalancerResource.cs`,
`ILoadBalancerResourceDefinition.cs`, `ILoadBalancerResourceReference.cs`

```csharp
using System.Text.Json;

using Assimalign.Cohesion.ApplicationModel;

namespace Assimalign.Cohesion.LoadBalancer.ApplicationModel;

/// <summary>A LoadBalancer resource, declared here or in the parent gateway: the target the area's verbs extend.</summary>
public interface ILoadBalancerResource : IApplicationResourceReference
{
}

/// <summary>A LoadBalancer resource this gateway declares, typed so the area's verbs apply and chaining keeps the type.</summary>
/// <remarks>
/// Every chainer of <see cref="IApplicationResourceDefinition"/> is redeclared here, because an interface instance
/// method always wins over an extension member, so a generic receiver cannot keep the type for core members.
/// A test in the area's tests fails when the core interface gains a chainer this interface does not redeclare.
/// Extension chainers from other packages (<c>WithReplicas</c>) keep the type with generic receivers (slice 3).
/// </remarks>
public interface ILoadBalancerResourceDefinition : IApplicationResourceDefinition, ILoadBalancerResource
{
    /// <inheritdoc cref="IApplicationResourceDefinition.DependsOn(IApplicationResourceDefinition, Permission[])"/>
    new ILoadBalancerResourceDefinition DependsOn(IApplicationResourceDefinition resource, params Permission[] permissions);

    /// <inheritdoc cref="IApplicationResourceDefinition.DependsOn(IApplicationResourceReference, Permission[])"/>
    new ILoadBalancerResourceDefinition DependsOn(IApplicationResourceReference resource, params Permission[] permissions);   // [Phase 4]

    /// <inheritdoc cref="IApplicationResourceDefinition.WithSetting(SettingName, string)"/>
    new ILoadBalancerResourceDefinition WithSetting(SettingName name, string value);

    /// <inheritdoc cref="IApplicationResourceDefinition.WithSetting(SettingName, ApplicationResourceOutput)"/>
    new ILoadBalancerResourceDefinition WithSetting(SettingName name, ApplicationResourceOutput output);

    /// <inheritdoc cref="IApplicationResourceDefinition.WithExtension(PlatformName, ExtensionName, JsonElement)"/>
    new ILoadBalancerResourceDefinition WithExtension(PlatformName platform, ExtensionName name, JsonElement value);

    /// <inheritdoc cref="IApplicationResourceDefinition.Attach(IApplicationResourceReference, AttachmentPointName, AttachmentKind, AttachmentKey, JsonElement, bool, ApplicationAttachmentBinding[])"/>
    new ILoadBalancerResourceDefinition Attach(IApplicationResourceReference target, AttachmentPointName point, AttachmentKind kind,
        AttachmentKey key, JsonElement value, bool isOptional, params ApplicationAttachmentBinding[] bindings);

    /// <inheritdoc cref="IApplicationResourceDefinition.Attach(IApplicationResourceReference, AttachmentPointName, AttachmentKind, AttachmentKey, JsonElement, ApplicationAttachmentBinding[])"/>
    new ILoadBalancerResourceDefinition Attach(IApplicationResourceReference target, AttachmentPointName point, AttachmentKind kind,
        AttachmentKey key, JsonElement value, params ApplicationAttachmentBinding[] bindings)
        => Attach(target, point, kind, key, value, false, bindings);

    /// <inheritdoc cref="IApplicationResourceDefinition.AdmitAttachments(AttachmentPointName, ApplicationAttachmentAdmission)"/>
    new ILoadBalancerResourceDefinition AdmitAttachments(AttachmentPointName point, ApplicationAttachmentAdmission admission);
}

/// <summary>A LoadBalancer resource of the parent gateway, which this gateway's resources attach to.   [Phase 4]</summary>
public interface ILoadBalancerResourceReference : ILoadBalancerResource
{
}
```

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition/src/Extensions/LoadBalancerApplicationModelExtensions.cs`

```csharp
using System;

using Assimalign.Cohesion.ApplicationModel;
using Assimalign.Cohesion.LoadBalancer.ApplicationModel.Internal;

namespace Assimalign.Cohesion.LoadBalancer.ApplicationModel;

/// <summary>
/// Declares LoadBalancer resources and the path rules other resources attach to them.
/// </summary>
public static class LoadBalancerApplicationModelExtensions
{
    extension(IApplicationModelBuilder builder)
    {
        /// <summary>
        /// Declares a LoadBalancer resource the gateway runs.
        /// </summary>
        /// <remarks>
        /// The manifest entry is exactly the one <c>AddResource("LoadBalancer", name)</c> declares, so switching
        /// between the two never changes the resource's revision.
        /// </remarks>
        /// <param name="name">The resource's name, such as <c>edge</c>.</param>
        /// <returns>The typed definition.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="builder"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="default"/>.</exception>
        /// <exception cref="InvalidOperationException">The set already declares the resource, or the model is built.</exception>
        public ILoadBalancerResourceDefinition AddLoadBalancer(ResourceName name)
        {
            ArgumentNullException.ThrowIfNull(builder);

            return new LoadBalancerResourceDefinition(builder.AddResource(LoadBalancerContract.Provider, name));
        }
    }

    extension(IApplicationModelParent parent)
    {
        /// <summary>Refers to a LoadBalancer resource of the parent gateway.   [Phase 4]</summary>
        /// <param name="name">The resource's name.</param>
        /// <returns>The typed reference.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="parent"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="default"/>.</exception>
        public ILoadBalancerResourceReference LoadBalancer(ResourceName name)
        {
            ArgumentNullException.ThrowIfNull(parent);

            return new LoadBalancerResourceReference(parent.Resource(LoadBalancerContract.Provider, name));
        }
    }

    extension(ILoadBalancerResourceDefinition loadBalancer)
    {
        /// <summary>Admits path rules from owners outside this gateway.</summary>
        /// <param name="admission">Who may attach, such as <c>ApplicationAttachmentAdmission.Children</c>.</param>
        /// <returns>The definition.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="loadBalancer"/> or <paramref name="admission"/> is <see langword="null"/>.</exception>
        public ILoadBalancerResourceDefinition AdmitRoutes(ApplicationAttachmentAdmission admission)
        {
            ArgumentNullException.ThrowIfNull(loadBalancer);

            loadBalancer.AdmitAttachments(LoadBalancerContract.RoutesPoint, admission);
            return loadBalancer;
        }
    }

    extension(IApplicationAttachments<ILoadBalancerResource> routes)
    {
        /// <summary>
        /// Attaches a path rule the owner holds on the LoadBalancer.
        /// </summary>
        /// <remarks>
        /// <c>/orders/*</c> matches the prefix <c>/orders</c>; a path without <c>/*</c> matches exactly. The rule's
        /// key is <c>{host or *}|{prefix or exact}|{normalized path}</c>, so another owner's rule with the same host,
        /// match, and path conflicts, while an overlapping one (<c>/orders/v2/*</c>) does not: the LoadBalancer
        /// applies its own precedence. The backend defaults to the owner's endpoint, filled in by the gateway.
        /// </remarks>
        /// <param name="path">The path pattern.</param>
        /// <param name="configure">Sets the host, prefix stripping, backend, and optionality.</param>
        /// <returns>The attachments, for the next rule.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="routes"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentException"><paramref name="path"/> is <see langword="default"/>, or the model refuses the rule.</exception>
        public IApplicationAttachments<ILoadBalancerResource> AddPathRule(PathRulePattern path, Action<LoadBalancerPathRuleBuilder>? configure = null)
        {
            ArgumentNullException.ThrowIfNull(routes);

            if (path.Value is null)
            {
                throw new ArgumentException(ErrorMessages.PathRulePatternMissing, nameof(path));
            }

            var rule = new LoadBalancerPathRuleBuilder(path, routes.Owner);
            configure?.Invoke(rule);
            return rule.AddTo(routes);
        }
    }
}
```

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition/src/LoadBalancerPathRuleBuilder.cs`

```csharp
using System;
using System.Globalization;
using System.Text.Json;

using Assimalign.Cohesion.ApplicationModel;
using Assimalign.Cohesion.LoadBalancer.ApplicationModel.Internal;

namespace Assimalign.Cohesion.LoadBalancer.ApplicationModel;

/// <summary>
/// Configures one path rule inside <c>AddPathRule</c>'s callback.
/// </summary>
public sealed class LoadBalancerPathRuleBuilder
{
    private readonly PathRulePattern _path;
    private readonly IApplicationResourceDefinition _owner;
    private PathRuleHost? _host;
    private ApplicationResourceOutput? _backendOutput;
    private Uri? _backendAddress;
    private bool _stripPrefix;
    private bool _isOptional;

    internal LoadBalancerPathRuleBuilder(PathRulePattern path, IApplicationResourceDefinition owner)
    {
        _path = path;
        _owner = owner;
    }

    /// <summary>Limits the rule to one host; one host per rule, so a second host is a second rule.</summary>
    /// <param name="host">The host, such as <c>shop.example.com</c>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="host"/> is <see langword="default"/>.</exception>
    public LoadBalancerPathRuleBuilder Host(PathRuleHost host)
    {
        if (host.Value is null)
        {
            throw new ArgumentException(ErrorMessages.PathRuleHostMissing, nameof(host));
        }

        _host = host;
        return this;
    }

    /// <summary>Removes the matched prefix before forwarding, so <c>/orders/42</c> reaches the backend as <c>/42</c>.</summary>
    /// <param name="strip">Whether to strip it.</param>
    /// <returns>This builder.</returns>
    public LoadBalancerPathRuleBuilder StripPrefix(bool strip = true)
    {
        _stripPrefix = strip;
        return this;
    }

    /// <summary>Forwards to another output than the owner's endpoint; the gateway fills it in.</summary>
    /// <param name="output">The output.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="output"/> is <see langword="null"/>.</exception>
    public LoadBalancerPathRuleBuilder Backend(ApplicationResourceOutput output)
    {
        ArgumentNullException.ThrowIfNull(output);

        _backendOutput = output;
        _backendAddress = null;
        return this;
    }

    /// <summary>Forwards to a literal address; a LoadBalancer that requires bound backends (the default) refuses it.</summary>
    /// <param name="address">An absolute <c>http</c> or <c>https</c> address.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="address"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="address"/> is not an absolute http or https address.</exception>
    public LoadBalancerPathRuleBuilder Backend(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);

        if (!address.IsAbsoluteUri || address.Scheme is not ("http" or "https"))
        {
            throw new ArgumentException(string.Format(CultureInfo.CurrentCulture, ErrorMessages.PathRuleBackendInvalid, address), nameof(address));
        }

        _backendAddress = address;
        _backendOutput = null;
        return this;
    }

    /// <summary>Leaves this rule out of <c>EnsureAttachmentsApplied</c>; its status is still reported.</summary>
    /// <returns>This builder.</returns>
    public LoadBalancerPathRuleBuilder Optional()
    {
        _isOptional = true;
        return this;
    }

    internal IApplicationAttachments<ILoadBalancerResource> AddTo(IApplicationAttachments<ILoadBalancerResource> routes)
    {
        LoadBalancerRouteContent content = LoadBalancerRouteContent.Create(_host?.Value, _path.Value, _backendAddress?.AbsoluteUri, _stripPrefix);
        AttachmentKey key = LoadBalancerRouteKey.Normalize(content);
        JsonElement value = JsonSerializer.SerializeToElement(content, LoadBalancerDefinitionJsonContext.Default.LoadBalancerRouteContent);

        // A literal backend binds nothing; otherwise the gateway writes the output's value at /backend.
        ApplicationAttachmentBinding[] bindings = _backendAddress is not null
            ? []
            : [new ApplicationAttachmentBinding(LoadBalancerContract.BackendPointer, _backendOutput ?? _owner.Endpoint)];

        return routes.Attach(LoadBalancerContract.RoutesPoint, LoadBalancerContract.RouteKind, key, value, _isOptional, bindings);
    }
}
```

`PathRulePattern` (`ValueObjects/PathRulePattern.cs`): starts with `/`, RFC 3986 path characters without `%`,
no empty, `.` or `..` segment, an optional trailing `/*` for a prefix, at most 1024 characters. `PathRuleHost`
(`ValueObjects/PathRuleHost.cs`): an RFC 1123 host name, normalized to lowercase in the key. Both call the shared
contract's grammar, so the instance applies the same rule to what it receives.

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition/src/Internal/LoadBalancerResourceDefinition.cs`

```csharp
using System.Collections.Generic;
using System.Text.Json;

using Assimalign.Cohesion.ApplicationModel;

namespace Assimalign.Cohesion.LoadBalancer.ApplicationModel.Internal;

// A typed view over the generic definition: it holds no state of its own, so the manifest is the generic one. It
// relies on DependsOn and Attach locating a target by its set and name, not by its concrete type.
internal sealed class LoadBalancerResourceDefinition : ILoadBalancerResourceDefinition
{
    private readonly IApplicationResourceDefinition _inner;

    public LoadBalancerResourceDefinition(IApplicationResourceDefinition inner)
    {
        _inner = inner;
    }

    public ProviderName Provider => _inner.Provider;

    public ResourceName Name => _inner.Name;

    public IApplicationSet Set => _inner.Set;

    public IReadOnlyList<ApplicationResourceDependency> Dependencies => _inner.Dependencies;

    public IReadOnlyList<ApplicationResourceAttachment> Attachments => _inner.Attachments;

    public ApplicationResourceOutput Output(OutputName name) => _inner.Output(name);

    public ILoadBalancerResourceDefinition DependsOn(IApplicationResourceDefinition resource, params Permission[] permissions)
    {
        _inner.DependsOn(resource, permissions);
        return this;
    }

    IApplicationResourceDefinition IApplicationResourceDefinition.DependsOn(IApplicationResourceDefinition resource, params Permission[] permissions)
        => DependsOn(resource, permissions);

    // ... Settings and Extensions forward. Every other chainer (the phase 4 DependsOn, WithSetting twice,
    // WithExtension, Attach, AdmitAttachments) has the same pair: a public member typed ILoadBalancerResourceDefinition
    // and an explicit IApplicationResourceDefinition member that forwards to it, so the type survives any chain.
}
```

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition/shared/Contract/LoadBalancerContract.cs`
and `LoadBalancerRouteContent.cs` (compiled into both packages; `LoadBalancerRouteKey.cs` beside them)

```csharp
// Shared source: compiled into LoadBalancer.ApplicationModel.Definition and LoadBalancer.Hosting.ApplicationModel.
// Deviates from the repo RootNamespace rule per design decision: linked shared source keeps its owning namespace.
using Assimalign.Cohesion.ApplicationModel;

namespace Assimalign.Cohesion.LoadBalancer.ApplicationModel.Internal;

// The LoadBalancer's attachment contract: the names both sides must agree on. Stateless statics only.
internal static class LoadBalancerContract
{
    public const string BackendPointer = "/backend";

    public const string PrefixMatch = "prefix";

    public const string ExactMatch = "exact";

    public static ProviderName Provider => "LoadBalancer";

    public static AttachmentPointName RoutesPoint => "routes";

    public static AttachmentKind RouteKind => "loadbalancer.route/v1";
}

// One path rule as it travels: the typed package writes it, the LoadBalancer reads it. Each assembly serializes it
// through its own JSON context, because a generated context's static Default instance fails the shared-source
// safety test. Both contexts set RespectRequiredConstructorParameters and RespectNullableAnnotations
// ([JsonSourceGenerationOptions]), so an entry without match or path is unreadable rather than null (rule 12); the
// instance-side generic refuses a contract without them.
internal sealed record LoadBalancerRouteContent(string? Host, string Match, string Path, string? Backend, bool StripPrefix)
{
    public static LoadBalancerRouteContent Create(string? host, string pattern, string? backend, bool stripPrefix)
    {
        bool prefix = pattern.EndsWith("/*", System.StringComparison.Ordinal);
        string path = LoadBalancerRouteKey.NormalizePath(prefix ? pattern[..^2] : pattern);
        return new LoadBalancerRouteContent(host?.ToLowerInvariant(), prefix ? LoadBalancerContract.PrefixMatch : LoadBalancerContract.ExactMatch, path, backend, stripPrefix);
    }
}
```

#### `Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel` (the instance side)

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel/src/Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel.csproj` (added item)

```xml
<ItemGroup>
	<!-- Source only: the Definition assembly is never referenced or loaded here (COHRES005, Hosting D16). -->
	<CohesionSharedSource Include="Assimalign.Cohesion.LoadBalancer.ApplicationModel.Definition" Module="Contract" />
</ItemGroup>
```

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel/src/LoadBalancerResourceOptions.cs` (added member)

```csharp
/// <summary>
/// Accepts path rules other resources attach to this LoadBalancer, under the application's own limits.
/// </summary>
/// <remarks>
/// The resource then declares the <c>routes</c> attachment point. Every rule its gateway delivers is checked here:
/// its path must be under an allowed prefix, an owner may hold at most <see cref="LoadBalancerPathRuleAcceptance.MaxRulesPerOwner"/>
/// rules, its backend must be an output the gateway filled in unless the application allows literals, and a rule
/// the application's own routes already hold is answered as owned by the target. Accepted rules replace the
/// route table's attached routes in one swap; the application's own routes are never touched.
/// </remarks>
/// <param name="configure">Sets the limits.</param>
/// <returns>These options.</returns>
/// <exception cref="ArgumentException">An allowed prefix is not a valid path, or the per-owner limit is not positive.</exception>
/// <exception cref="InvalidOperationException">Path rules are already accepted.</exception>
// private LoadBalancerPathRuleAcceptance? _acceptance;   (new field)
public LoadBalancerResourceOptions AcceptPathRules(Action<LoadBalancerPathRuleAcceptance>? configure = null)
{
    if (_acceptance is not null)
    {
        throw new InvalidOperationException(ErrorMessages.PathRulesAlreadyAccepted);
    }

    var acceptance = new LoadBalancerPathRuleAcceptance();
    configure?.Invoke(acceptance);
    LoadBalancerPathRuleAcceptance accepted = acceptance.Freeze();     // validates and copies
    _acceptance = accepted;

    AddAttachmentPoint(provider => LoadBalancerRoutesAttachmentPoint.Create(
        accepted,
        provider.GetRequiredService<ILoadBalancerApplicationContext>().Routes));
    return this;
}
```

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel/src/LoadBalancerPathRuleAcceptance.cs`

```csharp
using System.Collections.Generic;

namespace Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel;

/// <summary>The limits a LoadBalancer puts on the path rules other resources attach to it.</summary>
public sealed class LoadBalancerPathRuleAcceptance
{
    internal LoadBalancerPathRuleAcceptance()
    {
    }

    /// <summary>Gets the path prefixes a rule must fall under, such as <c>/orders</c>; empty refuses every rule.</summary>
    public IList<string> AllowedPrefixes { get; } = [];

    /// <summary>Gets or sets how many rules one owner may hold; the newest admitted beyond it are refused. 64 by default.</summary>
    public int MaxRulesPerOwner { get; set; } = 64;

    /// <summary>Gets or sets whether a backend must be an output the gateway filled in, never a literal address. True by default.</summary>
    public bool RequireBoundBackends { get; set; } = true;

    // ... internal Freeze(): validates each prefix with the shared contract's grammar and copies the values
}
```

`resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel/src/Internal/LoadBalancerRoutesAttachmentPoint.cs`

```csharp
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Assimalign.Cohesion.ApplicationModel;
using Assimalign.Cohesion.ApplicationModel.Hosting;
using Assimalign.Cohesion.LoadBalancer.ApplicationModel.Internal;

namespace Assimalign.Cohesion.LoadBalancer.Hosting.ApplicationModel.Internal;

// The routes point: checks each delivered rule against the application's limits, then swaps the route table's
// attached routes. The table reads lock-free, so a request sees the old set or the new one, never a mix.
internal static class LoadBalancerRoutesAttachmentPoint
{
    public static ApplicationInstanceAttachmentPoint<LoadBalancerRouteContent> Create(LoadBalancerPathRuleAcceptance acceptance, ILoadBalancerRouteTable routes)
    {
        string[] prefixes = [.. acceptance.AllowedPrefixes];
        int maximum = acceptance.MaxRulesPerOwner;
        bool requireBound = acceptance.RequireBoundBackends;

        return ApplicationInstanceAttachmentPoint<LoadBalancerRouteContent>.Create(
            LoadBalancerContract.RoutesPoint,
            LoadBalancerContract.RouteKind,
            LoadBalancerResourceJsonContext.Default.LoadBalancerRouteContent,
            (entries, checks) => Validate(entries, checks, prefixes, maximum, requireBound, routes),
            (accepted, cancellationToken) =>
            {
                routes.ReplaceAttached([.. accepted.Select(ToRoute)]);
                return ValueTask.CompletedTask;
            });
    }

    private static void Validate(
        IReadOnlyList<ApplicationInstanceAttachment<LoadBalancerRouteContent>> entries,
        Span<ApplicationInstanceAttachmentCheck> checks,
        string[] prefixes,
        int maximum,
        bool requireBound,
        ILoadBalancerRouteTable routes)
    {
        var held = new Dictionary<ApplicationAttachmentOwner, int>();
        for (int index = 0; index < entries.Count; index++)
        {
            ApplicationInstanceAttachment<LoadBalancerRouteContent> entry = entries[index];
            LoadBalancerRouteContent rule = entry.Value;

            // The key is the unit of ownership: an owner may not hold one key and route another path.
            if (!LoadBalancerRouteKey.Matches(entry.Key, rule))
            {
                checks[index] = ApplicationInstanceAttachmentCheck.Reject(Resources.PathRuleKeyMismatch);
            }
            else if (!LoadBalancerRouteKey.IsUnder(rule.Path, prefixes))
            {
                checks[index] = ApplicationInstanceAttachmentCheck.Reject(Format(Resources.PathRulePrefixNotAllowed, rule.Path));
            }
            else if (requireBound && !entry.Bound.Contains(LoadBalancerContract.BackendPointer))
            {
                checks[index] = ApplicationInstanceAttachmentCheck.Reject(Resources.PathRuleBackendNotBound);
            }
            else if (!Uri.TryCreate(rule.Backend, UriKind.Absolute, out _))
            {
                checks[index] = ApplicationInstanceAttachmentCheck.Reject(Resources.PathRuleBackendInvalid);
            }
            else if (routes.Code.Any(route => LoadBalancerRouteKey.SameRule(route.Host, route.Path.Kind == LoadBalancerPathMatchKind.Prefix, route.Path.Path, rule)))
            {
                checks[index] = ApplicationInstanceAttachmentCheck.OwnedByTarget(Format(Resources.PathRuleOwnedByTarget, rule.Path));
            }
            else
            {
                // Entries arrive oldest admitted first, so the cap refuses an owner's newest rules.
                int count = held.GetValueOrDefault(entry.Owner) + 1;
                held[entry.Owner] = count;
                if (count > maximum)
                {
                    checks[index] = ApplicationInstanceAttachmentCheck.Reject(Format(Resources.PathRuleOwnerLimit, maximum));
                }
            }
        }
    }

    private static LoadBalancerRoute ToRoute(ApplicationInstanceAttachment<LoadBalancerRouteContent> entry)
    {
        LoadBalancerRouteContent rule = entry.Value;
        LoadBalancerPathMatch path = rule.Match == LoadBalancerContract.PrefixMatch
            ? LoadBalancerPathMatch.Prefix(rule.Path)
            : LoadBalancerPathMatch.Exact(rule.Path);
        return new LoadBalancerRoute(rule.Host, path, new Uri(rule.Backend!, UriKind.Absolute), rule.StripPrefix);
    }

    private static string Format(string format, params object?[] arguments)
        => string.Format(CultureInfo.CurrentCulture, format, arguments);
}
```

The integration's other two changes: `LoadBalancerResource` takes `options.CreateAttachmentPoints(provider)` and
returns them from `AttachmentPoints`, and `LoadBalancerResource.Provider` reads `LoadBalancerContract.Provider`, so
both sides share one spelling.

#### LoadBalancer root: the area-program minimum (`Assimalign.Cohesion.LoadBalancer`)

Outside this design, but the literal demo needs it. Signatures only:

```csharp
// resources/LoadBalancer/Assimalign.Cohesion.LoadBalancer/src/LoadBalancerRoute.cs
/// <summary>One route: requests whose host and path match are forwarded to the backend.</summary>
public sealed record LoadBalancerRoute(string? Host, LoadBalancerPathMatch Path, Uri Backend, bool StripPrefix);

// src/LoadBalancerPathMatch.cs, src/LoadBalancerPathMatchKind.cs
public readonly record struct LoadBalancerPathMatch(LoadBalancerPathMatchKind Kind, string Path)
{
    public static LoadBalancerPathMatch Prefix(string path);
    public static LoadBalancerPathMatch Exact(string path);
}

// src/Abstractions/ILoadBalancerRouteTable.cs
/// <summary>
/// The routes the LoadBalancer forwards by: the application's own, then the attached ones. Precedence is exact
/// over longest prefix and a named host over any host; on an exact tie the application's own route wins.
/// </summary>
public interface ILoadBalancerRouteTable
{
    IReadOnlyList<LoadBalancerRoute> Code { get; }
    IReadOnlyList<LoadBalancerRoute> Attached { get; }
    LoadBalancerRoute? Match(string host, string path);        // lock-free: reads the current snapshot
    void ReplaceAttached(IReadOnlyList<LoadBalancerRoute> routes);   // one atomic swap
}

// ILoadBalancerApplicationBuilder + ILoadBalancerApplicationBuilder AddRoute(LoadBalancerRoute route);
// ILoadBalancerApplicationContext + ILoadBalancerRouteTable Routes { get; }
// LoadBalancer.Hosting registers ProxyDataPlaneService, which matches each request against Routes.
// Unlike Web.Routing's table, which is closed at build (#1051), this one changes while the application runs.
```

### 4g. Manifest and wire shapes

```jsonc
// ApplicationModelManifest (in memory today; phase 4's JoinAsync carries it)
{
  "name": "shop", "parent": null, "resources": [ /* edge, orders-api, catalog-api, unchanged */ ],
  "attachments": [{
    "provider": "Web", "name": "orders-api",
    "targetGateway": "shop", "targetProvider": "LoadBalancer", "targetName": "edge",
    "point": "routes", "kind": "loadbalancer.route/v1", "key": "*|prefix|/orders",
    "value": { "host": null, "match": "prefix", "path": "/orders", "backend": null, "stripPrefix": true },
    "bindings": [{ "pointer": "/backend",
                   "output": { "gateway": "shop", "provider": "Web", "name": "orders-api", "output": "endpoint" } }],
    "isOptional": false
  }],
  "admissions": []
}

// edge's instance manifest: one new key, omitted when null
{ "provider": "LoadBalancer", "name": "edge", "key": "01JC…", "deployment": "6f1d…", "controlPlaneEndpoint": "…",
  "actions": [], "attachmentPoints": [{ "name": "routes", "kind": "loadbalancer.route/v1" }] }

// the publication answer to a new edge instance
{ "snapshots": [], "lease": "00:00:30",
  "attachments": [{ "point": "routes", "kind": "loadbalancer.route/v1",
    "generation": { "ledger": "9b1e…", "epoch": 7, "sequence": 3 },
    "entries": [{ "id": "3f2c…", "owner": { "gateway": "shop", "provider": "Web", "name": "orders-api" },
                  "key": "*|prefix|/orders",
                  "value": { "host": null, "match": "prefix", "path": "/orders", "backend": "http://127.0.0.1:52144", "stripPrefix": true },
                  "bound": ["/backend"] }] }] }

// edge's acknowledgement: the answer to a live delivery, or one entry of ReportAttachmentsAsync's results
{ "point": "routes", "applied": { "ledger": "9b1e…", "epoch": 7, "sequence": 3 },
  "verdicts": [{ "id": "3f2c…", "reason": "Accepted", "message": null }] }

// the gateway record: "attachments" (ApplicationGatewayAttachmentRecord rows), "attachmentSequence": 42, and
// "attachmentLedger": "9b1e…", all omitted when empty, so a record without attachments keeps today's bytes (G41).
```

Attachment values are JSON on every platform. That is a deliberate exception to D12's content-serializer choice:
they are model data, like platform extensions (D19), and the gateway rewrites them to fill bindings.

## 5. Lifecycle

| Event | Behaviour |
| --- | --- |
| First deploy, owner and target both new | The leaf step waits for both steps and for the bound output. The target's first instances publish before it, so the first delivery is live; an instance that publishes later gets the set in its answer and reports it. A live delivery can meet an instance whose control plane is not open yet (G38, Hosting open question 7): the heal drops it, it publishes again, takes the set from its answer, and reports it, and the step waits for that report. With no instance heard from, the status is `Pending`, never Accepted. |
| Target deployed by an earlier run (your case) | Holds only on a platform whose workloads outlive the gateway (Kubernetes GK8; in process only over caller-owned infrastructure kept across runs, I7/I14) with a store that survives between runs (G11). Then edge's unchanged line plans `None`, edge keeps its instances and state, and the new leaf step delivers live to them. Otherwise edge plans `Create` (I8) with no action state and an empty ledger. An image without `AcceptPathRules` answers `PointUnavailable`; one redeploy with the new image fixes it for good. |
| Target not yet deployed in this gateway | The leaf step waits on the target's step. If that step misses its window, the leaf step is skipped (G20), and the run reports both. |
| Target in the parent, not yet ready (phase 4) | The parent answers `Pending`; the child's group step retries within its startup window, then ends with the entry `Pending`, which `EnsureAttachmentsApplied` reports. |
| Value update (path, strip flag, backend) | Same key: updated in place in one generation; the entry keeps its admitted order, so it keeps its key against later owners. |
| Key change (`/orders/*` to `/api/orders/*`) | Inside the group step, in one generation: the new key is added and the old one removed. No moment with neither or both. |
| Owner's new revision (new image, changed settings) | The attachment is not in the owner's manifest: nothing to do. If the owner's endpoint output changes, the bound value changes and a new generation is delivered. |
| Target's new revision (G12) | Action state is cleared; the ledger is not. New instances get the sets in their publication answer, before they serve, and report them. The group step runs even though its group is unchanged and waits for those reports, so a new version that refuses an entry (narrower `AllowedPrefixes`) shows `Rejected`, not the old instances' Accepted. |
| Target redeployed, scaled out, or restarted after a crash | A new instance publishes, gets every declared point's set atomically with `Register`, and reports it. After startup a refusal updates the status and raises event 17; it fails nothing. Running instances keep their tables. |
| Target version drops the point or changes its kind | Instances that drop it leave the delivery set; once none declares it, entries are held and reported `PointUnavailable`, then delivered again when a declaring version publishes. |
| A target point throws, or an entry is malformed | The entry is unreadable (strict reads) or the control plane answers every entry of the set `Rejected`; the previous set stays in effect and the instance starts. Another team's entry can never crash-loop the target. |
| Group removed from the model, or owner retired | Withdrawn after startup succeeds, before the owner's teardown: the new set is delivered to and confirmed by every instance that declares the point, a rolling update's old-deployment instances included (event 18). A run fails only for a resource step, never for a refusal, and a failed run withdraws nothing. |
| Target retired | Its rows are dropped. The owner's next run, or `AttachAsync`, gets `TargetNotFound`. |
| Two owners, same key, one model | `Build()` throws `ArgumentException` naming both owners. |
| Two owners, same key, across runs or gateways | The oldest admitted holds the key; the other is `Conflicted` with `ConflictsWith` set, and is promoted in the generation the holder withdraws (event 19). Across runs this needs a store that survives (rule 13); a lost record re-admits in model order. |
| Same-model handover (orders-api drops `/orders`, inventory-api adds it) | One generation at inventory-api's step: the holder's current model no longer declares the key. |
| Overlapping keys (`/orders` and `/orders/v2`, or any host and a named host) | Not a conflict; the target applies its own precedence. |
| Rule collides with edge's own code route | Edge answers `OwnedByTarget`. |
| Gateway restart, record kept | The ledger reloads behind the G35 epoch fence; the new epoch makes every new generation win. Unchanged model and outputs leave the ledger alone, the group steps still collect every instance's report, and running instances keep their tables while the gateway is down. |
| Gateway restart, record lost (in-memory default store, a recreated or ephemeral file) | A new ledger incarnation starts from the model. Every surviving instance takes its first set because the ledger id differs, so none keeps a rule whose owner withdrew it, and statuses come from their fresh reports. Admission order restarts, so a conflict between gateways can change holder. Action state is gone too (G11). |
| Crash between save and delivery | The next run's re-delivery at the end of the target's step brings every instance whose report is older to the saved generation. |
| Child joins (phase 4) | The join carries the child's manifest; the parent checks every attachment aimed at it (target declared, admission, structure) and answers statuses in the membership. A refused entry fails neither gateway: the child deploys, and its `EnsureAttachmentsApplied` reports the refusal. Values follow through `AttachAsync` once the child's owner is ready. |
| Child leaves on purpose (phase 4) | Its last `ReconcileAttachmentsAsync` with an empty set withdraws its rows. |
| Child's join lease lapses (phase 4) | Its rows are marked orphaned and stay applied (event 20) until `OrphanedAttachmentRetention` (default never), an operator's `DetachAsync(owner)`, or the child rejoining without them. |
| Operator `DetachAsync(id)` | The row leaves, the target receives the new set, a conflicted owner is promoted. The owner's next run attaches it again unless its model changed. |

## 6. Package and rule compliance

The diagram shows the references the new package and its two consumers take. The gateway program references
`ApplicationModel.Gateway` implicitly through Sdk.Gateway, and the typed package and a platform's gateway half
explicitly. An arrow means "references"; the labeled shared-source arrow compiles source only, and the dotted
edge is the reference COHRES003 and COHRES005 reject.

```mermaid
flowchart LR
    Program["Customer gateway program on Sdk.Gateway"] --> Typed["LoadBalancer.ApplicationModel.Definition — typed verbs, NuGet only"]
    Program --> GatewayPkg["ApplicationModel.Gateway"]
    Program --> Platform["A platform's gateway half, such as Gateway.Kubernetes or Gateway.InProcess"]
    Platform --> GatewayPkg
    Typed --> Definition["ApplicationModel.Definition"]
    GatewayPkg --> Definition
    GatewayPkg --> Protocol["ApplicationModel.Protocol"]
    Definition --> Identity["Assimalign.Cohesion.ApplicationModel — identity"]
    Protocol --> Identity
    Integration["LoadBalancer.Hosting.ApplicationModel"] --> HostingPkg["ApplicationModel.Hosting"]
    Integration --> LbHosting["LoadBalancer.Hosting — runtime module"]
    HostingPkg --> Protocol
    Integration -->|"shared source only: shared/Contract"| Typed
    Typed -.->|"COHRES003, COHRES005 ✗"| GatewayPkg
```

| Rule | How the design complies |
| --- | --- |
| **COHRES001** (no library references its area's hosting module, or roots/features its hosting family) | The typed package references no `LoadBalancer.Hosting*`. `LoadBalancer.Hosting.ApplicationModel` keeps its one sanctioned reference and gains only a shared-source link. |
| **COHRES002** (what the hosting module may reference) | `LoadBalancer.Hosting` gains no reference; the route table lives in the root it already references. |
| **COHRES003** (no `resources/**` project resolves `ApplicationModel.Gateway*`) | The typed verbs extend `IApplicationModelBuilder`, `IApplicationModelParent` and `IApplicationResourceDefinition` from Definition, which `ApplicationGatewayBuilder` implements (G27). The closure is Definition, the identity root, and Core. |
| **COHRES004** (roots and features reference no `Assimalign.Cohesion.Hosting*`) | The typed package's closure has none. The LoadBalancer root stays DI-free and Hosting-free; its route table is plain types. |
| **COHRES005** (new, `build/Targets/Build.Rules.targets`) | A project named `Assimalign.Cohesion.<Area>.ApplicationModel.Definition` under `resources/<Area>/` may reference, by project graph or resolved assembly, only `ApplicationModel.Definition` and its closure; is never a `CohesionFramework*Assembly` member; and is referenced by no shipped `resources/**` project (instance runtimes take its contract as shared source). Harnesses are excluded by path, as for COHRES001–004. It keeps the package from regrowing into the deleted `<Area>.ApplicationModel` packages. |
| **COHLIB001** (libraries and SDKs never reference `resources/**`) | `libraries/ApplicationModel/**` knows no area: attachments are generic (point name, kind, key, JSON). Sdk.Gateway does not reference the typed package; the customer does. |
| **Owner decision Q5** ("an area package returns only when the area has something of its own to declare") | The LoadBalancer has something of its own: its provider name (published here for the first time), its point name and kind, its entry shape, its key normalization, and the typed verbs. It ships no planner, provider, or control plane: none of what the 18 deleted packages carried. Web, and every area that only owns attachments, has nothing to declare and ships nothing. |
| **D23** (Definition references the identity root only) | Unchanged; `GatewayName` moves down to the root so Protocol can use it. Definition gains no JSON context. |
| **Hosting D16** (the instance side never loads the logical model) | The instance runtime reads the contract as compiled-in source; the Definition assembly is never loaded in a resource process. |
| **Shared-source safety test** | `shared/Contract` holds constants, a positional record, and static grammar functions. The JSON context is not shared: each assembly declares its own, because a generated context's static `Default` is a singleton. |
| **Framework membership** | The typed package is in no shared framework (gateways take none), like `SecretStore.Client`. The runtime producer's `Directory.Build.props` records the choice. |
| **AOT** | Values cross as `JsonElement`; typed reads and writes go through source-generated `JsonTypeInfo<T>`; binding substitution is a `Utf8JsonReader`/`Utf8JsonWriter` rewrite; no reflection, no generic virtual methods (the `AttachTo` builder forwards to a non-generic `Attach`). |
| **Wire compatibility (P1, G41)** | Every new wire property is nullable and omitted when null; `ApplicationGatewayCompatibilityTests` stays green unmodified, plus a new baseline record with attachments. `AttachmentGeneration` carries its ledger id from the first release, because Protocol records become wire contract. The reporter is a new capability interface, so existing platform clients compile unchanged and only a resource that declares a point requires it. |
| **Naming (C4)** | Protocol types take no side word; gateway-owned types say `Gateway`; instance-side types say `Instance` (`ApplicationInstanceAttachmentPoint`, `ApplicationInstanceAttachment<T>`). |

**Rule text that changes in the same commit as the code** (owner sign-off required):

- `.claude/rules/resource-areas.md`: "ships no definition package and nothing gateway-side" becomes "an optional
  `<Area>.ApplicationModel.Definition` when the area exposes an attachment point (Definition closure only,
  NuGet-only, COHRES005)", listed under "What every area is expected to provide".
- `.claude/rules/build-system.md`, "What Sdk.Gateway references": "no area package" becomes "no area runtime
  package; an area's `<Area>.ApplicationModel.Definition` is an explicit reference, like a platform's gateway half".
- Design records: Definition D4 rewritten, new D24 (attachments), D21 amended (phase 4), open questions 5, 10, 12
  settled; Protocol P5 (sets, generations with a ledger id, the reporter); Hosting D22 (apply before serving,
  report, the control plane's failure guard, strict reads); Gateway G44 (ledger and its lock, delivery set,
  acknowledgements, conflicts, `EnsureAttachmentsApplied`), G12, G26 and open question 10 amended, and G11's
  "`JsonFileApplicationGatewayStore` is the local default" corrected (`Build()` defaults to the in-memory
  store); the area `docs/libraries/ApplicationModel/DESIGN.md`; LoadBalancer.Hosting.ApplicationModel A1; the
  LoadBalancer README's project map.
- `cohesion-examples`: no change. Every claim in the BookStore zone examples targets a sibling zone under the
  tenant (networking's Rezolvr and NatGateway, identity's IdentityHub), which this design cannot reach, so those
  lines stay `[proposed]` until open question 3's relay is decided.

## 7. Phasing

**Slice 0: decisions and docs.** Settle §9, write D24 and the rewritten D4. No code.

**Slice 1: the smallest useful end-to-end.** Cohesion only, in process, one gateway, against a test-only fixture
point. No area package and no rule change, so it can start the day slice 0 lands. One library per chunk:

1. Identity root: move `GatewayName`; add `AttachmentPointName`, `AttachmentKind`, `AttachmentKey`.
2. Definition: `IApplicationResourceReference`, `Attach`, `AttachTo`, `AdmitAttachments`, the records and init
   lists, the `Create` checks, the `DependsOn` fix, and an equivalence-test helper.
3. Protocol: the records (the generation with its ledger id and `Supersedes`), `IApplicationInstanceAttachmentReporter`,
   the nullable omitted-when-null properties, the context entries; round-trip tests, an old reader with new
   keys, and the old shape with no keys.
4. Hosting: the point seam and sealed generic with strict reads, control-plane apply under `_mutations` with its
   failure guard, options, apply before serving, the report and its retry on renewal, the reporter check.
5. Gateway: ledger with its own lock and incarnation id, leaf steps that never fail, the delivery set,
   acknowledgements per instance and the wait for them, register atomicity, re-delivery, withdrawal after
   startup, handover, promotion, statuses, events 16–19, `EnsureAttachmentsApplied`, `ReportAttachmentsAsync`, the
   client capability and the `Build()` refusal, the record properties; `ApplicationGatewayCompatibilityTests`
   green unmodified.
6. The in-process pair (attachment client and reporter), and end-to-end tests in Gateway.InProcess with a fixture
   point, over caller-owned infrastructure (§4a) so programs outlive a gateway. They cover: create against an
   already-running target, across two gateway runs with `JsonFileApplicationGatewayStore`; first deploy where the
   live delivery meets a control plane that is not open yet; a value update and a key change in one generation;
   a target's new revision keeping its entries; a target update with an unchanged group whose new version
   refuses an entry (a changed setting narrows what the fixture point accepts; status `Rejected`, nothing
   stops); an owner removed and withdrawn before teardown,
   including from instances of the previous deployment; a two-owner conflict, then promotion; a same-model
   handover; a store reset (a new in-memory store over the same infrastructure) where a surviving instance drops
   a withdrawn entry; a crash between save and delivery; a malformed generic entry and a throwing validator,
   each leaving the target's start intact; a refused required entry leaving every program running and
   `EnsureAttachmentsApplied` throwing; group steps for two targets at once.

[Guessing] About 3–3.5k lines of source and 3.5k of tests.

**Slice 2: the LoadBalancer.** The area program's route table and `ProxyDataPlaneService` forwarding (the long
pole, outside this design); the `AcceptPathRules` point; the typed package with `shared/Contract`; COHRES005 and
the rule text; wiring (`LoadBalancer.slnx`, `Resources.slnx`, the root slnx, the area CI matrix,
`CohesionPackaging.psm1`, docs, `docs/DEPENDENCIES.md`). Ends with the literal demo: a request to `/orders/x`
reaches orders-api.

**Slice 3: cohesion-platforms.** `WithReplicas` and `WithDockerReplicas` move to generic receivers
(`extension<TResource>(TResource resource) where TResource : IApplicationResourceDefinition`, returning
`TResource`) in the same window as slice 2, because today they return `IApplicationResourceDefinition` and
`AddLoadBalancer("edge").WithReplicas(2)` would lose its type. Then Kubernetes delivery through the pod proxy (as
`RestoreAsync` does), the reporter on the instance half's publisher channel, the Lease budget, the
identity-binding gate, and a kind end-to-end test that restarts the gateway pod over surviving edge pods; Docker
after. Pin the PR builds, then re-pin to main. Still a gap after slice 3: no store survives a gateway pod except a
JSON file on a persistent volume, until a platform-backed store lands (the Kubernetes backfill's cluster record
store, which you want backed by the Database resource). The ledger id makes a lost record safe, not durable.

**Slice 4: across gateways, in process.** Parent references (open question 10), the parent dependency, join-time
validation, `AttachAsync` and `ReconcileAttachmentsAsync`, durable child rows, statuses, retention, event 20.
Open question 11 must be settled first.

**Later, by the same rule, as each area exposes a point:** Rezolvr records, ApiManager APIs, ConfigurationStore
namespaces, IdentityHub audiences and clients without secrets. The BookStore zone examples' cases (Rezolvr DNS,
NatGateway egress, IdentityHub) need open question 3's relay as well, because each target is a sibling zone.

**Budgets** [Guessing on the numbers]: 16 KiB per value and 64 entries per group (checked in `Create`); 128 KiB
per serialized set (checked at the gateway; entries over budget, newest admitted first, get `NotAdmitted`).
[Likely] Kubernetes caps an object's annotations at 256 KiB in total, and these sets share the Lease with action
snapshots in the publication answer.

## 8. Rejected alternatives

| Alternative | Why not |
| --- | --- |
| D4's run-time action (today's design of record) | No channel, no owner, cleared by the upstream's revision, never withdrawn. |
| Claims on `DependsOn(edge, c => …)` | Injects an edge: the owner's fingerprint changes (G12 clears its state), a cycle becomes possible when edge binds the owner's outputs, and a route refusal skips the owner's dependents. |
| Fluent `DependsOn(edge).AddPathRule(...)` | A chained `.WithSetting` would read as configuring edge while it configures orders-api. |
| Attachments inside `ApplicationResourceManifest` | Every route change redeploys the owner and clears its state. |
| Declaring at run time from the downstream's `Program.cs` | Invisible in a plan, owner identity self-asserted, and logical desired state in the physical manifest. |
| A typed definition package for every area (`AddWebResource`) | Q5: an area with nothing to accept has nothing to declare. |
| Point required in the model | Makes the typed package mandatory and generic `AddResource` incomplete; two homes for one constraint. |
| Route format public on the area root | Gateway programs would load the root and Http, and a wire format would become public API. |
| Package named `<Area>.ApplicationModel` | The exact name deleted in ac2cbe972; invites regrowth. |
| The target's local policy published in the point descriptor | The instance enforces it anyway: enforced twice. |
| Lifetime tied to an instance or join lease | Routing would flap on every restart or network blip. |
| Delivering deltas | Replays and ordering bugs; whole set plus generation is idempotent. |
| Reusing action snapshots as the carrier | One unowned value per action, cleared by G12. |
| Widening `JoinAsync` to carry resolved values | The first join happens before the child deploys, so the values do not exist yet. |
| Report-only, with no check | Hides broken routes from pipelines; `EnsureAttachmentsApplied()` gives them one without ending the run. |
| Failing `StartAsync` on a refused required entry (this proposal's first draft) | Ends the run. In process every program stops; out of process no publication is accepted, so the target cannot restart or scale out until another team fixes its rule, and withdrawals and retirements never run. |
| Verdicts only from live deliveries | Most instances take their set from a publication answer (new, scaled-out, restarted, healed), so their refusals would never reach the gateway, and zero answers would read as Accepted. |
| A generation of epoch and sequence only | A lost record restarts both numbers, so a surviving instance ignores every new set, keeps withdrawn rules, and reports Programmed. |
| Keeping a retired target's rows | Zombie state for a resource that no longer exists. |
| Sharing the JSON context through `shared/` | A generated context's static `Default` is a singleton, which the shared-source safety test forbids. |

## 9. Decisions for the owner

1. **The name: attachment, rather than claim or contribution?** Recommended: *attachment*.
2. **Re-allow a typed area package, named `<Area>.ApplicationModel.Definition` and fenced by COHRES005?** This
   partly reverses the 2026-10-30 deletion and your deferral of typed definitions. Recommended: yes, only for an
   area that exposes an attachment point.
3. **Which area is the "App Gateway"?** Recommended: *LoadBalancer* (its README scope covers routing), not
   ApiManager.
4. **Reopened: strictness as a check, not a failure?** A refused entry fails no step and ends no run;
   `EnsureAttachmentsApplied()` throws `AttachmentRefused` for each required entry that is not Accepted and
   Programmed, `PointUnavailable` and `Pending` included, and `.Optional()` entries are left out. The first draft
   failed `StartAsync`, which ends the run: in process every program stopped, and out of process the target could
   not restart or scale out and no withdrawal or retirement ran, until another team fixed its rule. In your
   literal case (edge's image predates `AcceptPathRules`) that would fail every run until edge is redeployed.
   Recommended: yes. The alternative, failing `StartAsync` only for entries this run changed and never for
   `PointUnavailable`, still ends the run.
5. **The conflict policy: oldest admitted wins, no force, no shared ownership, the target's code wins, same-gateway
   handover in one program, automatic promotion?** Recommended: yes.
6. **JSON-only attachment values, an exception to D12?** Recommended: yes, as for platform extensions.
7. **`OrphanedAttachmentRetention` default: never?** Recommended: never; a lapse must not drop production routes.
8. **Drop a retired target's rows?** Recommended: yes.
9. **`RequireBoundBackends` on by default (no literal backend URLs unless the target opts out)?** Recommended: yes.
10. **The budgets (16 KiB per value, 64 per group, 128 KiB per set) against the Lease ceiling?** Recommended: accept
    for slice 1, measure on kind in slice 3.
11. **Settle open question 11 (duplicate child names) before slice 4?** Recommended: yes; refuse a second live join
    under a name already joined.
12. **Rename `IInProcessGateway.Attach(controlPlane)` to `Open`?** Recommended: yes, to remove the last overlap
    with the term.
13. **An acknowledgement on the instance's publisher channel (`IApplicationInstanceAttachmentReporter`)?** It is
    the one instance-to-gateway message this design adds, and every platform's instance half implements it.
    Without it, a refusal by an instance that took its set from a publication answer never reaches the gateway.
    Recommended: yes.

## 10. Effect on Definition open questions 3, 10 and 12

- **Question 12 (claims): settled as attachments.** Its requirements all hold: an owned entry on a section of
  another resource's configuration, surviving the target's redeploys, conflicting with another owner on the same
  key, removed only by its owner. What changes from the proposal: declared with `AttachTo`, not on `DependsOn`;
  recorded outside every resource manifest; run as a leaf step; and held in a ledger rather than restored "with
  its state". D4's last sentence (the run-time action) is replaced by D24. Per-instance durable catalogs, part of
  the original claims list (orders-db's database), are explicitly out: they need an apply-once mode, which D24
  records as a non-goal. The mechanism is settled, but the BookStore zone examples' claims that motivated the
  question are not delivered by it: each targets a sibling zone, so they wait for question 3.
- **Question 10 (dependencies on the parent's resources): settled in slice 4.** `IApplicationModelParent.Resource`
  returns an `IApplicationResourceReference`, and `DependsOn(reference, permissions)` records an
  `ApplicationResourceDependency` with `Gateway = parent` that carries permissions and orders nothing (the join
  already orders it, G26). D21 is amended for that one case.
- **Question 3 (depth and reach): unchanged, and now the limit.** Attachments reach the owner's gateway and its
  parent only. A sibling's or grandparent's resource is a target only after question 3's relay (values flowing
  both ways through each join) is decided; the ledger and wire shapes here do not need to change for it, because
  owner identity already carries the gateway. All three BookStore zone claims (App to networking's Rezolvr,
  Orders to networking's NatGateway, Users to identity's IdentityHub) are sibling targets under the tenant, so
  question 3 is now what stands between the reference architecture and this feature.
- **Also touched:** question 5 is amended (an area package returns as `<Area>.ApplicationModel.Definition` under
  COHRES005), question 11 becomes a prerequisite of slice 4, and question 2's future permission vocabulary can give
  admission a real check (`routes.attach`) once identity is authenticated.
