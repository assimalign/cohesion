# Roles: who defines them, and what a role can be made of

> **Accepted by you on 2026-11-21, and now part of the design document.** You answered the five questions of section
> 9 with "I'll go with all the recommendations you suggested". I read that as the five answers under "Here", the four
> smaller defaults and the design of sections 1 to 4. On a decision card the same day you chose "Yes: 29, 35 and 38",
> so the three decisions this proposal stands on are decided as written. The design is now in
> `APPLICATION_MODEL_RESOURCE_PROVIDERS.md` (§10.6, and decisions 40 to 45 of its §15), in the compiled surface
> (`apphost-surface/`) and in the example, and that document is the design from here on. This file stays as the
> record of what you were asked, and of the comparison with the designs you did not choose (section 8).
>
> **Three things below are out of date.** `design:N` is a line of the document as it stood before the roles went
> in, which is `archive/APPLICATION_MODEL_RESOURCE_PROVIDERS.v2-before-roles.md`. The status paragraphs that follow
> were written before your answers. And the names had not been compiled then: they are now. Still **[proposed]**: the
> fine print of section 11 and every name (decision 45 of the design document), and the open items of section 12,
> which stand as questions at the end of its §15.
>
> **Status as written on 2026-11-20:** proposal, third draft. Reviewers attacked the two earlier drafts, this draft
> was rewritten to answer their findings, and a third reading checked it. Nothing here is in the design document yet,
> and no spelling was compiled.
>
> **Decided by you** (decision card, 2026-11-20, "New roles under new names"): nobody redefines a predefined role,
> and a team writes a named role in its AppHost, based on a predefined one. Everything else is mine and is marked
> **[proposed]**.
>
> **It stands on three decisions you have not answered:** 29 (the Operator role), 35 (the hold with `pause` and
> `resume`, and the origin of an authorization entry) and 38 (which fields a PATCH may change). "As today" below means
> as that text proposes. If you say no to one of them, sections 1, 2 and 4 change with it.
>
> `design:N` is line N of `APPLICATION_MODEL_RESOURCE_PROVIDERS.md`, and I read every line cited. **[Certain]** marks
> a quotation, or a claim about today's text, that I checked against its source. "Predefined" is the document's
> "built-in". Permission names are shortened: `escalate` is `Cohesion.Authorization/escalate`.
>
> **To decide, read "In short", section 0 and section 9.** The rest is there so that you can check me.

## In short

**You decided:** nobody redefines a predefined role, and a team adds roles under new names in its AppHost.

**I chose,** all **[proposed]**:

1. **Permissions come first.** `write` gets three narrower rights beside it, so that on-call can change the settings
   marked for it and cannot change the program (section 1).
2. **Operator may change those settings.** Three predefined roles are new: Incident Responder, a provider's
   Administrator and What-If Reader (section 2).
3. **A custom role** is declared in an AppHost or in the access file, only adds to its base, and follows that base at
   every RM upgrade (section 3).
4. **Two new rights for handing out what you do not hold:** `escalate`, for an Owner of the environment and only on
   request, and `delegate`, for an Access Administrator and only for Reader and Operator (section 4).
5. **Order.** Permissions and predefined roles are step 1. The custom roles you chose are step 2 (section 7).

**The first version cannot:** assign a custom role from a UI, define a role through the API, let a pipeline hand out a
Sensitive action that it does not hold itself (Sensitive: an action that a role must name, such as `pause`), give an
assignment an end time, or let on-call change a setting that nobody marked.

**You must decide** five things. Section 9 gives each with the other answer and what it changes.

1. Should Operator itself change marked settings, or a separate role?
2. May a resource's declaration mark its own settings, although a deploy then changes what every holder of Operator
   may write on that resource?
3. Should a custom role follow its base at an RM upgrade, or keep the rights it had when it was deployed?
4. Who may hand out a right they do not hold: `escalate` and `delegate` as here, or everybody who may assign?
5. May an assignment name a custom role that another place defined, such as a UI assigning an AppHost's role?

## 0. The uncomfortable part first

1. **The feature you chose is the smaller half.** The larger gap is in the permissions. A resource type has one
   `write`, a PATCH of any field needs it (design:3574), and no operations role holds it (design:3523 to 3526).
   **[Certain]** Every spec field may be patched unless its type marks it (design:1137). So a role that lets on-call
   change a setting, predefined or custom, also lets it change what runs. That this reaches the program itself is
   **[Likely]**: a type may mark that field as not patchable. Of the sixteen situations in section 6, only
   situation 3 needs a custom role, and situation 10 is tidier with one.
2. **Today's roles contradict themselves in five places.** Nobody holds `rotate-signing-key`. The example assigns a
   What-If Reader that no table has. An Access Administrator cannot give the role that §10.6 has it give. Nobody can
   hand out the first Sensitive action. No role names `pause` or `resume`. Sections 2 and 4 repair them.
3. **My fix of 2026-11-19 was wrong.** I proposed `{type}/settings/write` for every key of `spec.settings`
   (design:1133 to 1136). A setting is not a harmless class of field. In the example the VPN gateway's routes are a
   literal setting, `["Peers:0:Routes"] = "10.20.0.0/16"`. **[Certain]**
   `bookstore-v2/domains/Networking/BookStore.Networking.AppHost/src/Program.cs:77`. A role with that permission on
   every type could reroute the site network.
4. **Your "override" survives in one narrow form, with the cost you would expect.** A resource's declaration may list
   the settings that on-call may change. No role's definition changes. But a deploy of orders that lists a new key
   lets everyone who holds Operator on that resource change it, the platform's on-call included. That is question 2.
5. **Custom roles need more rules than they seem to:** who may assign one, and what happens when its definition or its
   base changes under an assignment (sections 3 and 4). That is why the first version is strict.

## 1. Permissions

**What stays.** `{type}/write` stays whole. A deploy needs it on each resource it changes (design:3573), and so does
a PATCH of a field that none of the three rights below covers. Whoever holds `{type}/write` may change every part
and every setting of that type.

**Three narrower rights, closed by default [proposed].**

- **Operable settings.** `{type}/settings/write` admits a PATCH of `spec.settings` at keys that are marked operable,
  and at no other key. Operable is for a setting what `Operate` is for an action (below): the word of whoever listed
  it that on-call may use it. Two places may list a key:
  - the type's provider, for the settings its own features register. The Web area has that notion today: a registered
    setting such as `cors`. **[Certain]** design:897 to 898. Sketch:
    `[assembly: OperableSetting("Cohesion.Web/applications", "Cors:*")]`;
  - the resource's declaration in the AppHost, for the application's own keys: `OperableSettings = ["Checkout:*"]`.
    The document carries the list as `spec.operableSettings`. Its type marks that field as not patchable, and the
    check reads the list of the last deployed document, as `scale` reads the range (design:3520 to 3522).

  Four rules hold for every operable key.
  1. A pattern is an exact key, or whole segments followed by `:*`. A bare `*` is refused.
  2. Each type reserves the sections its own host reads, such as `Authentication`. Only the provider lists a key
     there.
  3. The value is a literal. A setting whose value is a reference (an output, a parameter, a secret), in the last
     deployed document or in the stored spec, is wiring, and wiring takes `{type}/write`.
  4. Where an application has no last deployed document, the permission admits nothing.

  To compare keys, case does not count and `__` is `:`, as the program reads them. Operable says who may change a
  key. Live says how the change is delivered (§6.1): an operable key that is not live restarts the workload, and the
  answer to the PATCH says so. A low-level workload, declared through `app.Workloads`, has no operable settings in
  the first version: what a setting does there depends on an image the RM knows nothing about.
- **Parts.** A provider may assign other spec fields to a named part, and each part is a permission:
  `[assembly: ResourcePart("Cohesion.Database/databases", "storage", Paths = ["spec.storage"])]` gives
  `Cohesion.Database/databases/storage/write`. A field in no part takes `{type}/write`, so a forgotten mark stays
  closed. The names `settings`, `actions`, `read`, `write`, `delete`, `bind` and `move` are refused as part names, and
  a part's paths are read from the newest apiVersion the RM serves.
- **Actions that write spec say where.** `ResourceAction` gains `PatchesSpec`, a list of paths, and `Operate`.
  `scale` lists one path, the minimum of the declared range (design:1144 to 1146), so it works without `write` and
  can write nothing else. `Operate = true` puts an action into the Operator roles, unless it is Sensitive. Sensitive
  is today's word for an action that no wildcard grants and that a role must name (design:1440). So what Operator may
  invoke comes from the catalog, as decision 29 proposes.

**How a PATCH is checked [proposed], in this order.**

1. The caller may read the resource. If not, the answer is 404 or 403 as today, and nothing below is revealed.
2. A field its type marks as not patchable is refused with `FieldNotPatchable`.
3. A lock that denies write refuses the change, and so does a composite's system deny, the holder of section 4
   excepted. A deny of `{type}/write` refuses every change of spec, by whatever right. A deny of a narrower
   permission (`settings/write`, a part, an action) refuses only a request that relies on it, so it stops neither a
   deploy nor a caller who holds `{type}/write`.
4. A PATCH that the RM sends for an action passes when the caller holds `{type}/actions/{name}` and every changed
   path is one of that action's `PatchesSpec` paths.
5. A PATCH that a caller sends passes with `{type}/write`. Any other caller needs, for every changed path, the part
   that covers it, and for a settings key the rules above.
6. One uncovered path refuses the whole PATCH with 403 `PathNotPermitted`, which names each path and the permission
   it needs. Nothing is stored.

The rule for a one-way field stays. A PATCH of `storage` by the part's holder is admitted and carries the notice
`CannotBeUndone` (design:1132): the next deploy keeps the grown size and flags it, which is decision 37, decided by
you. A change through any other part, and a change of an operable setting, is an override, and the next deploy
undoes it.

**What it costs.** No resource manager I know checks a PATCH key by key inside one field. **[Likely]** The nearest
precedent is Azure's separate permission for a web application's settings, `Microsoft.Web/sites/config/Write`,
"Update Web App's configuration settings", beside `Microsoft.Web/sites/Write`. **[Certain]** for the quote
(https://learn.microsoft.com/azure/role-based-access-control/permissions/web-and-mobile). Someone has to list the
keys, and a key nobody listed waits for a deploy or for a person with `write`. The `storage` part has no ceiling of
its own: the environment's policy is the only limit on what a holder may grow.

## 2. The predefined roles afterwards

Decided by you: nobody redefines a predefined role. What follows is mine and **[proposed]**: which roles are
predefined, and what each holds. A predefined role still changes with an RM upgrade, when a provider adds a type or
marks an action.

| Role | Holds | Changed |
| --- | --- | --- |
| Owner | Everything a wildcard matches, and by name `private/read`, `locks/delete`, `roleDefinitions/write` and `escalate` | Gains `escalate`, a new power (section 4), and `roleDefinitions/write`. `locks/delete` names a right it already had (design:3422). `private/read` as today |
| Contributor | As today. It holds `{type}/write`, so every part and every setting | No |
| Application Deployer | As today, plus `roleDefinitions/write` in its own application | One permission |
| Reader | As today | No |
| Diagnostics Reader | As today: `private/read`. A caller who also holds `pause` writes the private children of a resource it holds (section 4) | Its reach under a hold |
| Operator | `*/read`, every action marked `Operate`, and `*/settings/write`, which reaches operable keys only | It can now change what was marked for it. On 2026-11-19 I wrote the opposite (design:1135 to 1136) |
| Incident Responder | `pause` and `resume` on every type. The RM defines both actions itself, so this is the one role that holds a Sensitive action on every type. Alone it only stops the reconcile | New. Today no role names them |
| Access Administrator | `*/read`, `Cohesion.Authorization/*` in its scope, and `delegate` | Gains `delegate` (section 4) |
| Deny Administrator | `denyAssignments/write`, at the environment or a group as today | The right gets a name |
| What-If Reader | `environments/whatIf` and nothing else | New to the table. The example assigns it (`access.jsonc:46`), and design:3418 to 3428 lacks it. **[Certain]** |
| `{Namespace}` Reader, Contributor, Operator | Written out by the provider. Its Operator is the type's `read`, its `Operate` actions and its `settings/write` | The contents become explicit. `Cohesion.IdentityHub Operator` loses `actions/*` and keeps the actions marked `Operate` |
| `{Namespace} Administrator` | The provider's Sensitive actions, by name. For IdentityHub: `rotate-signing-key` and `approve-schema-change` (design:1427 to 1428), and `restore` and `rollback-store`, which today's text only ties to a hold (design:2797) and which I propose to mark Sensitive | New |

One mark feeds two roles: an action marked `Operate` goes to Operator and to the provider's Operator.

The Administrator role repairs the first contradiction. `Cohesion.IdentityHub Operator` holds `actions/*`
(design:1429 to 1430), a wildcard never matches a Sensitive action (design:1440), and the example assigns that role
in order to hold them (`access.jsonc:22` to 25). **[Certain]** for the three places. So, as written, nobody holds
`rotate-signing-key`.

## 3. A developer's role

Decided by you: a team defines a role under a new name in its AppHost, based on a predefined one. I added two things,
both **[proposed]**: the access file may define roles too, and a role may have no base. How a role works is
**[proposed]** as well.

- **Members.** `name`, `description` (required), `basedOn` (optional, one predefined role) and `permissions` (literal
  permission names, no wildcard). A role only adds.
- **What it can never hold.** Six names are guarded: `private/read`, `locks/delete`, `denyAssignments/write`,
  `roleDefinitions/write`, `escalate` and `delegate`. No custom role holds one, named or through its base. A base
  never carries a Sensitive action either: a custom role holds one only if `permissions` names it. A base that would
  then carry nothing, such as Incident Responder, is refused.
- **Names.** A custom role's name follows the rule for a resource name: lowercase letters, digits and hyphens. A name
  that equals a predefined one when case, spaces and hyphens are ignored (`owner`, `access-administrator`) is refused
  with `RoleNameReserved`. The words go in `description`.
- **Where it lives.** A role definition records its origin, as an authorization entry does (design:3460): the route
  that wrote it. Its home scope is where it exists. An assignment may name it at that scope or below, and changing it
  needs `roleDefinitions/write` there.

  | Origin | Written by | Home scope |
  | --- | --- | --- |
  | `catalog` | The RM and the providers, compiled in | Wherever the role may be assigned today |
  | `document` | A deploy of the AppHost that declares it | That application |
  | `accessFile` | `access apply`, sent by an Owner | The environment |

- **Which assignment may use it.** In the first version an assignment names a custom role only from the origin that
  defined it. A document's declared assignments name that document's roles. The access file's assignments name the
  file's roles, at any scope of the environment. An assignment made through the API names a predefined role. So no
  deploy and no `access apply` changes which permissions somebody else's assignment names, and a deploy never touches
  an assignment made through the API (design:3470). One thing still moves under another person's assignment: the
  operable keys of section 1. What it costs: a UI hands out predefined roles only, and an AppHost cannot assign a
  role that the access file defines.
- **What a deploy does with it.** Declared: created, after the checks of section 4. Changed: replaced, and the
  document's own assignments follow. Dropped: removed. A document that still assigns a role it no longer declares
  does not compile, and one written by hand is refused with `RoleNotFound`.
- **It follows its base.** A role's resolved rights are its base, as the running RM build defines it, plus its
  `permissions`. After an upgrade the RM emits `RoleExpanded` for every role, predefined or custom, whose resolved
  rights grew, and `RoleNarrowed` for a loss. Today `RoleExpanded` exists for a wildcard role only (design:3535 to
  3536). What it costs: a custom role changes at an RM upgrade without its author acting. Question 3 is the other
  way.
- **Store.** `ROLE_DEFINITION { roleUid, name, homeScopeUid, basedOn, description, json permissions, origin,
  originUid }`. It stores names, never bits: each RM build resolves the names into its own index. A name in a
  namespace this RM does not serve is left out with the notice `Inapplicable`, as today for an action in a platform
  namespace (design:3536), so one access file still fits every RM. A name the RM should know and does not is refused
  with `RolePermissionUnknown`.
- **Routes.** The API defines no role in the first version. It reads them, with `roleDefinitions/read`:
  `GET {scope}/providers/Cohesion.Authorization/roleDefinitions` and `…/{name}`.

## 4. Rules for handing out rights

Three of these rules are today's: the subset rule at assignment (design:3533 to 3534), wildcards and Sensitive
actions (design:1440), and denies win. The others are **[proposed]**, and so are the guarded names in the wildcard
rule and the `what-if` listing.

- **The subset rule at definition [proposed].** Declaring or changing a role needs `roleDefinitions/write` at its
  home scope, and every right the role resolves to must be inside the sender's own rights there. Otherwise the
  request is refused with `RoleEscalation`. A deploy checks what its document adds or changes against the last
  deployed document. A role or an assignment that is the same in both is not checked again, and one that left the
  document and comes back is checked as new.
- **The subset rule at assignment** stays as it is, on the role's resolved rights.
- **`escalate` [proposed].** It lifts both subset rules for one request. It has three limits. Only Owner holds it. It
  counts only where the caller is Owner at the environment's scope. And the request has to ask for it:
  `cohesion deploy --escalate`, `cohesion access apply --escalate` or `?escalate=true`. Without the flag an Owner's
  request is checked like any other. It never stands in for `roleDefinitions/write` or `roleAssignments/write`. Every
  use is recorded on the operation, and `what-if` names each role and assignment the flag would admit. Why it is
  needed: no wildcard matches a Sensitive action, so nobody holds one to pass on, and today's text has no way to hand
  out the first. Kubernetes has the same rule and the same way out: "You can only create/update a role if at least
  one of the following things is true: You already have all the permissions contained in the role [...] You are
  granted explicit permission to perform the escalate verb". **[Certain]** for the quote
  (https://kubernetes.io/docs/reference/access-authn-authz/rbac/#privilege-escalation-prevention-and-bootstrapping).
  By convention no pipeline is Owner at the environment: the example says "CI never gets Owner" (`access.jsonc:29`).
  The RM does not enforce that.
- **`delegate` [proposed].** Access Administrator's. It lifts the subset rule at assignment only, and only for four
  kinds of predefined role: Reader, Operator, a provider's Reader and a provider's Operator. None of them holds
  `{type}/write`, a `delete`, a Sensitive action or a write permission of `Cohesion.Authorization`. Today's text has
  an Access Administrator give an incident team a role on `orders-db` (design:3453). The role holds `*/read` and
  `Cohesion.Authorization/*` (design:3426), so the subset rule lets it give nothing beyond read. Kubernetes has a
  `bind` verb for this and limits it by role name, on the page quoted above. **[Certain]** What it costs: an Access
  Administrator can make itself Operator anywhere in its scope. Contributor and above take an Owner.
- **A name that was never checked is suspended [proposed].** Each name in a custom role's `permissions`, and its
  base, records the operation that admitted it. A name is suspended when this RM build would check it differently
  than that admission did: it did not resolve then, or it was not Sensitive then. A suspended name grants nothing,
  the role's GET lists it, and the RM emits `RolePermissionSuspended`. The next deploy or `access apply` checks that
  role again although its text did not change. This holds for every custom role, whatever its origin.
- **Wildcards.** Among roles, wildcards exist in predefined roles only, and they never match a Sensitive action or a
  guarded name. A wildcard in a deny matches everything, Sensitive actions included, so a composite's system deny
  (design:3346) still beats every role.
- **Denies** name permissions, never roles, and win. No role subtracts.
- **The hold's exception narrows [proposed].** The hold is the break-glass pause of §10.5 (design:3350, itself
  proposed, decision 35). `pause` stops the reconcile of a resource until `resume` or an expiry, and today's text
  lets whoever paused it read and write its private children meanwhile, with no other role (design:3353 to 3355). I
  narrow that. The exception is checked on every request, and it holds only while the caller is the holder, still
  holds `pause` on the resource, and holds `private/read` there. For such a holder it carries what §10.5 says: read,
  write and the children's own actions below the held resource. A holder without `private/read` only stops the
  reconcile. Why: a custom role may name `pause`. Under today's rule that role would open the private children of a
  composite, which no custom role may do.
- **`what-if`** lists under `Changes from code` each role added, changed or dropped with the rights gained and lost,
  the declared assignments that follow, and for each resource the operable keys added and removed. The `what-if` of
  `access apply` does the same for the file.

## 5. What a developer writes

A sketch. Nothing was compiled, and every new member is **[proposed]**.

```csharp
var ordersDbKeeper = app.Authorization.AddRoleDefinition("orders-db-keeper", new()
{
    Description = "Operate orders-db and grow its volume.",
    BasedOn = Roles.Database.Operator,
    Permissions = [Permissions.Database.StorageWrite],
});

var ordersDb = app.Database.Add("orders-db", new()
{
    Project = Projects.BookStore_Orders_Database,
    RoleAssignments = [new(ordersDbKeeper, Principal.Group("orders-dba"))],
});

var api = app.Web.Add("orders-api", new()
{
    Project = Projects.BookStore_Orders_Api,
    OperableSettings = ["Checkout:*"],
});

app.Authorization.AddRoleAssignment(Roles.Operator, Principal.Group("orders-oncall"));
```

The verb names the type, as `AddRoleAssignment` does (reading rule 2 of the surface). `Permissions.<Area>` is
generated from the provider's attributes.

| When | What is caught |
| --- | --- |
| Does not compile | A misspelled or guarded permission, which `Permissions.<Area>` does not have. `BasedOn = ordersDbKeeper`: a base is a predefined role, and `AddRoleDefinition` returns another type. An assignment of a role whose declaration was deleted |
| Throws on its line | A name that breaks the name rule or is reserved. A second role of the same name. A role with no base and no permission. In `OperableSettings`: a bare `*`, a pattern that is not whole segments, or a key in a section the type reserves |
| Refused at admission | Each line rule again, on the document, because a document can be written by hand. Then `RoleEscalation`, `RolePermissionUnknown` and `RoleNotFound` |

A role of the same shape in the access file, for every database of the environment:

```jsonc
"roleDefinitions": [
  { "name": "database-keeper", "description": "Operate every database and grow its volume.",
    "basedOn": "Cohesion.Database Operator",
    "permissions": [ "Cohesion.Database/databases/storage/write" ] } ],
"roleAssignments": [
  { "principal": { "group": "dba" }, "role": "database-keeper", "scope": "/environments/{env}" } ]
```

## 6. Sixteen situations

I tested the design against sixteen situations. Each line gives the situation, what happens, and the price.

1. **At night the orders on-call must change `Cors:Origins` on `orders-api`, and nothing else.** The group holds
   Operator on orders, as the example already declares
   (`bookstore-v2/domains/Zones/Orders/BookStore.Orders.AppHost/src/Program.cs:89`). The key is operable because the
   Web provider lists it. The PATCH passes, one that also touches the project is refused whole, and
   `Authentication:Authority` is wiring (line 49 of that file). Price: a key nobody listed waits for a person with
   `write`.
2. **The same group restarts and scales `orders-api`.** Operator. Price: the Web provider must declare both actions
   and mark them `Operate`.
3. **A DBA group grows the volume of `orders-db` and runs `backup`, and must not drop it.** The role
   `orders-db-keeper` above. Price: one custom role, two declarations the Database provider does not have yet (the
   `storage` part and a `backup` action), and `backup` marked `Operate` also goes to the application's on-call.
4. **Who may hold `pause`, `rotate-signing-key` and the other Sensitive actions, and may a developer's role name
   one?** Incident Responder holds `pause` and `resume`, and a provider's Administrator holds the rest. A developer's
   role may name one. The deploy that declares it then has to come from a sender who holds that action, or from an
   Owner of the environment with `--escalate`. Price: a pipeline that holds neither the action nor Owner of the
   environment cannot hand one out. After the Owner's deploy the pipeline carries the role unchanged and is not
   checked again.
5. **Can a pipeline, or a pull request it deploys, give out more than the pipeline holds?** No: `RoleEscalation`.
   Price: a pull request can still hand out everything the pipeline does hold. Branch protection guards that, not
   the RM.
6. **A document drops a role that is still assigned.** By the same document: it does not compile. Through the API:
   it cannot arise, because such an assignment names a predefined role.
7. **A provider upgrade adds an action.** A wildcard role gains it unless it is Sensitive, an Operator gains it only
   if it is marked `Operate`, and a custom role follows its base. `RoleExpanded` names every role that grew.
8. **The access file gives the platform's on-call Operator everywhere. What does it hold on orders, and who decided?**
   Exactly what Operator means in that RM build. Orders decides one thing: which of its own settings are operable.
   Price: orders cannot narrow the role. The platform team can, with a deny of `settings/write`, and a deny has the
   scope of the environment or a group (design:3427), so it reaches every application of that group.
9. **Can a UI page explain a role by its name, the same way in two applications?** Yes for a predefined role. For a
   custom one the page shows the home scope beside the name, and a lookup gives the base and the added permissions.
10. **A third party's provider ships a type, and a developer wants one role across it and a web application.** Its
    types, parts, actions and roles enter the catalog when the RM is built, and one custom role names permissions of
    both areas.
11. **Two applications each define `oncall`, and the access file assigns `oncall` at the environment.** Each role
    belongs to its application. The file's assignment resolves only against the catalog and the file, so it is
    refused with `RoleNotFound` unless the file defines its own.
12. **A local run with no identity provider.** The developer is Owner of `local`. **[Certain]** design:3855. Roles
    are admitted and checked, and a permission of a platform the local RM does not serve is `Inapplicable`. Price:
    a role that names a Sensitive action is refused with `RoleEscalation` in the local run too, because an Owner's
    request without the flag is checked like any other. Any other `RoleEscalation` first shows in
    `what-if --env prod --as <the pipeline>`.
13. **One group may change settings on `orders-api` and only read `orders-db`.** Operator in the declaration of
    `orders-api`, Reader in that of `orders-db`. Price: on `orders-api` the group may also restart and scale.
14. **An Owner gives one person a narrow right for two hours from a UI.** An assignment of a predefined role on that
    one resource, made through the API and removed by hand. Price: it is only as narrow as a predefined role, and the
    first version has no end time on an assignment.
15. **In prod only two named people may delete a database.** The deny `keep-prod-data` does it. The example excludes
    one id today, so the second has to be added. **[Certain]** `access.jsonc:68`. Price: the deny also refuses a
    deploy that drops a database.
16. **A role on a composite must not open its private children.** No wildcard matches `private/read`, no custom role
    holds it, and a hold opens nothing without it. Price: a repair below a composite takes two predefined roles from
    the access file, Incident Responder and Diagnostics Reader.

## 7. What it costs, and the order

- **Providers do the first work.** Each lists its operable settings, its reserved sections, its parts and its
  actions with `Operate` and `PatchesSpec`, and writes out its roles. None has, and a provider's Operator gains
  nothing until its provider does.
- **The RM.** The card named a table, a route and a block of code. The rest is added cost: `{type}/settings/write`
  and the parts for each type, seven permission names beside them (`roleDefinitions/read` and `/write`,
  `denyAssignments/write`, `locks/delete`, `escalate`, `delegate`, `environments/whatIf`), seven error codes
  (`PathNotPermitted`, `RoleEscalation`, `RoleNotFound`, `RolePermissionUnknown`, `RolePermissionNotAllowed`,
  `RoleNameReserved`, `RoleNotAssignableHere`) and two new events (`RoleNarrowed`, `RolePermissionSuspended`).
- **NativeAOT.** The generator emits the name-to-bit table, the path-to-part table, the operable keys and
  `Permissions.<Area>`. A role resolves by lookup when admitted, with no reflection.
- **To explain and to review.** Three words to learn (operable, part, Sensitive) and one lookup for a custom role. A
  UI needs a page it does not have: per resource, the operable keys and who listed each.
- **Step 1** is sections 1 and 2 and the rules of section 4 that need no custom role: `escalate`, `delegate` and the
  hold's exception. It lets a UI change something for an on-call group, which today it cannot. **Step 2** is
  section 3, the custom roles you chose. Situation 3 waits for it, and situation 10 takes two predefined roles until
  then.

## 8. What you did not choose

Three designs were worked out and scored on seven points of five each: on-call can do its night work and nothing
more; nothing widens rights that someone else granted; a role is explained by its name and one lookup; it fits the
deploy rule; it can be built under NativeAOT; it is small enough for a first version; it is close to what you asked.

- **Additions on one assignment** (`new(Roles.Operator, group) { Plus = [...] }`). It scored 27 of 35, against 25 for
  the design you chose, and I said before the card that it scored higher. It has no table and no route, and nothing
  can dangle. It scored lower on three of the seven points: it cannot go below Operator, a role's name stops saying
  what an assignment grants, and it is further from what you asked.
- **Redefining a predefined role for everyone who holds it.** Not kept in any design: a deploy of orders would change
  what the access file's assignment grants. Your idea survives in the narrow form of section 0, item 4.
- **Roles left wholly to the developer.** 17 of 35. A name means nothing without its application, and a routine
  deploy changes assignments that other people made.
- **Precedent**, each **[Certain]** for the quote, from pages fetched on 2026-11-20.
  - Azure: "Note that you can't update built-in roles."
    (https://learn.microsoft.com/en-us/azure/role-based-access-control/custom-roles-portal#update-a-custom-role)
  - Azure has no base to follow: "If an existing role does not quite have the permissions you need, you can clone it
    and then modify the permissions."
    (https://learn.microsoft.com/en-us/azure/role-based-access-control/custom-roles-portal#clone-a-role)
  - Google Cloud: "Predefined roles, which provide granular access for a specific service and are managed by Google
    Cloud." And for a custom role: "If you base your custom role on predefined roles, we recommend routinely checking
    those predefined roles for permission changes." (https://docs.cloud.google.com/iam/docs/roles-overview)
  - Kubernetes is the one precedent for adding to a predefined role: "The default user-facing roles use ClusterRole
    aggregation. This lets you, as a cluster administrator, include rules for custom resources [...] to extend the
    default roles." (https://kubernetes.io/docs/reference/access-authn-authz/rbac/#aggregated-clusterroles)

## 9. What only you can answer

1. **Should Operator itself change operable settings?**
   Here: yes. The other answer: a separate predefined role, which on-call needs beside Operator. It changes: with
   "yes", every existing assignment of Operator gains a write at the upgrade, on each type whose provider lists a
   key. On 2026-11-19 I wrote that this permission "is not a wider Operator role" (design:1135 to 1136). I now propose
   the opposite, because a second role for every on-call group is a cost nobody would thank us for.
2. **May a resource's declaration mark its own settings as operable?**
   Here: yes. The other answer: only the provider lists keys. It changes: "yes" means that a deploy of orders widens
   what everyone with Operator on that resource may change, people the access file or a UI gave the role included.
   "No" means that an application's own keys, such as `Checkout:*`, always take `write`, so on-call cannot touch
   them at night.
3. **Should a custom role follow its base, or keep the rights it had when it was deployed?**
   Here: it follows. The other answer: it copies, as Azure and Google Cloud do. It changes: following, a role grows at
   an RM upgrade without its author acting, and an event is the only notice. Copying, a role goes stale and has to be
   deployed again to gain a new action, but nothing changes unseen. The rule of section 4 that suspends a name which
   an upgraded RM would check differently then mostly goes away.
4. **Who may hand out a right they do not hold?**
   Here: an Owner of the environment, any right, on request (`escalate`), and an Access Administrator, Reader and
   Operator only (`delegate`). What `delegate` costs: an Access Administrator can make itself Operator anywhere in its
   scope, and with question 1 answered yes that Operator changes operable settings. The other answer is Azure's:
   whoever may write assignments may assign any role. **[Likely]** It changes: Azure's rule needs neither right and
   drops today's rule that nobody assigns a right they do not hold (design:3533 to 3534), and it makes every Access
   Administrator and every Application Deployer as strong as an Owner in its scope. A third way lets Owner hold every
   Sensitive action, which gives up the rule that such an action is always named (design:1440).
5. **May an assignment name a custom role that another place defined?**
   Here: no. The other answer: a UI may assign an AppHost's role, and an AppHost may assign a role of the access file.
   It changes: with "yes", a deploy that changes a role changes every right that a UI-made assignment grants. With
   "no", a deploy moves only the operable keys under such an assignment, which is question 2. The deploy rule itself
   says only that a deploy leaves an assignment made through the API alone (design:3470).

Four smaller choices have a default here, and you can overrule each: `Cohesion.Database Operator` does not hold
`storage/write`, because growing a volume costs money and cannot be undone; an AppHost gives its own on-call `pause`
only through a deploy whose sender holds `pause`, or that an Owner of the environment sends with `--escalate`, and by
default no pipeline holds `pause`; the access file may define roles; and a role may have no base.

## 10. What changes if you say yes

| Where | What changes |
| --- | --- |
| §10.6, the role table (design:3418 to 3428) | The table of section 2 |
| §10.6, "No escalation" and the wildcard rule (design:3533 to 3537) | The rules of section 4 |
| §10.6 and §6.1, the open point of decision 38 (design:3523 to 3528, design:1133 to 1136) | Operable settings and parts, and the open point closes |
| §5.2 and §10.6, the rows for PATCH, `whatIf`, an authorization entry and the access file (design:564, 570, 3574, 3577, 3580) | The check of section 1, `environments/whatIf`, `roleDefinitions/write`, and the read routes for role definitions |
| §5.3, the store | `ROLE_DEFINITION` |
| §7.1, `ResourceAction` and `BuiltInRole` (design:1427 to 1430) | `Operate`, `PatchesSpec`, `ResourcePart`, `OperableSetting`, the two IdentityHub roles, and `restore` and `rollback-store` marked Sensitive |
| §7.1 and §10.5, the hold's exception (design:1435 to 1437, design:3353 to 3355) | It needs `private/read` |
| §10.6 and §11.4, "one statement near the end" (design:3430 to 3431, design:3964) | A role definition stands above the declarations that use it |
| §15 | Your decision recorded, and a row for each answer of section 9 |
| The surface, §4.7, and the stubs | `AddRoleDefinition`, `Permissions.<Area>`, `OperableSettings`, and `Role.Define` no longer public |
| The example | `access.jsonc:25` assigns `Cohesion.IdentityHub Administrator`, and one AppHost shows a custom role |

## 11. Fine print

These rules close findings of the two attacks. Skip them unless you want to check a corner. All are **[proposed]**.

- **Generator refusals.** A type named `settings`, `actions` or like one of its parts. A part whose paths contain or
  lie under `spec.settings` or `spec.operableSettings`, or overlap another part's. A `PatchesSpec` path that is `spec`
  or `spec.settings` as a whole: inside `spec.settings` an action names operable keys only.
- **Settings.** A `null` at an operable key is admitted: it returns the key to what the document says. So an
  Operator may reset another person's override at an operable key, which answers part of the open question at
  design:4627. A developer who lists a section vouches for every key in it, a key added later included.
- **Roles that stop resolving.** A stored name, or a base, that no longer resolves grants nothing, and the role's GET
  lists it. Nothing is rewritten.
- **Routes.** A PUT or DELETE of a role definition answers 405. An assignment made through the API that names a
  custom role is refused with `RoleNotAssignableHere`. A guarded name or a wildcard in a role written by hand is
  refused with `RolePermissionNotAllowed`.
- **Store.** A catalog role has no row, and its `roleUid` is fixed in the catalog. The key is home scope and name. A
  write of a definition is an authorization write: it goes through the change feed and returns an epoch. The row also
  holds the principal, the time and the operation.
- **Events.** An event about a custom role sits on its definition, and one about a predefined role on the
  environment. Both are read with `roleDefinitions/read`. A part or an action whose paths changed counts as a change
  of every role that holds it.
- **Locks and denies.** A PUT that lowers a lock from `ReadOnly` to `CannotDelete` takes `locks/delete`. Writing and
  removing a deny both take `denyAssignments/write`, and a deny never names a permission of `Cohesion.Authorization`.
- **The hold.** A `pause` by a caller without `private/read` is refused while the current holder has the exception.
- **`what-if --as`** answers which checks the named principal fails. It never lists what a principal holds. A caller
  with `environments/whatIf` may use it.

## 12. Left open

- An end time on an assignment (`until`). It needs a rule for what ends the right, which is not written here.
- A way for an application to close the provider's operable keys on its own resource.
- Two points of §10.5 that belong to decision 35: a holder may renew a hold before each expiry, and, outside the case
  ruled in section 11, any holder of `pause` may replace another holder's hold (design:3374 to 3376).
