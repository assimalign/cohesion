# Application Model v2: the ResourceManager, fabric, and composite resources

> **Status:** v2, rewritten onto the December model on 2026-12-07. You approved v2 on 2026-11-24 and the build began.
> Between 2026-12-05 and 2026-12-07 you wrote the fabric abstraction by hand on `feature/fabric-runtime` and decided,
> piece by piece, a different shape from the one this document described: a resource manager that is a host composed
> in code under `fabric/`, addresses made of names with the tenant on top, resources as classes with properties, and
> one small provider contract. On 2026-12-07 you chose to rewrite every section onto that shape ("Rewrite
> everything"). §1 has your words.
>
> **What this revision is.** Every section now states the December model. Where a section restates something November
> designed and December did not touch, such as installing a resource manager or IdentityHub's database, it says so and
> says that no code exists. The text of 2026-11-24, called the archived text below, is in git history as
> `fabric/APPLICATION_MODEL_RESOURCE_PROVIDER.md`. You removed that file from your working tree when you placed this
> revision under `docs/programs/`.
>
> **Three words used throughout.** *Decided* means you said it, and §1 has the words. *Mine* means my reading or my
> pick, which you have not confirmed. *Open* means nobody decided it. On 2026-11-24 you deferred open decisions until
> the resource manager and an AppHost provision something, and that still holds: an open point here is not a question
> to you.
>
> **Where the code is, as of 2026-12-07.** *In the branch* means committed on `feature/fabric-runtime` before the
> commit the pull request was opened on. *Applied* means it came into the branch with that commit: it was in your
> working tree from 2026-12-07, and it was compiled and tested in a copy outside your tree first. Your tree itself was
> never built. *Not built* means no code exists anywhere.
>
> **The last pass, 2026-12-07.** You settled the three exemptions in the build rules and asked for the branch to be
> finished for a pull request (§1.1). `Fabric.Platforms` moved under `fabric/Core/`, the playground is deleted, three
> project files are renamed, and the solutions, the workflows and the release inventory describe the tree as it is
> (§12). Where this document shows the playground's code, it shows it as it last ran.
>
> **After the pull request opened, 2026-12-07.** Its first checks showed what the half move to .NET 11 breaks, and you
> answered both questions I had put to you (§1.1). The branch is back on the .NET 10 SDK and target framework, and the
> `InProcess` project is deleted (§12.2, §12.5). Both came in with commits after the one the pull request was opened
> on.
>
> **The port of 2026-12-08.** You asked why the resources of Workloads, Networking and Storage did not look like the
> Web resource, and chose to bring them to that shape inside this pull request (§1.1). Every resource type now has a
> constructor that takes only a name, a properties class, and code that reads and writes it, and each type with a rule
> has its own definition (§4.4). The two workload types are one. An AppHost runs every rule before its runner sees the
> model, and a diagnostic names its resource (§5.4, §11.2). The port is in the branch with commits of 2026-12-08. It
> was built and tested in a copy outside your tree first, like the changes of 2026-12-07.
>
> **The design rules of 2026-12-08.** After the port you gave four rules for a fabric area (§1.1, §12.7). A resource
> ID helper and a category are static extension members. A program resource is declared through the program resource
> builder. An area's resource manager project is named `Fabric.ResourceManager.<Area>`, which you extended by card to
> the folder and the project file. Storage, Networking and Workloads now follow the first three, as Web and Identity
> did by your hand, and the five resource manager projects are renamed. You removed `Fabric.Web.Application`, and
> `Fabric.Storage.Application` is removed with these changes: its section and `VolumeSize` are in `Fabric.Storage`.
> They came in through a pull request into this branch, built and tested on .NET 10 before it was opened. In the same
> pull request you kept Workloads as a section of its own and chose that a project's SDK says which resource the
> project backs. You also settled the category names: each carries its area in front (`StorageVolume`,
> `NetworkingGateway`, `WebApp`), after you had first chosen the short form and then reversed it (§1.1, §11.2,
> §12.7).
>
> **After the merge, 2026-12-08.** You merged the fabric pull request, the pull request with the design rules, and the
> move to .NET 11, which had a pull request of its own. Main builds with SDK 11.0.100 and targets `net11.0` (§12.5).
> Where this document says "this branch" or ".NET 10", it describes those pull requests as they were. The tests of
> `Fabric.Platforms` and `Fabric.ResourceManager.Web` came after the merge, in a pull request of their own. The
> generator of project types is built: an AppHost gets a type under `Projects` for each program project it
> references and writes none by hand (§11.2, §12.6). You confirmed its names and its place the same day (§15.1,
> row 27). You also decided who turns a project into an image: a build target the AppHost calls, by default, or a
> company's own pipeline (§11.5).

## How to read this

| Section | Answers |
| --- | --- |
| §0 | What you probably don't want to hear |
| §1 | Your answers, and what each one decided |
| §2 to §4 | The whole shape, what is removed, the resource model, the tenant, and the shape every resource type has |
| §5 | The resource manager: what is inside it, how a model reaches it, what it stores |
| §6 | Deploys and changes made through the API; who applies a reader again when a value changes; NativeAOT |
| §7 | Providers, the platform, the escape hatches, versions and packages |
| §8 | IdentityHub and its database: a resource whose plan returns children |
| §9 | Installing and upgrading a resource manager |
| §10 | Scopes and permissions |
| §11 | The AppHost |
| §12 to §15 | Build and rule impact, the order of work, the risks, the decisions |

Confidence tags are **[Certain]** for what I read in code or ran, **[Likely]** for a strong inference, and
**[Guessing]** where I fill a gap.

---

## 0. The uncomfortable part first

Each point is **[Certain]** unless it says otherwise.

1. **Nothing in this repository reaches a platform, and nothing runs a model outside tests.** The playground ran one
   model end to end against mocks that printed a line, and it is deleted (§12.2). No code in this repository creates a
   Deployment, a Service or a ServiceAccount. The model, the order of a deploy and the contracts are covered by tests;
   what a deploy does to a cluster is not. The first platform code is in `cohesion-platforms` and is not merged (point
   2).
2. **The platform packages for this model are not merged, and they are written against types the port of 2026-12-08
   removed.** In `cohesion-platforms`, pull request 38 merged on 2026-12-08 and removed the Kubernetes and Docker
   packages of the old gateway model. Pull request 39 is open: a Docker and a Kubernetes platform for this model, each
   an `IResourceManagerPlatform` with workload and volume providers (§7.2). It is pinned to a package build of this
   pull request from before the port, and it uses `WorkloadSpec`, `IWorkloadResource`, `ProgramWorkloadResource` and
   `VolumeSpec`, which no longer exist (§4.4). It does not compile against a build after the port until it is adapted.
   By its own notes, its Docker end-to-end test passed on Podman and its Kubernetes end-to-end test has not run.
3. **The resource manager runs in one process and keeps its state in memory.** It has no listener and no database. A
   model has crossed a process boundary only in tests that write it and read it back.
4. **Every area's types can travel, and only the identity package tells a resource manager about its types.** Since
   the port of 2026-12-08 the types of Workloads, Networking and Storage read and write themselves, as the Web and
   Identity types do (§4.2, §4.4). A resource manager reads a type only after `AddResourceType<TResource>()` names it,
   and only the identity package makes that call for its own types. Whoever composes a resource manager has to name
   every other type by hand, or a document that holds a volume is refused. No platform type exists in this repository:
   the playground's two Kubernetes types went with it, and nothing implements `IPlatformResource`, in a test or
   outside one.
5. **System.Text.Json is still public in one place.** You asked for JSON to be hidden. Every generated value type
   still carries a public converter and a `[JsonConverter]` attribute, eleven types in fabric, until the build task
   that generates them gets a switch. The public `StorageJsonContext` of `Fabric.Storage` went with the port (§4.4).
   The rule that would keep System.Text.Json out of public signatures is not built.
6. **The access check trusts its provider, and no provider exists.** The host asks the identity provider before a
   deploy, a read, a change and a verb. The only implementations are test doubles. The playground's, which allowed
   every caller, is deleted. The Kubernetes mapping is designed and was probed against a real cluster; no provider
   implements it (§10.6).
7. **Two behaviours of the deploy loop are known gaps.** A reconcile that fails partway leaves the earlier resources
   applied on the platform, stores nothing and does not move the revision. A change made outside a deploy does not
   raise the revision, so two callers who read the same revision can both change a resource (§5.3).
8. **No local platform exists.** The `InProcess` project was written against removed types and did not build. It is
   deleted, and you wrote that "we will need to reimplement at a later date" (§12.2). Nothing starts a program on a
   developer's machine.
9. **A resource manager checks no tenant.** You decided that a resource manager serves exactly one tenant. The code
   keys its state by tenant and application and accepts any tenant (§4.3).
10. **The parts December did not touch have no code and were designed for a different shape.** Installing and
    upgrading a resource manager (§9), the agent inside a running program (§5.5), IdentityHub with its hidden database
    (§8), predefined roles (§10.6) and the escape hatches beyond a platform's own resource types (§7.3) are restated
    in this document as intent. Treat each as unproven until it is built.
11. **The BookStore example does not compile against this model.** Its five AppHosts are written on the November
    surface, with `app.Web.Add<Project>("name", new() { ... })`. The surface in your branch is
    `builder.Web.AddProject<Project>("name", (context, resource) => { ... })` (§11).
12. **Every shipped project of `fabric/` has an overview and a design document since 2026-12-08, and nothing keeps
    them true.** `.claude/rules/fabric.md` and `fabric/README.md` are rewritten onto this model (§12.4). Eighteen
    documents were missing and are written, and the documents of Programs and of the resource manager project of
    Workloads are rewritten onto what ships. Each example in them was compiled and run once, by hand. No build step
    compiles a document's example, so the next change to a signature can make one false without a failing check.
13. **Two sets of code are parked, and nineteen tests of Programs do not run.** The source and the tests of
    `Fabric.ResourceManager.Networking` and the tests of `Fabric.Programs` are written against the removed AppHost
    surface. No solution, workflow or release builds them (§12.5). Two shipped projects have no test project that
    runs: `Fabric.Programs`, and `Fabric.Application`, which holds interfaces only.
    **[Certain]** The seven fabric workflows passed on the commit the pull request was opened on. On .NET 10, every
    project they name builds and tests clean in the copy: 180 tests in twelve test projects before the port of
    2026-12-08, and 289 after it. With the design rules of 2026-12-08 the twelve test projects hold 297 tests, and
    307 once the defects the inventory found were fixed. The test backfill of 2026-12-08 adds two test projects, for
    `Fabric.Platforms` and `Fabric.ResourceManager.Web`: fourteen test projects hold 367 tests. On .NET 11, with the
    generator of project types, they hold 369, and the generator's own project holds twenty more (§11.2).
14. **Nothing builds an image.** The document carries a program's project path and assembly name. Nothing turns a
    project into something a cluster can pull, so a real workload provider has nothing to run. You decided on
    2026-12-08 who does it: a build target the AppHost calls, by default, or a company's own pipeline. Neither is
    built (§11.5).
15. **The move to .NET 11 was made outside this branch.** Your checkpoint commit of 2026-12-03 changed the SDK and
    the target framework, and nothing else, and checks of the pull request failed on that. Decided on 2026-12-07: both
    files went back to main's values, and the move got its own pull request. You merged that pull request on
    2026-12-08, after this one. What is left is `cohesion-platforms`, which still targets `net10.0` (§12.5).
16. **A rule about a resource no longer fails on the line that breaks it.** Before the port, a gateway with two
    listeners on one port, a stateful workload with two replicas or an egress rule with a port out of range threw in a
    constructor or in `builder.Build()`. Each is now a diagnostic of the type's definition (§4.4). It is reported when
    the AppHost starts, before its runner sees the model, and again when a resource manager receives the model (§7.5).
    A test that builds a resource and stops there sees no error. Only a check that needs the whole model still fails
    while the model is built.
17. **A child is never checked.** A resource manager runs `ValidateAsync` on the resources of the model it receives. A
    provider's plan returns children (§7.1), and no code validates them. The workload that the web provider plans
    never meets the workload's rules. **[Likely]** The workload it builds today passes every one of them, so nothing
    wrong gets through yet.
18. **Two more properties can change through the API, and the platforms do not treat them alike.** A volume lists
    `capacityBytes` and a workload lists `replicas` (§6.1). In pull request 39 of `cohesion-platforms`, the Docker
    volume provider never sends a capacity to the engine, so a change there succeeds and does nothing. **[Likely]** On
    Kubernetes a claim can only grow, and only where its storage class allows it. **[Likely]** After a volume is grown
    through the API, the next deploy asks Kubernetes for the smaller size the code declares, and Kubernetes refuses to
    shrink a claim. Your rule of 2026-11-19 for that case, "Deploy passes, keeps 100Gi, flags it", has no code (§8.4).

---

## 1. Your answers, and what each one decided

December comes first, because it is the model this document states. November's answers follow: the ones that stand, in
your words, and a pointer to the ones December replaced. The full record of November, with every card's text and my
reading of each answer, is §1 of the archived text.

A card's label in quotation marks is the option you tapped. Times are UTC.

### 1.1 December: 2026-12-05 to 2026-12-08

**Why the model changed.** On 2026-12-05 you wrote: "So I decided to write the fabric abstraction myself as I feel you
weren't really getting what I wanted." And why: "the earlier abstraction layers made it hard to tell where a
declaration ended, where desired state began, and which package owned the behavior. I want each component to earn its
place. I'm comfortable duplicating a small piece in Application and ResourceManager when their responsibilities differ
and sharing it would blur the boundary."

Two things follow, and both are my reading. This document follows your code and no longer the other way round. And a
proposal here adds a type or a layer only when a caller needs it.

| When | Your words | What it decided | Where |
| --- | --- | --- | --- |
| 12-06 17:36 | "Ok go ahead with it" | The build creates each resource's definition, and the resource type names it. You had asked to see the code first, and this answered the scaffold | §4, §6.1 |
| 12-07 01:39 | "Ok perfect! In that case, let's switch to name and remove the GUID all together and switch to unique names" | Tenant and application ids are names. Their GUIDs are gone, and a name is unique | §4.1 |
| 12-07 01:49 | "Ok let's go ahead with the split using name only" | Ids are split by scope: a tenant id, an application id, and a resource id of category and name | §4.1 |
| 12-07 10:45 | "Ok great! With that done let's revisit making the code below possible" | A role declared on one statement is used by variable in a later one: the typed reference | §11.2 |
| 12-07 12:10 | "Ok let's go with your recommendation and scaffold out the code" | A change through the API: the type lists what may change, a resource can switch it off, a change carries the changed properties only, and verbs that are not state stay verbs | §6.1 |
| 12-07 13:02 | "Ok I like this design! Let's go ahead and implement it" | That design, built | §6.1 |
| 12-07 13:48 | "One thing I want is to default the serialization to JSON. However I want the JSON serialization to be hidden internally. Originally we were exposing a lot of `System.Text.Json` types which I did not like." | JSON is the default and no public signature names a System.Text.Json type | §4.2 |
| 12-07 13:48 | "I plan to have an abstraction where developers bring their own identity provider" | The identity provider | §10.6 |
| 12-07 13:48 | "I plan to implement the identity model on top of Kubernetes's built in Access Control. This won't be the case for every platform" | The Kubernetes mapping is one provider's, and the contract does not assume it | §10.6 |
| 12-07 13:48 | "We need to change `Assimalign.Cohesion.Fabric.Hosting` to `Assimalign.Cohesion.Fabric.Application.Hosting` as we will be creating `Assimalign.Cohesion.Fabric.ResourceManager.Hosting`" | The rename | §12.2 |
| 12-07 13:48 | "Once we address these remaining pieces let's update/realign the original Application Model Resource Provider docs, then correct any code that isn't aligned with the new design." | The order: the design pieces, then this document, then the code | |
| 12-07 14:37 | "I've added my answers and signed off on the Resource Manager design" | Eight answers, below | §5, §7 |
| 12-07 14:44 | "I created a three tier dependency hierarchy that I thought was clean `libraries -> resources -> farbic`" | The order of the roots | §12.1 |
| 12-07 14:48 | Card: "Fabric on top, limited" | Only the resource manager side of fabric references resources, and nothing under `resources/` references fabric | §12.1 |
| 12-07 15:55 | Card: "ResourceManagerHost" | The host type's name. A type named `ResourceManager` does not compile from an area's namespace | §5.1 |
| 12-07 16:32 | "Identity questions answered" | Ten answers, below | §10 |
| 12-07 17:13 | "Ok I've answered all the serialization decisions and agree with the identity design for row 6 and 5" | Serialization, below, and the last two identity rows | §4.2, §10.6 |
| 12-07 17:17 | Card: "Fabric's own reader and writer" | A type writes through fabric's writer and reads through fabric's reader, so a second format needs no change to a type | §4.2 |
| 12-07 17:30 | "Answered the four rows" | The reader and the writer as sketched | §4.2 |
| 12-07 17:32 | Card: "Keep Application" | The AppHost's host type keeps its name after the rename | §11.1 |
| 12-07 17:36 | "Ok perfect! Once done can you start applying the changes to my local branch so I can start reviewing everything" | The design is applied to your working tree, uncommitted | The status block |
| 12-07 17:53 | Card: "Rewrite everything" | This revision | |
| 12-07 17:55 | "The tenant replaces environment btw" | The tenant | §4.3 |
| 12-07 17:56 | "resource manager should serve exactly one tenant" | One resource manager, one tenant | §4.3 |
| 12-07 18:08 | "1. Yes go ahead and delete", "2. Yea go ahead and rename and bring them back under Core. After you can delete the `_old` folder", "3. You can do it" | `fabric/Actions` and the platform registry file are deleted, and I make the three edits to the playground's `Program.cs`. By my reading of the second line, the two project files under `fabric/_old` that clash by name are renamed, and `_old` is deleted afterwards | §12.2 |
| 12-07 18:12 | "I feel a tenant is a hard boundary. Application is where there may be variation and represent separation like subscriptions do in Azure" | A tenant is a hard boundary, and the application is the unit of separation inside it | §4.3 |
| 12-07 19:46 | "I copied the large markdown but put it in the `docs/` folder though. Go ahead and delete fabric/_old and remove its entries from the fabric solution file" | This document lives under `docs/programs/`. `fabric/_old` and its entries in the fabric solution file are removed | §12.2 |
| 12-07 21:05 | "regenerate docs/DEPENDENCIES.md" | The dependency graph is generated again from the project files | §12.5 |
| 12-07 21:44 | "Fabric.Platforms should move under fabric/Core/. As for the shared host that is fine. In regards to the _playground we can delete that." | `Fabric.Platforms` is a Core project, and the exemption that let Core reference it elsewhere is removed. The resource manager's hosting project may use the shared host. The playground is deleted, and its exemption with it | §12.2, §12.3 |
| 12-07 21:44 | "Let's finish this up so we can open a pull request and merge this into main then begin the cohesion-platforms work to start implementing the Kubernetes and Docker functionality" | The branch is finished for a pull request into main. The platform packages come next | §12.5, §13 |
| 12-07 21:51 | "Try deleting again" | By my reading, the folder `fabric/_playground` and its entries in the fabric solution file | §12.2 |
| 12-07 21:51 | "Go ahead with rewriting the fabric rule document and README" | `.claude/rules/fabric.md` and `fabric/README.md` are rewritten onto this model | §12.4 |
| 12-07 21:52 | "Once done you can go ahead and commit everything on feature/fabric-runtime, push it and open the pull request" | One commit carries everything applied, and the pull request into main is opened on it | The status block |
| 12-07 23:05 | "Yes for item 1" | Item 1 was my question whether `global.json` and the target framework go back to .NET 10 on this branch, so that .NET 11 gets its own pull request. They do | §12.5 |
| 12-07 23:06 | "Delete it InProcess but we will need to reimplement at a later date" | `fabric/InProcess` is deleted. A local platform is written again later | §12.2, §13 |
| 12-08 11:06 | "why are the resources in Workloads, Networking, and Storage different than how we defined the Web Resource? They don't seem to create their definitions?" | The question behind the port. My answer: history, not design. The Web resource was the worked example each time a piece was decided, and the three areas were carried over from the earlier build and only made to compile | §4.4 |
| 12-08 11:08 | "Let's do inside the current pull request" | The three areas take the shape of the Web resource in this pull request, not in a later one | §4.4 |
| 12-08 11:22 | "Yes to all three items" | The items were my three questions: whether an AppHost also runs the checks before it deploys, whether a workload's properties are flat like the Web resource's, and which properties may change through the API, where I had named a volume's capacity and a workload's replica count. All three are yes. The merge of the two workload types, and the list of exactly those two properties, are my reading (§15.2) | §4.4, §6.1, §11.2 |
| 12-08 11:41 | "Yea I agree with that" | To my question whether the resource manager puts the resource id on each diagnostic of a deploy. It does | §5.4 |
| 12-08 14:43 | "Do we still need `Assimalign.Cohesion.Fabric.Storage.Application`?" | A question. My answer was no, and the project is removed. You have not answered, so the removal is mine (§15.2) | §12.2 |
| 12-08 14:43 | "ResourceId helpers should be created as a static type extension method." | Rule 1. Your example was `GetWebAppId` inside `extension(ResourceId)` | §12.7 |
| 12-08 14:43 | "ResourceCategory should be defined as a static typed static extension member." | Rule 2. Your example was `WebApp` inside `extension(ResourceCategory)` | §12.7 |
| 12-08 14:43 | "Use the following pattern when defining resource extension members for programs" | Rule 3. Your example was `builder.Web`, a property that returns `ProgramResourceBuilder<WebResource, WebResourceProperties>` | §12.7 |
| 12-08 14:43 | "For `Assimalign.Cohesion.Fabric.<Area>.ResourceManager` the output assembly should be inverted to `Assimalign.Cohesion.Fabric.ResourceManager.<Area>`. This will make the import cleaner" | Rule 4 | §12.2, §12.7 |
| 12-08 15:01 | Card: "Rename folders and projects too" | The folder, the project file, the assembly, the root namespace and the package all take the inverted name. I had asked because the build reads a project's file name as its assembly name in three places | §12.2 |
| 12-08 16:05 | "Shorten the prefix" | I had asked whether the category names keep the area in front. Five members and their ID helpers were renamed to the type alone (`Volume`, `Gateway`, `Exposure`, `EgressGateway`, `EgressRule`). You reversed this at 16:38 | §12.7 |
| 12-08 16:05 | "In my opinion if there is a scenario where Workloads can be used outside of the Programs dependency then keep it separate. Otherwise it can be combined. I'll default to your recommendation." | Workloads keeps its own section. The scenario exists: a workload declared from an image has no program. Its project method is renamed `AddProject` | §12.7 |
| 12-08 16:05 | "I'm fin retiring it, but won't we need a part of it where it code gens project path that is used for Programs? If so should we not retarget it." | On the fabric analyzer project. Nothing generated a project type then. The project is the home of that generator, which was built on 2026-12-08, and its four diagnostics, which matched no type that exists, left in the same change. The placement is mine (§15.2) | §11.2 |
| 12-08 16:05 | "Yes" | To my question whether the backfill of the rule gaps starts, with the defects first | §12.4 |
| 12-08 16:08 | Card: "The project's SDK says it" | How a program project says which resource it backs. A project built with the Web SDK is a Web program, and the AppHost build reads that from each project it references. The options you passed over: the AppHost's reference says it, and any project fits any program | §11.2 |
| 12-08 16:33 | "They can stay" | To my question whether `WebApp` and the three Identity names (`Identity`, `IdentityRoleDefinition`, `IdentityRoleAssignment`) also lose their area. Two minutes later you asked to see the code | §12.7 |
| 12-08 16:38 | "Oh I see. Actually I want to revert my original decision to Shorten the prefix. They should all be prefixed" | After seeing your four names beside the five short ones. Every category member and its ID helper carries the area in front again: `StorageVolume`, `NetworkingGateway`, `NetworkingExposure`, `NetworkingEgressGateway`, `NetworkingEgressRule` | §12.7 |
| 12-08 19:08 | "The five generator names are fine" | The names and the placement of the generator of project types are yours: the SDK property, the form of `Path`, the class `Projects` and its underscore, the package that carries the build step, and the Web SDK as the only SDK that marks a project today | §11.2, §12.6 |
| 12-08 19:08 | "I have want both the SDK build target that the AppHost calls and the CI option. The AppHost can be the default, but there is definitly a case where I can see a company want to build and push the individual containers to their own registry and just have the AppHost only publish the manifest to the resource manager." | Who turns a project into an image. Both paths exist, and the build target the AppHost calls is the default. Neither is built. How an AppHost learns the references of images a pipeline pushed is open | §11.5 |

Your message of 18:12 went on: "The reason I moved away from environment is cause as an enterprise I may have multiple
PROD environments that represents specific boundaries. A good example is having a tenant PROD tenant that separates
your internal and external application. Something that is employee facing vs client facing. They both make up the PROD
environment but they need hard separation"

**The resource manager design, eight answers** (2026-12-07):

| # | The question | Your answer |
| --- | --- | --- |
| 1 | The host type's name | "ResourceManager", then the card "ResourceManagerHost" once the first failed to compile |
| 2 | Deploy, read, change and act on one interface. The host and HTTP client both implement it | "Yes" |
| 3 | A web resource runs through a workload that its plan returns as a child | "Agreed" |
| 4 | One platform per resource manager | "Yes" |
| 5 | The store as a seam | "Agreed" |
| 6 | An abstract identity provider with one apply per identity resource, a remove and an access check | "Agreed" |
| 7 | Both Actions projects go, and verbs move to the resource manager contracts | "Yes" |
| 8 | The listener and the database inside `Fabric.ResourceManager.Hosting` | "Yes, but they should be private references with a facade design pattern". You took it back within minutes, and the card "Fabric on top, limited" made it final the same hour |

**The identity design, ten answers** (2026-12-07). Rows 1, 2, 3, 4, 5, 7, 9 and 10 are "Agreed": the Kubernetes
mapping, one permission format, the credential, the right to deploy from the platform, the access interface with
`AsCaller`, role ids, a scope inside the application for now, and verbs on the client interface. On row 6, a
workload's identity through one field, you wrote "I want to see the code first before I actually agree", and agreed
after seeing it. On row 8 you wrote: "RoleValue was suppose to be a specific dot notation value. For example
`User.Read`".

**Serialization, fourteen answers** (2026-12-07). On row 1, whether JSON is the only format, you wrote: "I plan to
allow XML in the future". Rows 2 to 10 are "Agreed", and rows 11 to 14 are "Agree with your pick".

### 1.2 November: what stands

| When | Your words | What it decided | Where it is now |
| --- | --- | --- | --- |
| 11-18 | "At first glance I don't know what comes first and what APIs belong to which section such as networking or workloads and what platform they apply to." | Sections: the first word after the builder names the area or the platform | §11.2, §11.4 |
| 11-18 | "a declarative coding design where Workloads are predefined for given resource" | An area's resource type predefines its workload | §7.1, §7.10 |
| 11-18 | "If a developer wants more control on how the workload for a given resource is deployed we can expose an escape hatch." | The escape hatches | §7.3 |
| 11-19 | "a deployment should override what was done via a PATCH request" | The deploy rule | §6.1 |
| 11-19 | Card: "Deploy passes, keeps 100Gi, flags it" | A volume grown through the API stays grown | §8.4 |
| 11-20 | Card: "New roles under new names" | Nobody redefines a predefined role | §10.6 |
| 11-21 | "I'll go with all the recommendations you suggested" | The roles design | §10.6 |
| 11-21 | "Yes keep one document." | The resource manager keeps the last deployed document | §5.3, §6.1 |
| 11-21 | Card: "Yes: 29, 35 and 38" | What a deploy leaves alone, with the hold; what may be changed through the API | §6.1, §15.3 |
| 11-22 | Card: "Tell them nothing" | Nobody is told that a deploy will undo a change | §6.1 |
| 11-22 | Card: "Approve seven, rewrite the store part" | How a resource manager is installed, one per environment, one namespace per application, the stock image | §9.3, §10.6 |
| 11-22 to 11-24 | Nine answers on IdentityHub's database | §8.2 has each with its words | §8 |
| 11-23 | Card: "References set the order" | The order of a deploy | §5.1, §6.2 |
| 11-24 | "As a side note, defer any decisions. Let's not get ahead of ourselves before we even have at least a basic provisioning with the ResourceManager and AppHost." | An open point is not a question to you | The status block, §13 |
| 11-24 | "My reasoning was in regards to being able to run logic in the callback, which I foresee as a need eventually" | The callback | §11.2 |
| 11-24 | "I'm actually still fine with telling them nothing in what actually changed. Like I said before the code is the source of truth. If someone deploys and it override a change someone else made via an API then that is expected." | The deploy rule, again | §6.1 |
| 11-24 | "I'm going ahead and approving the V2 design." | The approval. The build began, and your own rewrite followed on 2026-12-05 | |

Three answers to the first version of this design also stand, in my words for them: a platform's error reaches the
caller as data (§5.4), platforms are not mixed (§7.2), and a provider is a compile-time reference because a developer
already knows what an application needs (§7.2).

### 1.3 November: what December replaced

§3.2 lists each piece with what replaced it, and §15.4 lists them as decisions. Your words for those are in the
archived text. None of them is quoted here, because a quotation beside a model it was not said about misleads.

---

## 2. The whole shape

```mermaid
flowchart TB
    subgraph dev["Developer repository"]
        AH["AppHost program<br/>ApplicationBuilder.Create(tenant, application, runner)"]
        WEB["Web program<br/>plain Program.cs"]
    end
    AH -->|"Build()"| M["ResourceModel<br/>one application: resources, references, bindings"]
    M -->|"runner calls DeployAsync(model)"| CL
    subgraph rm["Resource manager: one host, one tenant, one platform"]
        CL["IResourceManagerClient<br/>deploy, read, change, verb"]
        AC["Access check<br/>the identity provider"]
        APP["One state per application<br/>validate, plan, order, apply, release"]
        ST[("Store<br/>last deployed model, revision, outputs")]
        PR["Area providers<br/>Web, Identity"]
        PL["Platform providers<br/>workloads, volumes, networking,<br/>and the platform's own categories"]
    end
    CL --> AC
    CL --> APP
    APP --> ST
    APP --> PR
    PR -->|"children"| APP
    APP --> PL
    PL -->|"apply and observe"| PLAT["Platform<br/>for example Kubernetes"]
    PLAT --> W["storefront workload"]
```

A deploy in one paragraph: the AppHost builds a model of one application and its runner hands the model to a resource
manager. The resource manager keeps the resources of its platform, validates every one, asks each category's provider
for a plan, applies them in the order their references set, releases what the last deployed model declared and this
one does not, stores the model and raises the revision (§5.1).

| Layer | Project | Holds | Code |
| --- | --- | --- | --- |
| The model | `fabric/Core/Assimalign.Cohesion.Fabric` | Names, ids and the address; `Resource` and its properties; definitions, references and bindings; the model and its builder; validation; the serializer | In the branch. The serializer is applied |
| The AppHost | `Fabric.Application` and `Fabric.Application.Hosting`, which was `Fabric.Hosting` until 2026-12-07 | `IApplicationRunner`; `ApplicationBuilder`, `Application` | In the branch. The rename is applied |
| Programs | `Fabric.Programs` | `ProgramResource`, `IProgramProject<TResource>`, `AddProject<TProject>` | In the branch |
| An area's model | `fabric/<Area>/Assimalign.Cohesion.Fabric.<Area>` | The area's resource types, its categories and resource ID helpers (§12.7), and the section an AppHost writes: `builder.Web`, `builder.Identity`, `builder.Workloads`, `builder.Networking`, `builder.Storage` | In the branch |
| Resource manager contracts | `Fabric.ResourceManager` | The provider, the platform, the client, the plan, the access check, verbs | The provider and the change request are in the branch. The rest is applied |
| Resource manager host | `Fabric.ResourceManager.Hosting` | `ResourceManagerBuilder`, `ResourceManagerHost`, the deploy loop, the store | Applied |
| An area's provider | `fabric/<Area>/Assimalign.Cohesion.Fabric.ResourceManager.<Area>` | What turns the area's resource into children and outputs | Web and Identity: applied. Workloads and Storage: an abstract base each, in the branch. Networking: not built |
| The platform | `Fabric.Platforms`, and one package per platform in `cohesion-platforms` | `PlatformName`, `IPlatformResource`, `SelectPlatform`. A platform package brings the providers for workloads, volumes and networking, and the platform's own resource types | `Fabric.Platforms` is in the branch. No platform package is built |
| The areas themselves | `resources/<Area>/` | The runtime a deployed program composes. Unchanged by this design | Exists |

**The order of the three roots is decided** (2026-12-07, §1): libraries, then resources, then fabric. Only the
resource manager side of fabric, `Fabric.ResourceManager.Hosting` and each `Fabric.ResourceManager.<Area>`, may
reference a resource area. Nothing under `resources/` references fabric. §12 has the build rules, and what they do not
say yet.

**What an AppHost author writes.** One statement per resource, starting at the section that owns its type. This is the
playground's AppHost as it last ran, shortened. The playground itself is removed (§12.2):

```csharp
var builder = ApplicationBuilder.Create("tenant", "storefront", runner);

var reader = builder.Identity.AddRoleDefinition("storefront-reader", (context, resource) =>
{
    resource.Properties.Permissions.Add(new RoleDefinitionPermission { Value = "cohesion.web/app/read" });
});

builder.Web.AddProject<Projects.PlaygroundWeb>("storefront", (context, resource) =>
{
    resource.Properties.Cors.AllowedOrigins.Add("https://example.test");
    resource.WithIdentity("storefront-operations").AddRoleAssignment(reader, resource.Id);
});

await using var app = builder.Build();
await app.RunAsync();
```

The web resource says nothing about ports, replicas or probes. Its provider plans a workload as its child, and the
platform's workload provider runs it (§7.1).

---

## 3. What v2 removes

### 3.1 Removed with v1, and still removed

You said removing pieces is fine if it makes the design simpler. These went with v1, and nothing replaces them one to
one:

| Removed | Why it can go | What covers the need |
| --- | --- | --- |
| The gateway program, `ApplicationGateway.CreateBuilder`, `Sdk.Gateway` | Orchestration moves into a resource manager | An AppHost builds a model, and its runner hands it to a resource manager |
| `ApplicationModel.Definition`, `ApplicationModel.Gateway`, the gateway store | The model is the contract, and the resource manager's store is the state | The fabric types and the store (§5.3) |
| The per-program opt-in, `builder.Services.AddResource(name, r => r.UseInProcess().UseDocker()…)` | A program should not know where it runs | Nothing yet. What a running program learns from its resource manager is the agent, which is open (§5.5) |
| The 18 `<Area>.Hosting.ApplicationModel` packages | Their job, turning settings into actions and publishing a manifest, is gone | Two fabric projects per area: `Fabric.<Area>` and `Fabric.ResourceManager.<Area>` |
| The platform instance halves (`Hosting.Docker`, `Hosting.Kubernetes`) | A program carries no platform package | Open with the agent (§5.5). They are still on the main branch of `cohesion-platforms` (§0) |
| Instance-published action manifests and stateful action snapshots | They are a second desired-state channel | A property changes through `ChangeAsync`, and a verb is listed by its provider (§6.1, §7.1) |
| Parent and child gateways | One resource manager per tenant | Nothing |
| COHRES003 | Its subject, the Gateway assemblies, is gone | §12 |

### 3.2 Removed from the November text by the December model

| Removed | Decided or mine | What covers the need |
| --- | --- | --- |
| The server-assigned `uid`, and the path as a mere address | Decided 2026-12-07: ids are name paths | The address is the identity (§4.1) |
| The envelope's `type`, `apiVersion`, `metadata` and `status` | Decided with the document format, 2026-12-07 | A resource in a document is its `id` and its `properties` (§4.2). State and outputs are in the store (§5.3) |
| `resources/ResourceManager/`, and `<Area>.ResourceProvider` under `resources/` | Decided 2026-12-07 with the order of the roots | `Fabric.ResourceManager.Hosting` and `Fabric.ResourceManager.<Area>` |
| The provider contract with `Manifest`, `Validate`, `Plan` and `InvokeActionAsync` | Decided: your `IResourceManagerProvider` stays as you wrote it | Three operations and a category (§7.1) |
| `FabricPlatform`, `IFabricPlatformBuilder`, `IWorkloadDriver<TExtension>`, capabilities | Decided 2026-12-07: one platform per resource manager | A platform is a name and its providers (§7.2) |
| Declarations, the object overload `new() { ... }`, `FabricResource`, `FabricRef`, `FabricValue<T>` | Decided: you wrote resources as classes with properties | `Resource<TProperties>`, `ResourceValue<T>`, `ResourceReference<TResource>` (§4.2, §11) |
| Property-writing actions, and both Actions projects | Decided 2026-12-07 | A writable list on the type and `ChangeAsync`; verbs stay, through `IResourceActionProvider` (§6.1) |
| IdentityHub embedded in the resource manager, with an authorization index | Decided 2026-12-07: a developer brings an identity provider | `IdentityProvider` (§10.6) |
| The management routes and the SQL tables as the contract | Decided: one client interface implemented by the host and the HTTP client | `IResourceManagerClient` (§5.2). The listener is built. The client takes a root HTTP address and a tenant in `ResourceManagerClient.Create(address, tenant, credential)`. The database is not built |
| Environments | Decided 2026-12-07: "The tenant replaces environment btw" | The tenant (§4.3) |
| The AppHost's list of target platforms, and one view per platform | Mine | `SelectPlatform` in the resource manager (§7.4) |
| Groups between the environment and the application | Mine | Scopes (§10) |

Kept as rules for the platform packages, when they are written: a program is never PID 1, and workloads outlive their
resource manager.

---

## 4. The resource model

### 4.1 Address and identity

```
tenants/{tenant}                                                                     tenant: one resource manager, one platform
tenants/{tenant}/applications/{app}                                                  application: what a deploy replaces as a whole
tenants/{tenant}/applications/{app}/providers/{namespace}/{type}/resources/{name}    resource
```

- **The address is the identity.** You decided on 2026-12-07 that tenant and application ids are name paths, with no
  GUID, and that names are unique (§1). Nothing assigns an id. Where a platform needs an opaque one, it is derived
  from the address: `IdentityId.FromResource(address)` gives an identity the same GUID on every deploy.
- **A category is a namespace and a type**, written `cohesion.web/app`. The namespace is lowercase with dots, and the
  type is camelCase: `cohesion.identity/roleDefinition`, `kubernetes.gatewayapi/httpRoute`. A platform's own types use
  the platform's namespace. The namespace `tenants` is refused.
- **A name** is 1 to 63 lowercase letters, digits or hyphens. It starts with a letter and does not end with a hyphen.
- **What it costs.** A resource that is deleted and created again under the same name is the same resource to
  everything that points at it: a role assignment scoped to the old one applies to the new one. A rename is a delete
  and a create. November's text avoided both with a server-assigned `uid`, and this design gives that up for ids a
  person can read and a second resource manager can compute.

| Type | Written as | Example |
| --- | --- | --- |
| `TenantName`, `ApplicationName`, `ResourceName` | The name | `storefront` |
| `TenantId` | `tenants/{tenant}` | `tenants/acme-prod` |
| `ApplicationId` | `tenants/{tenant}/applications/{app}` | `tenants/acme-prod/applications/storefront` |
| `ResourceCategory` | `{namespace}/{type}` | `cohesion.web/app` |
| `ResourceId` | `{namespace}/{type}/{name}`: unique inside its application | `cohesion.web/app/storefront` |
| `ResourceAddress` | `{application}/providers/{category}/resources/{name}` | `tenants/acme-prod/applications/storefront/providers/cohesion.web/app/resources/storefront` |

**A child has no entry in the document.** A resource's provider may plan children (§7.1). A child is an ordinary
resource of its own category, such as the `cohesion.workloads/workload` that runs a web resource, and the resource
manager keeps it in its state under the resource that planned it (§5.3). November's dotted names for private children
are gone.

### 4.2 The document

One application is one document: its id, then its resources. This is the storefront as the applied serializer writes
it in its tests, formatted for reading. The serializer writes one line.

```json
{
  "application": "tenants/playground/applications/storefront",
  "resources": [
    {
      "id": "cohesion.identity/roleDefinition/storefront-reader",
      "properties": {
        "roleValue": "Storefront.Read",
        "permissions": [
          { "name": "read", "value": "cohesion.web/app/read" },
          { "name": "write", "value": "cohesion.web/app/write" }
        ]
      }
    },
    {
      "id": "cohesion.web/app/storefront",
      "dependsOn": [ "cohesion.identity/identity/storefront-operations" ],
      "bindings": [ { "resource": "cohesion.identity/identity/storefront-operations" } ],
      "properties": {
        "cors": { "allowedOrigins": [ "https://example.test", "https://admin.example.test" ] },
        "upstreamUrl": "https://catalog.example.test",
        "program": { "projectPath": "src/Storefront/Storefront.csproj", "assemblyName": "Storefront" }
      }
    },
    {
      "id": "cohesion.identity/identity/storefront-operations",
      "bindings": [
        { "resource": "cohesion.identity/roleAssignment/storefront-operations-storefront-reader", "order": "ownerFirst" }
      ],
      "properties": { "description": "Runs the storefront." }
    },
    {
      "id": "cohesion.identity/roleAssignment/storefront-operations-storefront-reader",
      "dependsOn": [
        "cohesion.identity/roleDefinition/storefront-reader",
        "cohesion.identity/identity/storefront-operations"
      ],
      "properties": {
        "identityResourceId": "cohesion.identity/identity/storefront-operations",
        "roleId": "cohesion.identity/roleDefinition/storefront-reader",
        "scopeId": "cohesion.web/app/storefront"
      }
    }
  ]
}
```

The rules behind it. You decided them in the serialization design on 2026-12-07 (§1), except where a line says it is
mine.

- **JSON is the default, and it is hidden.** `ResourceModelSerializer.Default` writes and reads this document. No
  public signature of the model names a System.Text.Json type. You plan to allow XML later, so a type never writes
  JSON: it writes through fabric's own `ResourceModelWriter` and reads through `ResourceModelReader`. §0 says where
  System.Text.Json is still public today.
- **A type reads and writes its own properties.** `Resource.WriteProperties(ResourceModelWriter)` writes them. A
  static `Read(ResourceAddress, ResourceModelReader)` from `IResourceReadable<TSelf>` reads them. Nothing is
  reflected, which NativeAOT requires. The Web resource takes 23 lines to read and 16 to write.
- **The reader finds the type by its category.** A resource manager registers each type it can read with
  `AddResourceType<TResource>()`. A second registration for one category throws. A resource entry carries no type
  field and no name field: both are read from the `id`.
- **Unknown fields are fatal.** A property that no code read is an error that names it:
  `The property 'entryPoint' at '$.resources[0].properties.program' was never read.` Every content error is a
  `System.IO.InvalidDataException` that names the field, the category or the id.
- **Names are camelCase and enums travel as names.**
- **What is written:** `id`, `properties`, `dependsOn` when it is not empty, `bindings` when the resource has any, and
  `allowStateChange` when it is false.
- **What is not written:** the writable list, because it comes from the type; and ids computed from an address, such
  as an identity's principal id, because the reader computes them again. An `identityId` added by hand is refused as
  an unknown field.
- **A value or a reference.** A `ResourceValue<T>` that holds a literal is the plain value. One that points at another
  resource's output is an object with the full address and the output's name. One rule covers a reference inside the
  application and one that leaves it:

  ```json
  { "$ref": "tenants/playground/applications/catalog/providers/cohesion.web/app/resources/catalog-api", "output": "url" }
  ```

- **A binding travels as the id of the resource it points to,** with `order` only when the owner comes first. A
  binding read from a document is a record of the link: its build step never runs again.
- **Checks on read:** every `dependsOn` id must be in the document, a duplicate id is refused, a duplicate property is
  refused, and a `Read` that returns a resource with another id is refused.
- **Mine: a platform resource does not write its platform.** `IPlatformResource` lives in `Fabric.Platforms`, which
  the root project may not reference, and the type that is read back already knows its platform.

**What the document does not hold.** It has no version (§7.7). It has no state: whether a resource is ready, and its
outputs, are in the resource manager's store (§5.3). It has no record of who deployed it or when.

**A type that travels must live in a library both sides reference.** The playground's two Kubernetes types were
declared inside the AppHost program, so no resource manager in another process could have read them. An area's package
is already laid out the right way.

### 4.3 The tenant

This is decided, in your words of 2026-12-07:

- "The tenant replaces environment btw"
- "resource manager should serve exactly one tenant"
- "I feel a tenant is a hard boundary. Application is where there may be variation and represent separation like
  subscriptions do in Azure"
- "The reason I moved away from environment is cause as an enterprise I may have multiple PROD environments that
  represents specific boundaries. A good example is having a tenant PROD tenant that separates your internal and
  external application. Something that is employee facing vs client facing. They both make up the PROD environment but
  they need hard separation"

So a tenant is the top of every address and a hard boundary. One resource manager serves it, and that resource manager
binds one platform (§7.2). An environment such as PROD is not in the model: it may be made of several tenants, for
example one for employee-facing applications and one for client-facing ones. Inside a tenant the application is the
unit of separation, as a subscription is in Azure.

The November text already had two of these rules under another word: "one RM serves one environment", and "No resource
crosses environments".

**Mine, not confirmed:**

- **Dev and prod are different tenants,** so different resource managers. The same AppHost deploys to any of them.
  Only the tenant name and the resource manager it reaches differ.
- **"PROD" survives as the host environment name.** A program in your internal tenant and one in your external tenant
  both run with `COHESION_ENVIRONMENT` set to `Production`. The name is a setting of the program and is in no address.
- **A tenant carries nothing but its name.** November's environment carried the platform, the policy for escape
  hatches, where each class of resource runs, what each size means, and parameter values. One resource manager is one
  tenant on one platform, so all of that is the resource manager's own configuration, written where it is built (§9).
  Placement, sizes and hatch policy stay open, as they were in November.
- **A reference to another tenant is refused at deploy.** A boundary that values can cross is not a hard one, and
  nothing designs one resource manager reading from another.
- **An application takes a grant on the whole of it,** as a subscription does. Today a role assignment's scope is a
  resource id, which can only name a resource inside the application (§10.3).
- **A local run is a tenant like any other:** the AppHost builds a resource manager in its own process and deploys to
  it, as the playground did (§11.3).

**Where the code stands.** All **[Certain]**, read in the branch and in the applied changes.

- **A resource manager checks no tenant.** The host keeps one state per `ApplicationId`, which holds the tenant and
  the application. Two models with different tenants get two states, with no error. No test covers it.
- **The model allows a reference across tenants.** `WebResource.ReferenceUrl(tenant, application)` builds one.
  `context.Require<TResource>(tenant, application, id)` looks a resource up in the remote models by tenant and
  application, and nothing checks that the tenant is the model's own.
- **No reference that leaves the application is resolved.** A provider sees the outputs of its own application only. A
  reference to another application's output, in the same tenant or not, is written into the document and never given a
  value.
- **"Environment" in compiled code means only the host environment name:** `COHESION_ENVIRONMENT`, then
  `DOTNET_ENVIRONMENT`, then `Production`. `ApplicationContext` and `ResourceManagerContext` read it, and nothing in
  fabric uses it. It is unrelated to a tenant.

### 4.4 The shape every resource type has

Decided on 2026-12-08 (§1.1). Until then only the Web and Identity types had this shape. The types of Workloads,
Networking and Storage were carried over from the earlier build: their state was in constructor arguments and a
`Spec`, their rules were exceptions, and they had no definition of their own and no code to read or write them. Every
type now has the same four parts:

- **A constructor that takes only the name.** Everything else is set on `Properties`, in the AppHost's callback or by
  `Read`.
- **A properties class that holds all of its state.** The type derives from `Resource<TProperties>`.
- **Code that writes and reads it** (§4.2): `WriteProperties`, and `Read` from `IResourceReadable<TSelf>`.
- **Its own definition, where the type has a rule or a property that may change.** The type returns it from
  `CreateDefinition`. Its `ValidateAsync` reports each broken rule as a diagnostic with a code and the path of the
  property (§5.4), and its `Writable` list names what may change through the API (§6.1).

| Type | Category | Properties | Rules | May change through the API |
| --- | --- | --- | --- | --- |
| `WebResource` | `cohesion.web/app` | `Cors`, `UpstreamUrl`, `Program` | 1 | `cors` |
| `WorkloadResource` | `cohesion.workloads/workload` | `Image`, `Program`, `Tier`, `Replicas`, `Ports`, `Settings`, `Stateful`, `OneShot`, `Mounts`, `Readiness`, `Identity` | 7 | `replicas` |
| `VolumeResource` | `cohesion.storage/volume` | `CapacityBytes`, `AccessMode`, `Reclaim` | 3 | `capacityBytes` |
| `GatewayResource` | `cohesion.networking/gateway` | `Listeners`, by name | 4 | Nothing |
| `EgressGatewayResource` | `cohesion.networking/egressGateway` | None | None, and no definition of its own | Nothing |
| `ExposureResource` | `cohesion.networking/exposure` | `Target`, `Ports`, `Visibility`, `Gateway`, `Host`, `Path`, `StripPrefix` | 10 | Nothing |
| `EgressRuleResource` | `cohesion.networking/egressRule` | `From`, `Through`, `Host`, `Port` | 5 | Nothing |

A rule in this table is one diagnostic code, such as `WorkloadStatefulReplicasInvalid` at `replicas` or
`NetworkingGatewayListenerDuplicate` at `listeners.https`. The three identity types already had properties and code to
read and write them, and only the role definition has a definition of its own (§10.2).

**One workload type. The merge is mine.** A workload was two types: `WorkloadResource` for an image and
`ProgramWorkloadResource` for a project, behind `IWorkloadResource`, with the fields they shared in a `WorkloadSpec`.
You chose flat properties. A resource manager reads one type per category (§4.2), so a second workload type could not
be read back, and flat properties on both would have been the same fields written twice. So `WorkloadResource` has
`Image` and `Program` side by side, and exactly one of them must be set. `ProgramWorkloadResource`,
`IWorkloadResource`, `WorkloadSpec` and `VolumeSpec` are deleted. Code written against them has to change, and pull
request 39 of `cohesion-platforms` is such code (§0).

**What moved, and what it costs.** Every rule that needs only the resource itself moved out of constructors and
AppHost sections into the type's definition. A section keeps the checks that need the whole model: a resource that is
required and missing, a gateway reference that points at a resource of another type, a gateway of another application
that the AppHost was not given, and two routes on one gateway with the same host and path. Those still fail while the
model is built (§7.5). The cost is that a rule no longer fails on the line that breaks it (§0).

**A gateway is named by id.** An exposure and an egress rule held the gateway object. Each now holds a
`NetworkingGatewayReference<TGateway>`: the gateway's resource id and, for a gateway of another application, that
application's id. Mine: a reference that names no application, or the application being built, is local.

**A map is written as an object. Mine.** A gateway's listeners and a workload's settings are keyed by name, and the
document writes each as an object whose property names are the keys. To read one, the reader gained a public method,
`ResourceModelReader.ReadProperties()`, which returns each property with a reader for its value, in the order of the
document. The port added two members to the public API of the root project: this method and
`ResourceDiagnostic.Resource` (§5.4). A role definition writes its permissions the other way, as an array of objects
that each carry a `name` (§4.2). Both forms now exist, and which one a new type uses is not decided.

**[Certain] A copy shares its collections.** A change through the API copies the properties before it applies the
change (§6.1), and the copy is shallow: a list or a map in the copy is the same object as in the original. That is
harmless while a change replaces a whole value, as all three changeable properties do. The first changeable property
that is edited in place needs a deeper copy.

The `properties` object of each type, as the tests write it:

```text
volume       {"capacityBytes":10737418240,"accessMode":"ReadWriteMany","reclaim":"Retain"}

gateway      {"listeners":{"https":{"port":443,"host":"*.example.com"},"http":{"port":80}}}

exposure     {"target":"test/services/api","ports":["http","admin"],
              "gateway":{"resource":"cohesion.networking/gateway/shared",
                         "application":"tenants/tenant/applications/edge"},
              "host":"shop.example.com","path":"/shop","stripPrefix":true}

egressRule   {"from":"test/services/api",
              "through":{"resource":"cohesion.networking/egressGateway/internet"},
              "host":{"$ref":"tenants/tenant/applications/catalog/providers/test/services/resources/api",
                      "output":"dns"},
              "port":443}

workload     {"image":"example.com/jobs:1","replicas":3,"ports":[],"settings":{},
              "stateful":false,"oneShot":true,"mounts":[]}
```

A workload that runs a project has `program` with a project path and an assembly name in place of `image`, and may
have `tier`, `readiness` and `identity`. An egress gateway's properties are an empty object.

---

## 5. The resource manager

### 5.1 What is inside it

```
fabric/Core/
├── Assimalign.Cohesion.Fabric.ResourceManager/           contracts: provider, platform, client, plan, access check, verbs
└── Assimalign.Cohesion.Fabric.ResourceManager.Hosting/   the host: builder, deploy loop, store, listener; later the database
```

**A resource manager is a program composed in code,** like the program of any resource area. This is the playground's,
as it last ran before the playground was removed (§12.2):

```csharp
var builder = ResourceManagerBuilder.Create()
    .AddPlatform(new PlaygroundKubernetes())       // one platform: its providers for workloads and its own categories
    .AddProvider(new WebResourceProvider());       // one provider per area this resource manager serves

builder.AddIdentityProvider(new PlaygroundIdentity());   // the three identity categories, and the access check

ResourceManagerHost host = builder.Build();
```

| Type | What it is | Code |
| --- | --- | --- |
| `ResourceManagerBuilder` | `Create()`, `AddPlatform`, `AddProvider`, `AddResourceType<TResource>()`, `AddAccessProvider`, `Build()` | Applied |
| `ResourceManagerHost` | The host. It is a `Host<ResourceManagerContext>`, and it implements `IResourceManager` and `IResourceManagerClient` | Applied |
| `ResourceManagerContext` | The host's context. Its public surface is the platform | Applied |
| `ResourceManagerApplication` (internal) | The state of one application. The host keeps one per `ApplicationId` | Applied |

Decided on 2026-12-07 (§1): the host type is `ResourceManagerHost`, because a type named `ResourceManager` fails to
compile from every `Assimalign.Cohesion.Fabric.<Area>` namespace; one platform per resource manager; and the listener
and the database live in `Fabric.ResourceManager.Hosting` as private references behind a facade.

**What a deploy does.** The playground's storefront had six resources: a role definition, an identity, a web resource,
a role assignment, a gateway and a route.

1. The AppHost builds the model, and its runner calls `DeployAsync(model)`.
2. The resource manager keeps the resources of its platform: `model.SelectPlatform("kubernetes")` keeps all six
   (§7.4).
3. It orders them by their references. "References set the order" is your decision of 2026-11-23.
4. It validates every definition and asks each category's provider for a plan. One error, or one category without a
   provider, and nothing is applied.
5. It applies in order. The web resource's plan holds one workload, so the platform's workload provider runs first,
   and then the web provider reports the `url`. The identity provider applies the role definition, the identity and
   the assignment in their places.
6. It releases what the last deployed model declared and this one does not, in reverse order.
7. It stores the model as the last deployed one and raises the revision.

The output of that run in the copy outside your tree, where every provider was a mock that printed:

```text
Deploying tenants/tenant/applications/storefront (6 resources):
  [identity] check playground-token cohesion.fabric/application/deploy tenants/tenant/applications/storefront
  [cohesion.workloads/workload] plan cohesion.workloads/workload/storefront (1 port(s), runs as cohesion.identity/identity/storefront-operations)
  [kubernetes.gatewayapi/gateway] plan kubernetes.gatewayapi/gateway/public
  [kubernetes.gatewayapi/httpRoute] plan kubernetes.gatewayapi/httpRoute/storefront-route
  [identity] apply role definition tenants/tenant/applications/storefront/providers/cohesion.identity/roleDefinition/resources/storefront-reader
  [identity] apply identity tenants/tenant/applications/storefront/providers/cohesion.identity/identity/resources/storefront-operations
  [cohesion.workloads/workload] reconcile tenants/tenant/applications/storefront/providers/cohesion.workloads/workload/resources/storefront
  [kubernetes.gatewayapi/gateway] reconcile tenants/tenant/applications/storefront/providers/kubernetes.gatewayapi/gateway/resources/public
  [kubernetes.gatewayapi/httpRoute] reconcile tenants/tenant/applications/storefront/providers/kubernetes.gatewayapi/httpRoute/resources/storefront-route
  [identity] apply role assignment tenants/tenant/applications/storefront/providers/cohesion.identity/roleAssignment/resources/storefront-operations-storefront-reader
Revision: 1
Diagnostics: 0
```

**The listener is built. The database is not built.** Three things are known about them:

- They go into `Fabric.ResourceManager.Hosting` as private references to the Web and Database areas, behind a facade,
  so no Web or Database type shows in the host's public surface. That is your answer on row 8 of the resource manager
  design. The listener uses private `Web.Hosting` and `Web.Routing` references (decided 2026-12-09).
- **[Certain]** Private references alone fail at run time for a package consumer. The package names neither area as a
  dependency and carries none of their assemblies, so the first use of a Web or Database type needs those assemblies.
  Consumers that enable HTTP must supply `Web.Hosting`, `Web.Routing` and their dependencies at run time.
- **[Likely]** The fix is the one every resource area already uses: a framework pair for the resource manager, a Refs
  producer and a Runtime producer, that ships the hidden assemblies. It is not built (§7.8).

**IdentityHub is no longer embedded.** November's resource manager carried its own IdentityHub and an authorization
index. In December a developer brings an identity provider, and the resource manager asks it (§10.6).

**A resource manager never manages itself.** It does not reconcile its own process, its store or its version. §9 has
how one is installed.

### 5.2 How a model and a request reach it

One interface carries a deploy, a read, a change and a verb. The host implements it in process now, and an HTTP client
implements it once the listener exists. Decided on 2026-12-07 (§1).

```csharp
public interface IResourceManagerClient
{
    ValueTask<ResourceDeployResult> DeployAsync(ResourceModel model, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<ResourceApplicationSummary>> GetApplicationsAsync(CancellationToken cancellationToken = default);
    ValueTask<ResourceApplicationResult> GetApplicationAsync(ApplicationId application, CancellationToken cancellationToken = default);
    ValueTask<ResourceReadResult> GetResourceAsync(ResourceAddress resource, CancellationToken cancellationToken = default);
    ValueTask<ResourceChangeResult> ChangeAsync(ResourceChangeRequest request, CancellationToken cancellationToken = default);
    ValueTask<ResourceActionResult> InvokeActionAsync(ResourceActionRequest request, CancellationToken cancellationToken = default);
}

public sealed record ResourceDeployResult(long Revision, IReadOnlyList<ResourceDiagnostic> Diagnostics);
public sealed record ResourceChangeRequest(ResourceAddress Resource, long Revision, IReadOnlyList<ResourcePropertyChange> Changes);
```

- **The AppHost side is a runner.** `IApplicationRunner.RunAsync(ResourceModel, ...)` is the one seam of an AppHost.
  The runner for a resource manager calls `DeployAsync` and prints the revision and the diagnostics.
- **Every call is made as somebody.** `host.AsCaller(credential)` returns a client that asks the access provider
  before each call. Deploy needs `cohesion.fabric/application/deploy` on the application. Application reads
  need `cohesion.fabric/application/read` and the list is filtered by it. Resource reads, changes and verbs
  need `{category}/read`, `{category}/write` or `{category}/actions/{verb}` on the resource (§10.6).
  The playground passed `host.AsCaller("playground-token")`.
- **A change carries the revision the caller read** and the changed properties only (§6.1).
- **[Certain]** The two requests name a resource differently. `ResourceChangeRequest` carries one `ResourceAddress`.
  `ResourceActionRequest` carries a tenant id, an application id and a resource id as three values, and the
  application id already holds the tenant.

**What the four calls leave out.** November's routes also returned a resource's state and outputs, kept a log
of operations and events, and let a caller watch. None of that has a call
today: `GetResourceAsync` returns the resource and its properties, and nothing returns whether it is ready or what its
outputs are. Each comes back when a caller needs it. A user interface is the first such caller.

**Mine: the listener serves exactly these four calls.** The wire form of a deploy is the document of §4.2. The wire
forms of a change and of a verb are not designed: `ResourcePropertyChange` holds an `object` value, and so do a verb's
input and output.

### 5.3 The store

What the store keeps for each application: the last deployed model, the resources as they are now, the revision, each
resource's outputs and state, and each resource's plan with the plans of its children.

As applied, the store is an internal seam of the host with one implementation, in memory:

```csharp
internal interface IResourceManagerStateStore
{
    ValueTask<IReadOnlyList<ResourceApplicationSummary>> ListAsync(CancellationToken cancellationToken = default);
    ValueTask<ResourceManagerApplicationSnapshot?> GetAsync(ApplicationId application, CancellationToken cancellationToken = default);
    ValueTask SaveAsync(ApplicationId application, ResourceManagerApplicationSnapshot snapshot, CancellationToken cancellationToken = default);
}

internal sealed record ResourceManagerApplicationSnapshot(
    long Revision,
    IReadOnlyList<DeployedResource> Resources,
    IReadOnlyDictionary<ResourceOutputReference, string> Outputs);

internal sealed record DeployedResource(ResourceDefinition Definition, ResourcePlan Plan, IReadOnlyList<ResourcePlan> ChildPlans);
```

- **It keeps the last deployed model because your deploy rule needs it** (§6.1): a deploy has to know what the
  previous deploy declared, to release what is gone and to put a field that the new model leaves out back to its
  default.
- **Mine: the seam stays internal** until something outside the host has to plug in. You agreed to a public seam while
  the database was going to live outside fabric. It then moved into the host.
- **The database store is not built.** It needs the serializer of §4.2 for the stored model, and a rule for reading a
  document that older code wrote (§7.7).
- **What went with November's tables.** Aliases for moved paths are gone with the `uid`. Role definitions and
  authorization entries are gone from the store: the identity provider holds them. A log of operations and events is
  open, with the calls that would read it (§5.2).

One behaviour is a known gap, and it is yours to decide when the database store is designed:

- **A reconcile that fails partway.** The resources before it stay applied on the platform, nothing is stored, and the
  revision does not move. The next deploy applies everything again. The other way is to store partial state.

### 5.4 Errors are data

You decided in November that a platform's error reaches the caller as data, not as text in an exception. In the
December model the carrier is one record:

```csharp
public sealed record ResourceDiagnostic(ResourceDiagnosticSeverity Severity, string Code, string Message, string? Path = null)
{
    public ResourceId? Resource { get; init; }   // the resource the diagnostic is about
}
```

- **`Resource` says which resource.** Decided on 2026-12-08: the resource manager puts the resource id on each
  diagnostic of a deploy. Mine: it is a member of its own, and the resource manager sets it on every diagnostic of a
  deploy and of a change that arrives without one, from validation or from a provider. A provider that reports on
  another resource sets it itself, and the resource manager leaves that value alone.
- **`Path` is the path of a property and nothing else,** such as `replicas` or `mounts[1].path`. Before the port the
  resource manager's own diagnostics carried the resource id there, and a diagnostic from validation named no resource
  at all.
- **Validation** collects diagnostics in a `ResourceValidationContext`, and one error stops the deploy before anything
  is applied.
- **A reconcile** returns them in `ResourceReconcileResult`, beside the state `Ready`, `Pending` or `Failed`.
- **A deploy** returns all of them in `ResourceDeployResult`.
- **Reading a document** fails with a `System.IO.InvalidDataException` that names the field (§4.2).
- **[Certain]** One failure of a deploy is not data yet. A model with a missing prerequisite, a duplicated resource or
  a cycle makes `DeployAsync` throw an `ArgumentException` before anything is applied (§7.4).

What November designed past this has no code in the December model: a closed catalog of fault codes, a disposition
that says whether to retry, and the platform's own reason, object and events carried verbatim. **[Likely]** The first
provider that talks to a real cluster needs the last one, and a diagnostic has no place for it today. It is open until
that provider is written.

### 5.5 The agent

**Open.** November designed one agent inside every running program: it reported started and ready to the resource
manager, pulled verbs over its own outbound connection, never delayed the program's start, and proved who it was with
a token from the platform. The December design does not touch it, and no code for it exists. Nothing in this document
depends on it: a deploy ends when the providers say a resource is ready.

---

## 6. Deploys, changes made through the API, and what follows from them

### 6.1 Two ways to set a property, and which one wins

A property gets its value from the AppHost at a deploy. Some properties can also be changed on a running resource
through the resource manager, by on-call or from a user interface. You decided both halves.

**The rule for a deploy, decided 2026-11-19 to 2026-11-24.** Your words:

- "a deployment should override what was done via a PATCH request"
- "Oh I see. Yes keep one document. Like I said code-first is the source of truth. The API changes made through a Web
  API will need a PR. If the developer does not carry out the code change that they made via the Web API then that is
  their own fault"
- "Tell them nothing" (the card of 2026-11-22: a deploy undoes the change silently and nothing lists it)
- "I'm actually still fine with telling them nothing in what actually changed. Like I said before the code is the
  source of truth. If someone deploys and it override a change someone else made via an API then that is expected."

So a deploy makes each declared resource exactly what the code says. A property that was changed through the API goes
back to the code's value. A property the code leaves out goes back to its default. No deploy fails because of an
earlier change, and nobody is warned or shown a list. The resource manager keeps each application's last deployed
model (§5.3).

**How a change is made, decided 2026-12-07.** You replaced the small actions that each wrote one property ("Ok let's
go with your recommendation and scaffold out the code", then "Ok I like this design! Let's go ahead and implement
it"):

- **The type lists what can be changed.** A definition's `Writable` list names the properties that may change on a
  running resource. The default is none. Three types list one property each: the Web resource `cors`, a volume
  `capacityBytes` and a workload `replicas`. The last two are from 2026-12-08, and that it is exactly these two is my
  reading of your answer (§15.2). What a platform does with a new capacity is its provider's business, and the two
  platforms in pull request 39 of `cohesion-platforms` do not agree (§0).
- **A resource can switch it off.** `AllowStateChange` is true by default, and an AppHost sets it to false on a
  resource that must only change through a deploy.
- **A change carries the changed properties only,** never the whole set, so two people who change different properties
  do not overwrite each other.
- **The result is validated and applied like a deploy of that one resource:** the same `ValidateAsync`, the same
  provider. An error means nothing is stored.
- **A verb that is not state stays a verb:** a restart, a backup, a restore. A provider lists its verbs by
  implementing `IResourceActionProvider`, and a caller reaches one through `InvokeActionAsync`. **[Certain]** No verb
  exists in the tree today.

```csharp
// Fabric.Web: the type says what may change. Shown in the shape of the code in the branch.
public override IReadOnlyList<ResourceWritableProperty> Writable { get; } =
[
    ResourceWritableProperty.Create<WebResourceProperties, WebCorsProperties>("cors", (properties, value) => properties.Cors = value),
];

// A caller changes it. The request carries the revision the caller read.
var result = await client.ChangeAsync(new ResourceChangeRequest(address, revision, [new ResourcePropertyChange("cors", cors)]));
```

A change is refused when the resource has `AllowStateChange` off, when a property is not on the list, when one is
named twice, when a value is null or of the wrong type, and when the request is empty. **[Certain]** The value must
have the property's exact type: `replicas` takes an `int`, and a `long` is refused. That refusal is an
`ArgumentException` from the call and not a diagnostic. The base types are in the branch. The call on the host is
applied.

**What it costs.** A role can no longer grant one small change alone, such as "may set CORS". Whoever holds
`{category}/write` on a resource may change every property on its list (§10.6).

**Decided in November, and not built.** None of these has code in the December model:

- **The hold.** On-call can pause a resource so that a deploy leaves it alone until the hold is lifted or expires. It
  is the only thing that protects a change from a deploy. You accepted it on 2026-11-21.
- **The default lock on a resource that holds data,** which you decided on 2026-11-24. `ResourceLock` exists as an
  enum in `Fabric.Identity`, and nothing reads it.
- **A preview of a deploy** (what-if), one deploy at a time per application, and no automatic rollback. These were
  proposed, never decided.

### 6.2 Who applies a reader again when a value it reads changes

Inside one deploy the order settles it. "References set the order" is your decision of 2026-11-23: a resource that
reads another's output is applied after it, and its provider receives that output in
`ResourceOperationContext.Outputs`.

Outside a deploy nothing does. When a resource's output changes later, for example a web resource gets a new URL, no
code applies its readers again. November designed that as a reconciler that follows a reference index. It is **open**,
and no code exists.

Two limits of today's code, both **[Certain]**:

- An output is a string, kept per application.
- A provider sees the outputs of its own application only. A reference to another application's output is written into
  the document and never given a value (§4.3).

### 6.3 What NativeAOT asks of the model

Every fabric project is built as AOT-compatible, so nothing in the model may depend on reflection. Three places show
it:

- **A type reads and writes its own properties** (§4.2). No serializer walks a type's members.
- **A resource manager finds a type by a table it was given,** `AddResourceType<TResource>()`, never by scanning
  assemblies.
- **A writable property is a typed delegate,** created with `ResourceWritableProperty.Create<TProperties, TValue>`.

One gap follows. A change and a verb carry values typed `object`. Inside one process that works, as long as the caller
passes the exact type (§6.1). Over a wire each needs a typed way to be read back, and the writable property already
knows its value type. That is not designed (§5.2).

---

## 7. Providers, the platform, and what a platform may add

### 7.1 The provider contract

A provider serves one category. You wrote the interface, and the resource manager design of 2026-12-07 kept it as it
is:

```csharp
public interface IResourceManagerProvider
{
    ResourceCategory Category { get; }
    Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default);
    ValueTask<ResourceReconcileResult> ReconcileAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);
    ValueTask<bool> ReleaseAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);
}
```

The interface is in the branch, with its three records empty. The applied changes give them the least a deploy needs:

```csharp
public sealed record ResourcePlan
{
    public IReadOnlyList<IResource> Children { get; init; } = [];   // resources this one needs in order to exist
}

public sealed record ResourceOperationContext
{
    public required ResourceAddress Address { get; init; }
    public required IResource Resource { get; init; }      // the desired state; on a release, the resource as last deployed
    public required ResourcePlan Plan { get; init; }
    public required IReadOnlyDictionary<ResourceOutputReference, string> Outputs { get; init; }   // of its children and of what it references
}

public sealed record ResourceReconcileResult
{
    public required ResourceReconcileState State { get; init; }      // Ready, Pending or Failed
    public IReadOnlyDictionary<string, string> Outputs { get; init; } = new Dictionary<string, string>();   // for example "url"
    public IReadOnlyList<ResourceDiagnostic> Diagnostics { get; init; } = [];
}
```

**A resource becomes something that runs through its children.** Decided on 2026-12-07: a web resource's plan returns
a workload as a child. The alternative was a web provider per platform, which puts Kubernetes code into every area and
every area into every platform.

```csharp
public sealed class WebResourceProvider : IResourceManagerProvider
{
    public ResourceCategory Category => ResourceCategory.WebApp;

    public Task<ResourcePlan> PlanAsync(IResource resource, CancellationToken cancellationToken = default)
    {
        var web = (WebResource)resource;
        var program = web.Properties.Program;
        var workload = new WorkloadResource(web.Name);
        workload.Properties.Program = new ProgramInfo { ProjectPath = program.ProjectPath, AssemblyName = program.AssemblyName };
        workload.Properties.Ports.Add(new WorkloadPort("http", 8080));
        workload.Properties.Identity = web.TryGetIdentity(out var identity) ? identity.Id : (ResourceId?)null;
        return Task.FromResult(new ResourcePlan { Children = [workload] });
    }
    // ReconcileAsync: reports Ready, and its "url" output comes from the workload's.
}
```

- **Each child goes to its own category's provider.** The workload above is applied by the platform's workload
  provider, before the web resource that planned it.
- **Children go one level deep.** A child whose own plan has children is refused. Nothing needs more today (§8).
- **A child is not validated.** The resource manager runs `ValidateAsync` on the resources of the model, and nothing
  runs it on the children of a plan (§0).
- **A workload runs as the identity of the resource that planned it.** The workload's `Identity` property carries the
  identity's id, and the web provider fills it from the web resource's binding (§10.6).
- **A provider with verbs also implements `IResourceActionProvider`** (§6.1).

Three kinds of provider exist, and all three are this one contract:

| Kind | Example | What it does | Code |
| --- | --- | --- | --- |
| An area's provider | `WebResourceProvider` | Turns the area's resource into children and outputs. It knows no platform | Applied |
| A platform's provider | A Kubernetes class derived from `WorkloadResourceProvider` or `VolumeResourceProvider` | Creates and observes the platform's objects | The two abstract bases are in the branch. No real one exists in this repository. Pull request 39 of `cohesion-platforms` has the first, not merged (§0) |
| The identity provider | A class derived from `IdentityProvider` | Applies the three identity categories, and answers the access check (§10.6) | Applied, with a mock |

**[Certain]** `Fabric.Workloads` no longer holds the files of the earlier mechanism, `IWorkloadDriver<TExtension>`
with its own result types. They were excluded from the build. Your commit of 2026-12-08 deleted them, and the commit
after it deleted the three excluded test files that covered them. `Fabric.ResourceManager.Networking` compiles none
of its 15 files: networking has four resource types and no provider base.

### 7.2 The platform

```csharp
public interface IResourceManagerPlatform
{
    PlatformName Name { get; }                                       // "kubernetes"
    IReadOnlyList<IResourceManagerProvider> Providers { get; }       // workloads, volumes, networking, and its own categories
}
```

- **One platform per resource manager.** Decided on 2026-12-07. A category then has exactly one provider, and a second
  `AddPlatform` throws.
- **A platform is a compile-time reference** of the resource manager program. Nothing is loaded at run time.
- **A platform is a name and its providers.** It derives the workload and volume bases, and it adds providers for its
  own categories, such as the `kubernetes.gatewayapi/gateway` that the playground declared.
- **A platform's own resource types implement `IPlatformResource`,** which carries the platform's name. An AppHost
  writes them through the platform's section, `builder.Kubernetes.AddGateway("public")`.

**Mine: a platform ships in two libraries,** as an area does: one with its resource types and its section for an
AppHost, and one with its providers for a resource manager. A type that travels has to live in a library both sides
reference (§4.2), and an AppHost must not carry a platform's client. Platform packages belong in `cohesion-platforms`:
`fabric/` holds no platform client. Their names are open (§7.8).

The interface is empty in the branch, and has these two members in the applied changes. `Fabric.Platforms` is in the
branch. Pull request 39 of `cohesion-platforms` has the resource manager library of two platforms, Docker and
Kubernetes, and no library of platform types yet (§0).

### 7.3 Escape hatches

November had four tiers of escape hatch. Two exist in the December model, and you added a third on 2026-11-24:

| Hatch | Example | State |
| --- | --- | --- |
| A property the type surfaces | `resource.Properties.Cors.AllowedOrigins.Add(...)` | In the branch |
| A platform's own resource type, which exists on that platform only | `builder.Kubernetes.AddHttpRoute("storefront-route", "public", "storefront")` | Removed with the playground. No platform type exists now |
| A platform operation called as a verb through the resource manager | A backup that only one platform can take | Decided 2026-11-24. No verb exists |

**Mine: the other November hatches are open,** and leave the body of this document: a platform's block on a portable
resource, a raw manifest, and a patch on what a provider generates. Each comes back when a real deployment needs it.
Which hatches a resource manager allows was policy on November's environment. It becomes configuration of the resource
manager, and is open with them.

### 7.4 One model, and the platform of the resource manager that receives it

November's AppHost listed the platforms it targeted, and the resource manager computed one view of the document per
platform. Your branch has a smaller mechanism:

```csharp
// Fabric.Platforms
public static ResourceModel SelectPlatform(this ResourceModel manifest, PlatformName? platform = null);
```

**[Certain]** It keeps every resource that belongs to no platform, and keeps a platform's resource only when its
platform equals the argument. With no argument it drops every platform resource.

**[Certain]** The applied host calls it on every deploy with its own platform's name. Two things follow, and a test
of the host covers each since 2026-12-08:

- A resource of another platform is dropped without a word. No diagnostic says so, and nothing on the deploy's result
  does.
- A kept resource that depends on a dropped one stops the deploy before anything is applied, with an
  `ArgumentException` that names both. The caller gets an exception, not a diagnostic.

**Mine:**

- **An AppHost lists no platforms.** It names a tenant, and the tenant's resource manager has one platform.
- **A model may hold resources of more than one platform.** The resource manager applies those of its own platform and
  those tied to none, and skips the rest, which is what the applied host does. It should also say which ones it
  skipped, and that is not built.
- **A resource that reads a skipped one fails the deploy with a diagnostic that names both.** Today it is the
  exception above.
- So one AppHost can deploy to a tenant on Kubernetes and to a local tenant.

A value that differs between two tenants on the same platform, such as a public host name, was an environment
parameter in November. It is **open**: the candidates are the resource manager's configuration and the AppHost's own
configuration.

### 7.5 Validation, in five stages

| Stage | Where | What it catches | How it fails |
| --- | --- | --- | --- |
| Compile time | The AppHost project | A reference of the wrong type: `ResourceReference<TResource>` and `Require<TResource>` are typed | A compiler error |
| Building the model | `builder.Build()` in the AppHost | A resource that is required and missing, a name that breaks the rule of §4.1, two models supplied for one application | An exception in the AppHost |
| Starting the AppHost | `app.RunAsync()`, before the runner is called. Since 2026-12-08 | Every definition's `ValidateAsync`: the rules of each resource type (§4.4) | An `InvalidOperationException` that lists every error with its resource, code and path. The runner is not called (§11.2) |
| Admission | The resource manager, before anything is applied | A document that does not read (§4.2); every definition's `ValidateAsync`; a category without a provider; a permission that does not fit the one format (§10.6) | Diagnostics, and nothing is applied |
| Plan and reconcile | The providers | What only the platform can say | Diagnostics on the result, and a state of `Failed` |

A change made through the API passes the same admission for its one resource (§6.1).

### 7.6 What a platform is trusted with

A platform's providers run inside the resource manager's process and act with its credentials on the platform. Nothing
isolates one provider from another.

**[Certain]** On Kubernetes the resource manager's own account needs more than create and update on roles. To create a
role that grants a permission it does not itself hold, it needs `escalate` and `bind`. Whoever installs a resource
manager on a cluster grants those two, and the right to deploy is granted the same way (§10.6).

November's rules for what a platform may never do have no code and are **open**.

### 7.7 Versions

The document has no version (§4.2), and a resource type has none. November put a dated version on every type. Your
words of 2026-12-05 keep a version in the picture: "the ResourceManager admits by category and API version before
decoding".

The pressure is real: the store keeps documents that older code wrote, and an unknown field is fatal. An upgrade that
removes or renames a property then breaks every stored document that has it.

**Mine:** one version number at the top of the document, which a resource manager refuses when it does not know it;
and no version per category until a category first changes its shape. This adds one field to the format.

Packages carry the repository's one version, `$(CohesionVersion)`.

### 7.8 Packages

| Project | Side | State |
| --- | --- | --- |
| `Assimalign.Cohesion.Fabric` | Both | In the branch |
| `Assimalign.Cohesion.Fabric.Application` | AppHost | In the branch |
| `Assimalign.Cohesion.Fabric.Application.Hosting` | AppHost | In the branch as `Fabric.Hosting`; the rename is applied |
| `Assimalign.Cohesion.Fabric.Platforms` | Both | In the branch |
| `Assimalign.Cohesion.Fabric.Programs` | Both | In the branch |
| `Assimalign.Cohesion.Fabric.ResourceManager` | Resource manager | In the branch; the client, the access check and the verbs are applied |
| `Assimalign.Cohesion.Fabric.ResourceManager.Hosting` | Resource manager | Applied |
| `Assimalign.Cohesion.Fabric.<Area>` for Web, Identity, Workloads, Networking, Storage | Both | In the branch |
| `Assimalign.Cohesion.Fabric.ResourceManager.<Area>` | Resource manager | Web and Identity: applied. Workloads and Storage: in the branch. Networking: not built. Named `Fabric.<Area>.ResourceManager` until 2026-12-08 (§12.2) |

Open, with no code:

- **A framework pair for the resource manager.** Without it the private references to the Web and Database areas fail
  at run time (§5.1).
- **An SDK for an AppHost and for a resource manager program.** November named `Sdk.Application` and
  `Sdk.ResourceManager`. The playground's projects referenced the fabric projects directly.
- **The platform packages' names.** On 2026-11-24 you gave provider packages the root namespace
  `Assimalign.Cohesion.Fabric.Providers`. InProcess declared it, and InProcess is deleted.
  `Fabric.Storage.Application` was the last shipped project to pin it, and it is removed (§12.2). Only files kept out
  of the build still declare it. Networking's resource manager project, which compiles none of its files, took its
  project's name with the renames (§12.2). The December projects are named `Assimalign.Cohesion.Fabric.<Area>` and
  `Assimalign.Cohesion.Fabric.ResourceManager.<Area>`.

### 7.9 NativeAOT for providers

§6.3 states what the model asks. A provider in `fabric/` follows it. `cohesion-platforms` carries no NativeAOT
mandate, and whether a resource manager program that references a platform package must still publish as NativeAOT is
**open**.

### 7.10 The kinds of resource

| Kind | What it is | Types in the branch |
| --- | --- | --- |
| A program resource | A project of yours that an area runs. The project is the verb's type argument | `ProgramResource<TProperties>`, `IProgramProject<TResource>`, `builder.Web.AddProject<Projects.PlaygroundWeb>("storefront", ...)` |
| A fabric resource | A portable building block that every platform provides | `WorkloadResource`, `VolumeResource`, `GatewayResource`, `ExposureResource`, `EgressGatewayResource`, `EgressRuleResource` |
| A platform resource | A type one platform owns | The playground's gateway and route, removed with it |
| An identity resource | An identity, a role definition, a role assignment | `IdentityResource`, `IdentityRoleDefinitionResource`, `IdentityRoleAssignmentResource` |

"Fabric resources" is the name you chose on 2026-11-24.

**An area's type predefines its workload.** An AppHost writes no port, mount or probe for a web program: the web
provider plans the workload (§7.1). The low-level section stays for a program that is not a Cohesion area:
`builder.Workloads.Add("worker", "registry.example/worker:1")`.

**Open:** sizes, where each class of resource runs, and an instance count on an area's resource. A workload has
`Replicas`, which may also change through the API (§6.1), and nothing on a web resource sets it.

---

## 8. A resource that needs others to exist: IdentityHub and its database

### 8.1 The answer

Your core question in November was how IdentityHub embeds a database without its author writing a deployment. December
answers it with one mechanism that already compiles: **a provider's plan returns children** (§7.1). The web resource
uses it today for its workload. IdentityHub is the same mechanism with more children.

**[Certain]** Nothing of IdentityHub exists in `fabric/`. There is no `Fabric.IdentityHub` and no `Fabric.Database`.
Everything below is the November decisions restated on the December mechanism, and none of it has run.

### 8.2 What you decided in November

These stand. Each is quoted from the card or the message that decided it:

| Decision | Your answer |
| --- | --- |
| IdentityHub's database has two forms: one that is hidden, and one the application declares. Hidden is the default | "Both, hidden by default" (2026-11-22) |
| Who writes the project of a declared database | "Developer writes it" (2026-11-22) |
| IdentityHub on a declared database ships before the resource manager can restore that database | "Yes, ship without it" (2026-11-22) |
| A deployed IdentityHub cannot switch between the two forms | "Yes, locked at first deploy" (2026-11-22) |
| Where the hidden database's settings are written | "In the AppHost, on the hub" (2026-11-22) |
| Who builds the hidden database's program | "SDK builds it at publish" (2026-11-23) |
| What that program runs on | "let's go with Option A": IdentityHub's own small host (2026-11-23) |
| Who names the database | "The hub's package supplies it" (2026-11-23) |
| How a developer's Database project gets IdentityHub's schema | "Yes, package reference would be the expected design." (2026-11-24) |

### 8.3 The two forms in the December model

**A declared database is two resources and a reference.** Nothing about it is special to IdentityHub:

```csharp
// A sketch. No such section exists yet.
var identityDb = builder.Database.AddProject<Projects.Identity_Database>("identity-db", (context, resource) => { });

builder.IdentityHub.AddProject<Projects.Identity>("identity", (context, resource) =>
{
    resource.Properties.Database = identityDb;      // a ResourceReference<DatabaseResource>
});
```

The reference sets the order: the database is applied first, and IdentityHub's provider receives its outputs (§6.2).
The database is an ordinary resource of the application, with its own address, its own role assignments and its own
properties.

**A hidden database is children of IdentityHub's plan.** With no database set, IdentityHub's provider plans what the
database needs, and the platform's providers apply it before IdentityHub itself:

| Child | Category | Applied by |
| --- | --- | --- |
| The volume that holds the data | `cohesion.storage/volume` | The platform's volume provider |
| The database's workload, stateful, with the volume mounted | `cohesion.workloads/workload` | The platform's workload provider |
| IdentityHub's own workload | `cohesion.workloads/workload` | The platform's workload provider |

A hidden database is not in the document and has no address an AppHost can name (§4.1). Its settings are properties of
the IdentityHub resource, which is your answer of 2026-11-22.

**Mine: IdentityHub's provider plans those children directly.** Children go one level deep today (§7.1), so it cannot
return "a database" as one child and leave the rest to the Database area's provider. What that costs: IdentityHub's
provider has to know how a database runs, its port, its mount and its probe. The way to keep that in one place is a
method in the Database area's resource manager project that returns the children for a database, called by both
providers. The other way is to let a child have children. That is a change to the deploy loop, and nothing else needs
it. This is row 9 of the questions document.

### 8.4 What each November rule needs

| Rule | What it needs in the December model | Code |
| --- | --- | --- |
| Locked at first deploy | Admission compares the model with the last deployed one, which the store keeps (§5.3), and refuses a change of form | Not built |
| The hidden database's program and its second image | An SDK that builds it when the developer publishes IdentityHub. No SDK exists, and nothing builds an image (§11.5) | Not built |
| The database's name comes from IdentityHub's package | A constant in the package. The developer's line passes no name | Not built |
| A database is never deleted by accident | The default lock on a resource that holds data, which you decided on 2026-11-24. `ResourceLock` exists as an enum and nothing reads it (§6.1) | Not built |
| A backup before an upgrade, and a restore | Verbs through the resource manager (§6.1, §7.3). No verb exists | Not built |
| A volume that was grown through the API stays grown after a deploy | Your answer of 2026-11-19: "Deploy passes, keeps 100Gi, flags it". Since 2026-12-08 a volume's `capacityBytes` is on the writable list, so the case can occur. Nothing compares a deploy's capacity with the current one: the deploy rule of §6.1 puts the code's value back, and **[Likely]** on Kubernetes that asks a claim to shrink, which the cluster refuses (§0) | Not built |

### 8.5 The resource manager's own database is not this

November ran the resource manager's store through the same mechanism, as a tier of its own. December does not: the
database is inside the resource manager's host, behind a facade (§5.1). So the resource manager needs a volume from
whoever installs it (§9), and plans nothing for itself.

### 8.6 What is weak here

- **[Certain]** The mechanism is proven for one stateless child. A stateful child with a volume has never been
  planned, ordered or released.
- **[Likely]** Releasing is the hard part. A deploy that drops IdentityHub releases its children in reverse order,
  which deletes the volume with the data. The default lock is what stands between a renamed resource and a lost
  database, and it has no code.
- **[Likely]** A hidden database is hidden from operators too. Nobody can read it, back it up or restore it through
  the API until a child can be reached (§10.4).
- **[Guessing]** Two workloads that must find and trust each other need a name and a credential that the provider
  hands to both. November designed that. December has a `Settings` map on a workload and an identity it runs as, and
  nothing that ties them together.

---

## 9. Installing and upgrading a resource manager

### 9.1 The answer

**Creating a tenant is installing its resource manager.** A resource manager serves exactly one tenant and binds one
platform (§4.3, §7.2), so the tenant begins to exist when somebody runs that program on the platform. Nothing else
creates a tenant: no call, no document, no record in another resource manager. The first sentence is mine. It follows
from your two decisions of 2026-12-07 and is row 8 of the questions document.

**[Certain]** None of this section has code. No installer exists, a resource manager has no listener and no database,
and nothing has run outside one process (§0).

### 9.2 What a resource manager is, as a thing to install

A program that a team composes in code (§5.1): one platform, the providers of the areas it serves, and an identity
provider. It is published like any other program.

| Part | Where it comes from |
| --- | --- |
| The program | A project that references `Fabric.ResourceManager.Hosting`, a platform package and the areas' resource manager projects |
| Its listener and its database | Inside the host, behind a facade (§5.1). The database needs a volume |
| Its tenant | Its name, given where the resource manager is built. **Mine**, and not built: the code accepts any tenant today (§4.3) |
| Its credentials on the platform | Granted by whoever installs it (§9.4) |
| Its configuration | What November's environment carried: where each class of resource runs, what a size means, which escape hatches are allowed. All of it is open (§7.3, §7.10) |

**A stock resource manager is one such program.** Your decision of 2026-11-22 was one stock image per platform, built
in `cohesion-platforms`, and custom ones from an SDK. In December that reads: the platform's repository composes the
usual resource manager for its platform and publishes it, and a team that needs another provider composes its own.
Neither exists.

### 9.3 What you decided in November about the install

Your decision card of 2026-11-22, "Approve seven, rewrite the store part", decided three things that carry over with
one word changed:

| November | In December |
| --- | --- |
| The resource manager is brought up by a short-lived installer. It does not install itself, it does not move itself, and no agent stays behind | Carries over. **A resource manager never manages itself** (§5.1) |
| One resource manager per environment, on the platform it manages, in a reserved scope of its own | One per tenant, which you decided again on 2026-12-07. The reserved scope is a namespace of its own on Kubernetes |
| One stock image per platform, built in `cohesion-platforms` | §9.2 |

The fourth, a thin NativeAOT client for the platform inside the resource manager, was decided for November's drivers.
Whether a resource manager program with a platform package must publish as NativeAOT is open (§7.9).

### 9.4 What an installer has to do

On Kubernetes, in order. **[Certain]** for the two access steps, which were run against a cluster on 2026-12-07
(§10.6). The rest is **[Likely]**.

1. Create the resource manager's namespace, its service account and its volume.
2. Grant that account what its providers need: create, read, update and delete on the objects the platform's providers
   make, and on roles and bindings in the namespaces of its applications.
3. Grant it `escalate` and `bind` on roles. Without them the cluster refuses a role that grants a permission the
   account does not itself hold.
4. Run the program, and wait until it answers.
5. Bind the first deployer: a rule with group `cohesion.fabric`, resource `application` and verb `deploy`, given to a
   person or a pipeline. The right to deploy comes from the platform, which is your decision on row 4 of the identity
   design.

Step 5 is what makes a tenant usable, and it is an administrator's act on the cluster. A model cannot grant it to
itself.

**[Likely]** The honest cost of step 3: a resource manager's account can create any role in its applications'
namespaces. Whoever takes over the resource manager's process holds that. November's rules for what a platform's code
may never do have no code (§7.6).

### 9.5 Upgrade

- **The program** is replaced like any workload. A resource manager holds no state in memory that the store does not
  have, once the store is a database.
- **The store** keeps documents that older code wrote, and an unknown field is fatal (§4.2). An upgrade that removes
  or renames a property breaks every stored document that has it. **Mine:** one version number at the top of the
  document, which a resource manager refuses when it does not know it (§7.7). Until that exists, a property is only
  ever added.
- **The applications** are not touched by an upgrade. Nothing re-applies a resource because the resource manager
  changed. Whether an upgraded provider should re-apply what it manages is open, with the same missing piece as §6.2:
  nothing applies a resource outside a deploy.

November also designed a record of the installed version, a lock against two installers, a rollback of the store and
recovery after a failed upgrade. They were written for a store that ran as a separate tier. With the database inside
the host they need a new design, and none exists.

### 9.6 What is open

- The installer itself, per platform.
- How a resource manager is told its tenant, and what it does with a model of another tenant. **Mine:** it refuses the
  model.
- A resource manager's configuration.
- More than one resource manager on one cluster: the names of their namespaces, and what keeps one tenant's account
  out of another tenant's namespaces. A hard boundary between two tenants on one cluster rests on this.
- A local resource manager, which needs none of the above (§11.3).

---

## 10. Scopes and permissions

### 10.1 The answer

Identity is three resource types in the model and one provider that a developer brings. The resource manager holds no
roles, no assignments and no authorization index. It asks the provider one question before every call: may the holder
of this credential do this here.

All ten rows of the identity design are decided (2026-12-07). The model side, the provider contract, the access check
and the checked client are applied.

### 10.2 The three identity resources

| Resource | Category | Properties | What it is |
| --- | --- | --- | --- |
| `IdentityResource` | `cohesion.identity/identity` | A principal id, a description | Something a program runs as |
| `IdentityRoleDefinitionResource` | `cohesion.identity/roleDefinition` | A role id, a role value, a description, a list of permissions | A named set of permissions |
| `IdentityRoleAssignmentResource` | `cohesion.identity/roleAssignment` | The identity, the role, the scope | One identity holds one role on one scope |

An AppHost writes them through the Identity section, or from the resource that runs as the identity:

```csharp
var reader = builder.Identity.AddRoleDefinition("storefront-reader", (context, resource) =>
{
    resource.Properties.Permissions.Add(new RoleDefinitionPermission { Value = "cohesion.web/app/read" });
});

builder.Web.AddProject<Projects.PlaygroundWeb>("storefront", (context, resource) =>
{
    resource.WithIdentity("storefront-operations").AddRoleAssignment(reader, resource.Id);
});
```

- `AddRoleDefinition` returns a `ResourceReference<IdentityRoleDefinitionResource>`, so a later statement names the
  role by variable and the compiler checks its type.
- `WithIdentity(name)` declares the identity and binds it to the resource. The binding travels in the document (§4.2),
  which is how the web provider learns the identity on the other side.
- The assignment above gets the name `storefront-operations-storefront-reader`: the identity, then the role.

**Ids.** Decided as row 7 of the identity design:

- An identity's principal id is a GUID derived from its address, `IdentityId.FromResource(address)`.
- A role's id is derived from the role's address in the same way. Before that it came from the category and the name
  only, so a role named `storefront-reader` had one id in every application of every tenant.
- An assignment keeps the identity's resource id beside the principal id, so a provider that names things, as
  Kubernetes does, does not search by label.

**[Certain]** One limit stays. A role's id needs the application, and a resource that enters through `AddResource`
never sees it. So `AddRoleDefinition` assigns the id, and so does every assignment that grants the role. A role made
with `new`, passed to `AddResource` and granted nowhere keeps an id of all zeros. An identity has the same limit and
throws when its unassigned principal is read. Which of the two a role should do is open.

**`RoleValue`** is your answer on row 8: "RoleValue was suppose to be a specific dot notation value. For example
`User.Read`". **Mine:** it is the role's own name in the form a token carries, and it is separate from a permission's
value. No code reads it today.

### 10.3 What a grant sits on

**Decided, row 9 of the identity design:** a scope is a resource of the same application, for now. Your answer was
"Agreed".

**[Certain]** The scope is a `ResourceId`, so it cannot name anything outside the application. Nothing checks that it
names a resource the model declares: not the build, not the reader, not admission. A grant on a misspelt scope
deploys, and grants nothing.

Your message of 2026-12-07 on tenants reaches further (§4.3): "Application is where there may be variation and
represent separation like subscriptions do in Azure". A subscription takes a grant on the whole of it. **Mine:** the
application becomes a second scope, so a role can be granted on every resource of an application at once. That goes
past row 9 and needs your word. It has no code.

What the scope cannot be, by the code as it is:

- **A tenant.** Nothing in the model is granted at the tenant, and a resource manager serves one tenant (§4.3). Who
  may deploy into a tenant is decided by the platform (§10.6).
- **A resource of another application.** No reference leaves the application today (§4.3).
- **A group.** §10.5.

### 10.4 A child takes no grant

A web resource's workload is a child of its plan (§7.1). It is not in the model, an AppHost holds no reference to it,
and nothing in the AppHost names it. So a role granted on the web resource says nothing about the workload under it.

November made a composite's children private "by structure" and guarded them with a `private/read` permission.
December has children one level deep and no rule for reading or changing one through the API. **[Certain]** Today a
child cannot be read at all: `GetResourceAsync` looks among the declared resources only, and answers a child's address
as a resource that is not in the deployment. **Open:** whether a caller can read a child, and which permission that
takes. Nothing needs it until a child is something an operator has to reach, which is IdentityHub's database (§8).

### 10.5 Groups: not in the address

November decided grouping with nested groups, shipped without any group in the first version (your decision card of
2026-11-22, "Approve seven, rewrite the store part"). December's address has four fixed parts and no place for a group
(§4.1).

**Mine:** groups leave the design. The application is the unit that separates, in your words, and a tenant is the hard
boundary above it. If a team needs a boundary inside an application, it is a second application. This is row 6 of the
questions document.

### 10.6 The permission model

#### One format

**Decided, row 2.** A permission is the category, a slash, and the operation:

```text
cohesion.web/app/read
cohesion.web/app/write
cohesion.workloads/workload/actions/restart
cohesion.fabric/application/deploy
```

- Four operations exist: `read`, `write`, `deploy`, and `actions/` followed by a verb.
- A role definition's validation refuses anything else. A permission that does not fit is the error
  `IdentityPermissionInvalid` on that permission's `value`, at admission (§7.5).
- **[Certain]** That is why your playground's `web.read` became `cohesion.web/app/read`, which is one of the three
  edits to `Program.cs` you allowed.
- Nobody lists permissions. The resource manager derives the string from the call, and a provider can split it into a
  group, a resource and a verb.
- Not built: a wildcard such as `cohesion.web/app/*`.
- Open: a verb's name may hold a slash or a space today, and such a verb gives a permission the format refuses.
  **Mine:** a verb's name refuses both.

#### What each call needs

| Call | Permission | Checked on |
| --- | --- | --- |
| Deploy a model | `cohesion.fabric/application/deploy` | The application |
| Read a resource | The category, then `/read` | The resource |
| Change properties | The category, then `/write` | The resource |
| Call a verb | The category, then `/actions/` and the verb | The resource |

`{category}/write` covers every property on the type's writable list (§6.1). November had narrower rights inside a
write: operable settings, parts, and verbs that say which fields they write. None of them has a counterpart in
December. **Mine:** the writable list and `AllowStateChange` replace them, and a narrower right comes back when a role
has to change one property and not another. This is row 7 of the questions document.

#### Who the caller is

**Decided, row 3.** A caller is known by a credential the platform understands, such as a bearer token. The identity
provider receives the credential and answers both who it is and whether it may.

| Caller | How it is treated |
| --- | --- |
| Code that holds the resource manager object in its own process | Trusted. It is the process |
| A person or a pipeline that deploys from an AppHost | Checked by its credential. It exists before the first deploy, so no identity of the model stands for it |
| A deployed program that runs as an identity of the model | Checked by its credential |

- A request carries no caller. The credential travels with the connection, and the listener reads it (§5.2).
- **[Guessing]** A string is enough for the credential until a second kind appears, such as a client certificate.

#### The access check

**Decided, rows 5 and 10.** One interface in the contracts project, and one method on the host:

```csharp
// Fabric.ResourceManager
public interface IResourceAccessProvider
{
    ValueTask<bool> CheckAccessAsync(string credential, string permission, ApplicationId application, CancellationToken cancellationToken = default);
    ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource, CancellationToken cancellationToken = default);
}

// Fabric.ResourceManager.Hosting, on ResourceManagerHost
public IResourceManagerClient AsCaller(string credential);
```

- `AsCaller` returns a client that asks the access provider before each of the four calls (§5.2). A denied call throws
  `UnauthorizedAccessException` before anything runs.
- The host itself stays the unchecked client for code in its own process.
- A resource manager without an access provider refuses `AsCaller`. It never falls back to allowing everyone.
- Calling a verb is on the client interface, so a checked caller can reach one. That was row 10.

The interface sits in the contracts project because the host, in `fabric/Core`, may not reference the Identity area.

#### The identity provider

A developer who brings an identity provider derives one class. The compiler then makes them support all three identity
resources, which was your condition.

```csharp
// Fabric.ResourceManager.Identity
public abstract class IdentityProvider : IResourceAccessProvider
{
    public abstract ValueTask<ResourceReconcileResult> ApplyAsync(IdentityResource identity, ResourceOperationContext context, CancellationToken cancellationToken = default);
    public abstract ValueTask<ResourceReconcileResult> ApplyAsync(IdentityRoleDefinitionResource role, ResourceOperationContext context, CancellationToken cancellationToken = default);
    public abstract ValueTask<ResourceReconcileResult> ApplyAsync(IdentityRoleAssignmentResource assignment, ResourceOperationContext context, CancellationToken cancellationToken = default);
    public abstract ValueTask<bool> RemoveAsync(ResourceOperationContext context, CancellationToken cancellationToken = default);
    public abstract ValueTask<bool> CheckAccessAsync(string credential, string permission, ApplicationId application, CancellationToken cancellationToken = default);
    public abstract ValueTask<bool> CheckAccessAsync(string credential, string permission, ResourceAddress resource, CancellationToken cancellationToken = default);
}

builder.AddIdentityProvider(new PlaygroundIdentity());
```

`AddIdentityProvider` registers one adapter per identity category and the provider as the access provider. So identity
resources are ordered, applied and released by the same loop as every other resource (§5.1), and one line gives a
resource manager both halves.

**[Certain]** No identity provider exists outside tests. The playground's printed each call and allowed every caller,
and it is removed with the playground (§12.2). Nothing has read a token yet.

#### The right to deploy

**Decided, row 4.** The right to deploy comes from the platform, not from the model being deployed. The first deploy
would have nobody to ask, and an application could grant itself.

On Kubernetes it is an ordinary binding that a cluster administrator creates for the same kind of rule: group
`cohesion.fabric`, resource `application`, verb `deploy`. So a tenant's first deployer is whoever the installer of its
resource manager says (§9).

#### On Kubernetes

**Decided, row 1.** This is what a Kubernetes identity provider does with each call. It belongs to the Kubernetes
platform, and no such provider is built.

| Resource | Kubernetes object | How |
| --- | --- | --- |
| Identity | `ServiceAccount` | The same name, in the application's namespace. A label carries the principal id |
| Role definition | `Role` | The same name. One rule per permission: the API group is the category's namespace, the resource is the category's type, the verb is the operation |
| Role assignment | A second `Role`, and a `RoleBinding` | The role's rules with `resourceNames` set to the scope's name, bound to the identity's service account |

The check is two questions to the cluster: a token review says whom the credential belongs to, and an access review
says whether that user may.

**[Certain]** All of it was run against a local cluster (Kubernetes 1.37) on 2026-12-07, in a namespace of its own:

- The cluster accepted every rule with no custom resource definition, including a made-up group, a verb with a slash
  and a resource name with a capital letter.
- The account bound to the narrowed role may `read` the app named `storefront`. It may not read another app, read
  without a name, or `write`.
- `kubectl auth can-i` answers no for every one of these, the allowed ones included, because it looks the resource up
  among the types the cluster serves. The access review is the real answer. Someone who debugs with `can-i` is misled.
- Names match by exact case: `httpRoute` is allowed and `httproute` is not.
- The provider's own account needs `escalate` and `bind` on roles, or the cluster refuses to let it create a role that
  grants what it does not itself hold (§7.6).

One namespace per application is your decision of 2026-11-22. **Open:** the namespace's name once a cluster holds more
than one tenant.

#### How a workload learns its identity

**Decided, row 6**, after you had seen the code. A workload has one property for it, `Identity`, the id of the
identity the workload runs as. Until the port of 2026-12-08 it was a field of `WorkloadSpec`. The web provider fills
it from the web resource's binding (§7.1), and a Kubernetes workload provider turns it into `serviceAccountName`. The
identity is applied before the workload, because the binding sets the order.

Two things came with it:

- **A new project reference.** `Fabric.ResourceManager.Web` references `Fabric.Identity`. The rule document on your
  branch allows a fabric area to reference another, and no build rule fired (§12.3).
- **[Certain]** `ResourceId` converts from a string without a cast, so a bare `null` in a conditional became an
  identity that names nothing, and only a nullable warning showed it. The applied code writes `(ResourceId?)null`.
  **Mine:** the conversion refuses a null string.

#### What a deployer can hand out

**[Certain]** The resource manager's account can create any role, because it holds `escalate` and `bind`. Nothing
compares what a model grants with what its deployer holds. So whoever may deploy an application can give any identity
in it any permission on any resource of that application.

**[Likely]** That is acceptable while a scope is a resource of the same application: the deployer can already replace
every resource there. It stops being acceptable the day a scope is wider than the application. November's rule for it
was that nobody hands out a right they do not hold, with two named exceptions. It has no code.

#### Decided in November, and not built

Your roles decisions of 2026-11-20 and 2026-11-21 stand. None has code in the December model, and each meets a model
that changed under it:

| Decision | Your words | Where it stands in December |
| --- | --- | --- |
| Who defines roles | "New roles under new names" | A role definition is a resource an AppHost declares, which is the half that exists. Basing it on a predefined role has no code: a role is its literal permissions |
| The predefined roles | "I'll go with all the recommendations you suggested" | No predefined role exists. Where one would live is open: the identity provider is the developer's, so a predefined role is either a definition every AppHost carries or something the platform's installer creates |
| Narrower rights inside a write | The same message | Replaced, by my reading, by the writable list (above) |
| Handing out a right you do not hold | The same message | No code ("What a deployer can hand out", above) |
| A custom role follows its base at an upgrade | The same message | Nothing to follow until a base exists |

The file of people and roles that an administrator applied outside any AppHost has no counterpart either. With the
right to deploy on the platform, the platform's own tools do that job on Kubernetes. **Open** for a platform that has
no access control of its own.

### 10.7 What is open

- The application as a scope (§10.3). Needs your word.
- Reading or changing a child (§10.4).
- A check that a scope names a declared resource (§10.3).
- A real identity provider, and with it the first token that is read.
- Predefined roles and a role's base.
- What a deployer may hand out, once a scope is wider than the application.
- A deny. November had one, and December has none.
- The read and change checks have run in tests only. The playground showed the deploy check until it was removed.

---

## 11. The AppHost

### 11.1 What it is

An AppHost is a console program. It names one tenant and one application, declares the application's resources, builds
a model, and hands the model to a runner. It orchestrates nothing.

```csharp
// Fabric.Application.Hosting
public static ApplicationBuilder Create(TenantName tenant, ApplicationName application, IApplicationRunner runner);

// Fabric.Application: the one seam of an AppHost
public interface IApplicationRunner
{
    Task RunAsync(ResourceModel model, CancellationToken cancellationToken = default);
}
```

| Type | Project | What it is |
| --- | --- | --- |
| `ApplicationBuilder` | `Fabric.Application.Hosting` | Where the sections hang, and where `Build()` makes the model |
| `Application` | `Fabric.Application.Hosting` | The host that `Build()` returns. `RunAsync()` hands the model to the runner |
| `IApplicationRunner` | `Fabric.Application` | What happens to the model. The runner for a resource manager calls `DeployAsync` (§5.2) |
| `IApplicationContext` | `Fabric.Application` | The built model, for code that runs inside the host |

All of it is in the branch. The hosting project was `Fabric.Hosting` until 2026-12-07. The rename to
`Fabric.Application.Hosting` is applied.

**The runner decides what an AppHost does.** The playground's `ResourceManagerRunner` deployed the model to a resource
manager. Nothing else is built in: an AppHost has no commands (§11.5).

**[Certain]** That runner was the only one outside tests, and it is removed with the playground (§12.2). No runner
ships today, so the first AppHost that deploys brings its own. It is a class of one method that calls `DeployAsync` on
a client.

### 11.2 A whole AppHost

This is your playground's `Program.cs` as it last ran, with the three edits you allowed on 2026-12-07. The playground
is removed (§12.2), so the file is in no project now. The commented-out lines, two unused `using` lines and the
closing `Console.ReadKey()` are left out:

```csharp
using System;
using Assimalign.Cohesion.Fabric;
using Assimalign.Cohesion.Fabric.Application.Hosting;
using Assimalign.Cohesion.Fabric.ResourceManager.Hosting;
using Assimalign.Cohesion.Fabric.Web;
using Playground.AppHost;

ResourceManagerHost host = Playground.ResourceManager.PlaygroundResourceManager.Build();
var manifests = new ResourceManagerRunner(host.AsCaller("playground-token"));
var builder = ApplicationBuilder.Create("tenant", "storefront", manifests);

// Define Identity Model
var reader = builder.Identity.AddRoleDefinition("storefront-reader", (context, resource) =>
{
    resource.Properties.Permissions.Add(new RoleDefinitionPermission
    {
        Value = "cohesion.web/app/read"
    });
});

// Define Web Layer
var storefront = builder.Web.AddProject<Projects.PlaygroundWeb>("storefront", (context, resource) =>
{
    resource.Properties.Cors.AllowedOrigins.Add("https://example.test");
    resource.Properties.UpstreamUrl = new ResourceValue<Uri>.Literal(new Uri("https://catalog.example.test"));

    resource.WithIdentity("storefront-operations").AddRoleAssignment(reader, resource.Id);
});

builder.Kubernetes.AddGateway("public");
builder.Kubernetes.AddHttpRoute("storefront-route", "public", "storefront");

await using var app = builder.Build();
await app.RunAsync();
```

It declares six resources: a role definition, a web resource, an identity, a role assignment, a gateway and a route.
§5.1 shows what the resource manager does with them.

What each part is:

- **A section owns a kind of resource.** `builder.Web`, `builder.Identity`, `builder.Workloads`, `builder.Networking`
  and `builder.Storage` come from the areas' packages. `builder.Kubernetes` comes from a platform, and what it
  declares exists on that platform only (§7.3). So the first word after `builder` says which package a resource
  belongs to and where it can run.
- **One statement declares one resource.** The callback receives the context and the resource, and sets properties on
  it. It may run any logic, which was your reason for a callback: "My reasoning was in regards to being able to run
  logic in the callback, which I foresee as a need eventually" (2026-11-24).
- **A program's project is the verb's type argument.** `Projects.PlaygroundWeb` implements
  `IProgramProject<WebResource>`: a project path and an assembly name. The compiler refuses a project of the wrong
  kind for the section. The playground wrote that type by hand. Decided on 2026-12-08: the project's SDK says which
  resource the project backs. A project built with the Web SDK is a Web program, and the AppHost build reads that
  from each project it references, so an AppHost writes nothing extra.
- **The build writes the project type. [Certain]** Built on 2026-12-08. The Web SDK sets the property
  `CohesionProgramResourceType` to the Web resource's type name. The base SDK answers a build that references the
  project with the project's path, name, assembly name and that type. The `Fabric.Programs` package carries the
  build step that asks every referenced project, and the generator that writes one type for each answer. The type is
  `Projects.<project name>` in the global namespace. A character a type name cannot hold becomes an underscore, so
  `Identity.Database` gives `Projects.Identity_Database`. `Path` is relative to the AppHost's project, with forward
  slashes. A project that names a type the AppHost cannot use gets a warning and no type, and two projects that
  give one type name are an error. A test of `Fabric.Web` references a fixture project that imports the Web SDK's
  property file, and declares a Web resource from the generated type. You confirmed the names and the placement
  on 2026-12-08 (§15.1). Only the Web SDK marks a project today. The SDKs for an AppHost and a resource manager
  program are not built (§7.8).
- **A property is a value or a reference.** `ResourceValue<T>` holds a literal, as `UpstreamUrl` does above, or points
  at another resource's output (§4.2).
- **A reference is typed.** `AddRoleDefinition` returns a `ResourceReference<IdentityRoleDefinitionResource>`. A later
  statement uses the variable, and a reference of the wrong kind is a compiler error. Inside a callback,
  `context.Require(reader)` returns the resource itself and makes the resource being declared depend on it.
- **A binding attaches one resource to another.** `WithIdentity` declares the identity and binds it to the web
  resource. Bindings and references set the order of a deploy. No AppHost writes an order (§5.1).
- **The web resource says nothing about how it runs.** No port, no probe, no instance count. Its provider plans the
  workload (§7.1).

**[Certain]** Two limits of the callback, both from the build that runs it:

- `context.Require` in a callback finds only a resource that an earlier statement declared. A binding such as the role
  assignment resolves after every statement, so its order does not matter.
- A second assignment of the same role to the same identity, on another scope, needs a name of its own. The derived
  name is the identity, then the role.

**What `Build()` checks** is in §7.5: a required resource that is missing, a name that breaks the rule, two models for
one application. `Build()` is synchronous and runs no definition's `ValidateAsync`.

**What starting the AppHost checks.** Decided on 2026-12-08: an AppHost runs the checks before it deploys. When
`Application` starts, it runs every definition's `ValidateAsync`. With no error it calls the runner. With one or more
it throws, and the runner is never called:

```text
The application model has errors, so it was not passed to the runner:
{resource id}: {code} at {path}: {message}
{resource id}: {code}: {message}
```

Mine: the exception is an `InvalidOperationException` and no new public type, and a warning is not shown. The resource
manager runs the same checks again at admission, because a model can reach it from something other than this AppHost.

**Reading another application.** The model has a place for it, and your playground had the lines commented out:

```csharp
builder.AddExternalModel(context => /* a Task<IResourceModel> for the other application */);

// in a callback
var catalog = context.RemoteModels.Single(/* by tenant and application */);
var catalogWeb = catalog.GetResourceOfType<WebResource>().Single(resource => resource.Name == "catalog-api");
resource.Properties.UpstreamUrl = catalogWeb.ReferenceUrl(catalog.Tenant.Name, catalog.Application.Name);
```

The AppHost obtains the other application's model, picks a resource from it, and stores a reference to one of its
outputs. **[Certain]** The reference is written into the document and nothing gives it a value at a deploy (§4.3).
Where the other model comes from is open: from the other application's resource manager, by my reading, which needs a
call that returns a deployed model and its outputs (§5.2).

### 11.3 A local run

**[Certain]** Nothing runs locally today. The playground was the only local run: the AppHost built a resource manager
in its own process, every provider was a mock that printed, and nothing started. It is deleted (§12.2). The in-process
platform that ran programs on threads was written against removed types, never built against this model, and is
deleted (§0).

**Mine:** a local run is a tenant like any other. The AppHost's process builds a `ResourceManagerHost` with a local
platform and deploys to it, exactly as the playground did, and the local platform's workload provider starts each
program. Nothing about a local run is then special to the model: the same deploy rule, the same order, the same
checks. This is row 3 of the questions document.

What November settled for a local run belongs to that local platform, and is open with it: one instance of a program
whatever its count says, loopback ports, a development certificate, and what happens to a resource the local platform
cannot run. `SelectPlatform` already answers the last one: a resource of another platform is skipped (§7.4).

### 11.4 Where the surface came from

- **Sections** are your decision of 2026-11-18. You had read the first example and said: "At first glance I don't know
  what comes first and what APIs belong to which section such as networking or workloads and what platform they apply
  to."
- **A resource's workload is predefined.** The same day you asked for "a declarative coding design where Workloads are
  predefined for given resource", with an escape hatch for the developer who wants more control. §7.10 has the kinds
  of resource that answer it.
- **The project as a type argument and the callback** are your decisions of 2026-11-24: "Okay I like this design!
  Let's use it."
- **The surface in the branch is the one you wrote in December.** It has one form, the callback
  `(context, resource) => { ... }`, on verbs named for what they add: `AddProject`, `AddRoleDefinition`, `AddGateway`.

**[Certain]** November's second form, an object written as `new() { ... }`, has no code in the December model. A
resource is a class with a `Properties` object that the callback fills, and no verb takes an object. **Mine:** it
stays out. An object form needs a second type per resource whose only job is to be copied into the first.

November's text also carried reading rules, counts and rejected spellings for the surface I had written. They
described that surface and are in the archived text. The BookStore example is written on it and does not compile
against this model (§0).

### 11.5 Commands, images, and what an AppHost does not do

November gave the AppHost four commands: `run`, `emit`, `what-if` and `deploy`. December has none. `dotnet run` on an
AppHost builds the model and calls its runner.

| November | December |
| --- | --- |
| `run` | A runner that deploys to a resource manager built in the same process (§11.3) |
| `emit` | A runner that writes the document. The serializer exists (§4.2). No such runner is built |
| `deploy` | A runner that calls `DeployAsync` on a client. `ResourceManagerClient.Create(address, tenant, credential).AsRunner()` deploys over HTTP (§5.2) |
| `what-if` | Not built. A preview of a deploy was proposed and never decided (§6.1) |

**Mine:** commands stay out until two runners have to live in one AppHost. A program that picks its runner from its
arguments covers that with no new type.

**[Certain]** **Nothing builds an image.** The document carries a program's project path and assembly name (§4.2), and
the web provider hands both to the workload it plans. November published each project as a container before a deploy,
and wrote the image's digest into the document, so that a resource manager only ever received images. That step has no
counterpart: nothing turns a project path into something a cluster can pull, and a real workload provider cannot be
written without it.

**Who does it is decided (2026-12-08).** There are two paths. By default the AppHost calls a build target of the SDK,
which builds the image of each project the AppHost references. A company may instead build and push the containers
in its own pipeline, to its own registry, and then the AppHost only publishes the model to the resource manager.
Neither path is built, and where the default path pushes an image is open.

**Open on the pipeline path:** a program resource has no property for an image that already exists, and nothing says
how the AppHost learns the references the pipeline pushed. **Mine:** a file the pipeline writes, with one digest for
each project, which the AppHost reads (§15.2). What switches an AppHost from one path to the other is open too. The
low-level section already takes an image directly:
`builder.Workloads.Add("worker", "registry.example/worker:1")`.

---

## 12. Build and rule impact

### 12.1 The order of the three roots

**Decided on 2026-12-07.** Your words: "I created a three tier dependency hierarchy that I thought was clean
`libraries -> resources -> farbic`". The card you answered the same day chose "Fabric on top, limited": "Only the
resource manager side of fabric may reference resources. Nothing under resources references fabric."

| A project under | May reference | May not reference |
| --- | --- | --- |
| `libraries/` | `libraries/` | `resources/`, `fabric/` |
| `resources/` | `libraries/`, `resources/` | `fabric/` |
| `fabric/`, the model side | `libraries/`, the model side of `fabric/` | `resources/`, the resource manager side |
| `fabric/`, the resource manager side | `libraries/`, `fabric/`, and `resources/` | |

**Mine:** the resource manager side is `Fabric.ResourceManager.Hosting` and every `Fabric.ResourceManager.<Area>`. The
contracts project `Fabric.ResourceManager` stays on the model side, because an AppHost's runner references it and an
AppHost must not carry a resource area.

**[Certain]** Nothing uses the permission yet. No fabric project references a project under `resources/` today. The
first to do so is the resource manager's host, when the listener and the database are written (§5.1).

### 12.2 The layout under `fabric/`

```
fabric/
├── Core/
│   ├── Assimalign.Cohesion.Fabric/                           the model
│   ├── Assimalign.Cohesion.Fabric.Application/               IApplicationRunner and the AppHost contracts
│   ├── Assimalign.Cohesion.Fabric.Application.Hosting/       ApplicationBuilder, Application
│   ├── Assimalign.Cohesion.Fabric.Platforms/                 PlatformName, IPlatformResource, SelectPlatform
│   ├── Assimalign.Cohesion.Fabric.ResourceManager/           provider, platform, client, access check, verbs
│   └── Assimalign.Cohesion.Fabric.ResourceManager.Hosting/   ResourceManagerBuilder, ResourceManagerHost
├── Identity/                                                 Fabric.Identity, Fabric.ResourceManager.Identity
├── Networking/                                               Fabric.Networking, Fabric.ResourceManager.Networking (parked)
├── Programs/                                                 Fabric.Programs: ProgramResource, IProgramProject, AddProject
├── Storage/                                                  Fabric.Storage, Fabric.ResourceManager.Storage
├── Web/                                                      Fabric.Web, Fabric.ResourceManager.Web
└── Workloads/                                                Fabric.Workloads, Fabric.ResourceManager.Workloads
```

Seventeen projects have source. Sixteen are built and shipped, and one is parked (§12.5). Most have `tests` and `docs`
beside `src`, like a library.

**What changed on 2026-12-07.** Each was made in a copy outside your tree first. All **[Certain]**:

- **`Fabric.Platforms` is a Core project.** Decided: "Fabric.Platforms should move under fabric/Core/." It was a
  folder of its own beside the areas. The other Core projects reference it, so the move let an exemption go (§12.3).
- **The playground is deleted.** Decided: "In regards to the _playground we can delete that." It held three projects
  and seventeen files, five of them never committed. It was the only run of a model from end to end, and it held the
  only runner that deployed to a resource manager (§11.1).
- **Three project files took their folder's name. Mine.** The folders were then named `Fabric.<Area>.ResourceManager`.
  The project files inside Workloads, Storage and Networking were still named `...ResourceProvider`, and so were their
  tests. The test projects of the three area models were still named `...ResourceModel.Tests`. All are renamed, with
  their root namespaces, references, solution entries and workflow entries. Code in the area models still declares
  namespaces that end in `.ResourceModel`. They are yours, and they are left as they are.
- **`InProcess` is deleted.** Decided: "Delete it InProcess but we will need to reimplement at a later date". It was
  written against removed types, it did not build, and it referenced four projects that no longer exist. I had kept it
  as source, built by nothing, because you had not named it. Its folder is gone with its 21 files, and so are its
  entries in both solution files, its line in the release inventory and the reference to it in the tests of Programs.
  A local platform on this model is step 9 of §13.
- **`Fabric.Hosting` is `Fabric.Application.Hosting`.** Decided (§1.1). The folder, both project files and every
  reference carry the new name.
- **`fabric/_old` is gone.** It held the earlier projects, and two project files in it shared a name with a live
  project, which a project reference resolves by file name. You allowed its deletion on 2026-12-07 (§1). It was
  removed with its 38 lines of the fabric solution file.

**What changed on 2026-12-08.** Built and tested on .NET 10 before the pull request that carries it. All
**[Certain]** unless marked:

- **An area's resource manager project is `Fabric.ResourceManager.<Area>`.** Decided: "the output assembly should be
  inverted to `Assimalign.Cohesion.Fabric.ResourceManager.<Area>`. This will make the import cleaner", and then the
  card "Rename folders and projects too". Five projects are renamed, the parked one of Networking with them: the
  folder, both project files, the root namespace, every namespace declared under it, every reference, both solution
  files, four workflows, the release inventory and the documents. The assembly and the package follow the project
  file. Why the card: a project reference resolves by file name, the release inventory takes the package id from the
  folder name, and two boundary rules read a fabric project's file name as its assembly name. Inverting the assembly
  alone would have broken the first two and blinded the third.
- **What the import gains.** A provider's namespace now sits under `Assimalign.Cohesion.Fabric.ResourceManager`, so
  its files need no import for the resource manager contracts or for the model. Thirteen files lost one. What it
  costs: the namespace no longer sits under the area's, so a file there imports its area's model, which it did not
  before. Three files gained one.
- **`Fabric.Web.Application` is removed.** Your commit of 2026-12-08. Its section is the `Web` property of §12.7.
- **`Fabric.Storage.Application` is removed. Mine.** You asked whether it is still needed, and I answered no. Its
  section, `builder.Storage`, and `VolumeSize` are in `Fabric.Storage`, with their tests. `StoragePermissions`, a
  class of permission names nothing read, and `VolumeDeclaration`, the object form `new() { Size = "10Gi" }`, are
  gone. The second follows M18 of §15.2. `AddVolume(name, size, configure)` and `AddVolume(context => ...)` remain.
- **No area has an `Application` project now.** Every area keeps its section in its model project, which ends the
  difference this section used to name.

### 12.3 The build rules

The rules live in `build/Targets/Build.Rules.targets` and fail the build. **[Certain]**, as the branch has them: three
boundary rules apply inside `fabric/`.

| Rule | Says | In this branch |
| --- | --- | --- |
| **COHLIB001** | No project under `libraries/`, `fabric/` or `sdks/` references or resolves a project under `resources/` | Unchanged |
| **COHFAB002** | The shared model references no other fabric project. An area's model may reference the shared model and other areas' models. Every other project under `fabric/Core/` stays inside Core | As it is in your last commit. The exemption I had added, so that Core could reference `Fabric.Platforms` in a folder of its own, went with the move. The pattern that finds an area's model still sets a folder named `InProcess` apart, and no such folder exists now |
| **COHFAB003** | Inside `fabric/`, only the two hosting projects depend on the shared host libraries and on dependency injection, and no shipped fabric project references the AppHost's hosting project | One exemption, which you accepted: `Fabric.ResourceManager.Hosting`, "the resource manager's composition root", may use the shared host. Decided: "As for the shared host that is fine". The playground's exemption went with the playground. The rule names `Fabric.Application.Hosting` after the rename, and its comment and its error texts name both hosting projects |

**What the rules do not say yet.** Each follows from a decision, and none is written:

| Needed | From | Today, in this branch |
| --- | --- | --- |
| Nothing under `resources/` resolves a fabric assembly | The order of the roots (§12.1) | COHRES005 says it, with exemptions for November's projects under `resources/`: `ResourceManager.Hosting`, an area's `<Area>.ResourceProvider`, and the framework producers of a ResourceManager area. The December design puts none of them there. The exemptions go, and so does COHRES006, which is a rule about that `ResourceProvider` |
| The resource manager side of fabric may reference a resource area | §12.1 | COHLIB001 refuses it for every project under `fabric/`. Nothing trips it yet. It bites when the listener is added |
| The model side of fabric references no resource area and no resource manager project | §12.1 | COHLIB001 covers the first half. Nothing covers the second |
| No public signature of the model names a System.Text.Json type | Row 9 of the serialization design | Not built (§0) |

**One reference that a rule already allows.** `Fabric.ResourceManager.Web` references `Fabric.Workloads`, to plan its
child, and `Fabric.Identity`, to read the binding. COHFAB002 puts no limit on an area's resource manager project, so
it may reference another area's model. No build rule fired.

Relaxing or adding a rule is your decision each time, and the rule, its rule document and the area's README change in
one commit.

### 12.4 The rule documents and the project documents

Decided on 2026-12-07: "Go ahead with rewriting the fabric rule document and README". All **[Certain]**, read in the
copy:

- **`.claude/rules/fabric.md` is rewritten onto this model.** It has the layout of §12.2, the kinds of project
  an area holds (three then, two since 2026-12-08), the order of the roots, a table of the six build rules that touch fabric as the targets file has
  them, the one standing exemption, the parked code, and the steps that wire a new project. Its code rules are the
  ones the compiled code bears out. Every rule about a removed type is gone: `FabricRef` and `FabricValue<T>`, the
  driver and provider contracts, `FaultCode`, `ResourceUid` and the glossary of declarations.
- **Mine: it states the order of the roots as you decided it, and says the build is behind.** The file is the coding
  standard that loads for every session that touches a fabric file. COHLIB001 is stricter than your decision, and
  COHRES005 is looser (§12.3). Nothing in the tree uses the difference today.
- **`.claude/rules/general-rules.md` changed in three places.** The paragraph on fabric namespaces lists the root
  namespaces the project files pin. An example that named the `...ResourceProvider` packages names `Fabric.Identity`.
  A sentence that held up four removed declaration interfaces as a precedent is deleted. `.claude/CLAUDE.md` changed
  by one line, about what lives under `fabric/Core/`.
- **`fabric/README.md` is rewritten** as the area's card: a map of the projects, seventeen now, with the role of each and
  whether it ships, one diagram of the references between the project families, the dependency rules in words, the
  parked code, what is not there yet, and a link to this document.
- **Project documents.** On 2026-12-07 false statements were fixed and stale passages marked in the documents of the
  AppHost's hosting project, Workloads, the resource manager project of Workloads and Programs. The port of 2026-12-08
  rewrote the documents of Workloads, Storage and Networking onto the code as it is. It corrected the documents of the
  resource manager projects of Workloads and Storage and of the AppHost's hosting project where it changed what they
  say. On 2026-12-08 the documents of Programs and of the resource manager project of Workloads were rewritten onto
  what ships. Each names, in one line, the excluded source it used to describe.
- **The shape of a resource type is in the rule file. Mine.** You decided the shape (§4.4). On 2026-12-08 I added one
  bullet to the code rules of `.claude/rules/fabric.md` that states its four parts, so that a later session keeps to
  it, and `fabric/README.md` has a section on it. The rule about hidden JSON now names one exception, the generated
  value types, because `StorageJsonContext` is gone.
- **The design rules are in the rule file.** On 2026-12-08 `.claude/rules/fabric.md` gained a section with the four
  rules of §12.7 and your three examples, and its naming section states the inverted name. `fabric/README.md` gained a
  section with a table of every category, ID helper and section. The paragraph on fabric namespaces in
  `general-rules.md` names the one exception the rules make (§12.7).
- **Every shipped project has an `OVERVIEW.md` and a `DESIGN.md`.** Eighteen were missing and were written on
  2026-12-08: both documents of the root project, `Fabric.Application`, `Fabric.Platforms`, `Fabric.ResourceManager`,
  `Fabric.ResourceManager.Hosting`, `Fabric.ResourceManager.Identity`, `Fabric.Web` and `Fabric.ResourceManager.Web`,
  and the overview of `Fabric.Application.Hosting` and of `Fabric.Identity`. Both solution files list them. Each
  example was compiled and run in a temporary test project, which found two that did not compile, and each diagram
  was parsed. The documents of the parked `Fabric.ResourceManager.Networking` are untouched and describe parked code.
- **What the documents state as gaps.** Writing them against the code found four things that no other section
  says. The Web provider plans a workload from the program and the identity only, so a Web resource's `Cors` and
  `UpstreamUrl` are validated and stored and reach nothing. The Web provider reports `Ready` even when its workload
  reported `Pending`. The output `url` that the Web provider reads from a workload is a convention no contract
  names. `AddIdentityProvider` returns the builder interface, whose `Build()` returns `IResourceManager`, so a chain
  that includes it does not end in a `ResourceManagerHost`.
- **Package descriptions.** The project file of `Fabric.Application` still describes AppHost declarations. Those of
  `Fabric.ResourceManager` and `Fabric.Web` have no description.
- **`fabric/ROLES_PROPOSAL.md`** cites this document by line number and by the numbers of its decisions 40 to 45. Both
  are November's. It is untouched.
- **In `cohesion-platforms`**, `.claude/CLAUDE.md` and `platform-areas.md` describe the gateway pairs of the model
  before v2. They are rewritten with the first platform package for this model (§7.2).

### 12.5 Solutions, CI and packaging

A fabric project is found by name, built by its area's workflow, and listed in the release inventory. All three were
redone on 2026-12-07 for the tree of §12.2. All **[Certain]**, built and run in the copy:

- **Both solution files are written again from what is on disk.** Every project that builds is a project in the fabric
  solution and in the root solution. A parked project file is listed as a file, so a solution builds nothing that is
  parked.
- **Seven workflows build sixteen projects.** `fabric-core.yml` builds the six Core projects. `fabric-identity.yml`
  and `fabric-web.yml` are new. `fabric-networking.yml`, `fabric-programs.yml`, `fabric-storage.yml` and
  `fabric-workloads.yml` build their area's projects. `fabric-hosting.yml` is deleted, because `fabric-core.yml`
  builds its project. `fabric-inprocess.yml` is deleted with its project.
- **The release inventory lists sixteen fabric projects:** every project with source except
  `Fabric.ResourceManager.Networking`. The inventory check passes in both directions, and each of the sixteen packs
  with every dependency in the inventory. A package ships only if a workflow builds and tests it, so fabric can ship
  from this branch on.
- **Two of the sixteen have no test project that runs.** `Fabric.Programs` has tests that are parked, so its
  workflow builds it and tests nothing; the tests of `Fabric.Web` run its `AddProject` since 2026-12-08.
  `Fabric.Application` holds four interfaces and no behaviour, so it has no test project: `ApplicationContractTests`,
  in the tests of `Fabric.Application.Hosting`, exercises the interfaces through their one implementation.
  `Fabric.Platforms` and `Fabric.ResourceManager.Web` have test projects since 2026-12-08.
- **The ten compile errors in the tests of the branch are fixed.** Nine were in the tests of the AppHost's hosting
  project and one in the tests of Identity. `ApplicationBuilder` implements `AddResource`, `ConfigureModel` and
  `Build` explicitly, and `Application` implements `StartAsync` explicitly, so the tests now call them through the
  interface. No assertion changed.

**Parked code.** Two sets are written against removed types. **[Certain]** None is built, by a solution, a workflow or
a release:

- **`Fabric.ResourceManager.Networking`, source and tests.** Its project file removes every source file from the
  build, with the comment "Preserve the previous AppHost implementation as reference". That is your project file. The
  project is not packable, and the release inventory lists it as excluded with a reason.
- **The tests of `Fabric.Programs`,** nineteen tests. Their project file keeps its older name,
  `...Fabric.ResourceModel.Programs.Tests`. CI builds `<project>.Tests` whenever a file of that name exists, and the
  older name keeps it from being found. These tests and the tests of Networking's resource manager project also
  compile two files from a `Hosting/tests/TestObjects` folder that does not exist.

Porting or deleting them is open (§15.5).

**The branch went back to .NET 10, and main moved on 2026-12-08.** **[Certain]** Your checkpoint commit of 2026-12-03
set `global.json` to SDK 11.0.100 and `build/Targets/Build.TargetFramework.props` to `net11.0` with the language version
`Latest`, and nothing else followed. The version follows the target framework, so it became `11.0.0-preview.1`. On the
commit the pull request was opened on, six workflows failed, and all six pass on main: the release policy tests, the
CLI, the templates, the CI packages, the SDK smoke and Database. Two fail where a test expects `10.0.0-preview.1`, and
two on a `net10.0` test project that cannot reference `net11.0` projects. **[Likely]** The templates and the CI packages
fail for the same reason: their consumers are pinned to .NET 10 and could not find the reference assemblies of the
frameworks the branch built. **[Certain]** Every other workflow passed, the seven of fabric among them. Decided on
2026-12-07: "Yes for item 1", to my question whether both files go back so that .NET 11 gets its own pull request. Both
files had main's content again. In the copy, on SDK 10.0.404, the fabric solution builds with no error, the 180 fabric
tests pass, the 140 script tests pass, the CLI's 25 tests pass, and the framework closure tests that failed on the pull
request pass. The move was made on 2026-12-08, in a pull request of its own that you merged after this one.
`global.json` names SDK 11.0.100 and the target framework is `net11.0`. After it, on SDK 11.0.100, the fabric solution
builds with no error and the fourteen fabric test projects pass on `net11.0`. `cohesion-platforms` still targets
`net10.0` and has to follow (§15.5).

**`docs/DEPENDENCIES.md` is generated again** from the tree of §12.2, and its own check passes. It reads 584 project
files in 46 areas. **[Certain]** The four references that named no project were in `Fabric.InProcess` and went with
it. With the fixture project of the generator's test it reads 585.

**Found and left alone.** **[Certain]** The root solution lists one file outside fabric that is not on disk,
`.github/workflows/library-application-model.yml`. It was so before this branch.

### 12.6 What a deployed program needs from the build

November listed three things. None is built for the December model, and each is open:

- **An SDK for an AppHost and one for a resource manager program** (§7.8). The playground referenced the fabric
  projects directly and wrote its `Projects.PlaygroundWeb` type by hand. Since 2026-12-08 that type is generated
  (§11.2). The build step that feeds the generator ships in the `Fabric.Programs` package, as a `buildTransitive`
  file, until an AppHost SDK exists to carry it. A project inside this repository imports the file by path, because
  a project reference does not bring a package's build files.
- **A framework pair for the resource manager,** which ships the Web and Database assemblies that its host references
  privately (§5.1).
- **Publishing a program as an image** (§11.5).

The runtime contract, the `COHESION_*` variables a platform hands each program, is untouched by this design. What a
program reads from its resource manager at run time is open with the agent (§5.5).

---

### 12.7 The design rules for an area

Decided on 2026-12-08 (§1.1). You gave four rules and an example for each of the first three. Web and Identity
already had the first three by your hand. Storage, Networking and Workloads have them with the pull request of
2026-12-08. All **[Certain]** unless marked.

**Rule 1. A resource ID helper is a static extension method on `ResourceId`.**

```csharp
extension(ResourceId)
{
    public static ResourceId GetWebAppId(ResourceName name)
    {
        return new ResourceId(name, ResourceCategory.WebApp);
    }
}
```

`VolumeResource.GetId(name)` was the one static `GetId` left, and it is gone. Six helpers are new.

**Rule 2. A category is a static extension property on `ResourceCategory`.**

```csharp
extension(ResourceCategory)
{
    public static ResourceCategory WebApp => new("cohesion.web", "app");
}
```

The three classes `StorageResourceTypes`, `NetworkingResourceTypes` and `WorkloadResourceTypes` are gone. Each held
its categories in static properties, built once. The resource types, the two provider bases and the tests read the new
members.

**Rule 3. A program resource is declared through the program resource builder.**

```csharp
extension(IResourceModelBuilder builder)
{
    public ProgramResourceBuilder<WebResource, WebResourceProperties> Web
    {
        get
        {
            return new(builder, (name, _) => new WebResource(name));
        }
    }
}
```

Nothing changed for this rule. Web is the only program resource in `fabric/` today, and it had the pattern.

**Rule 4. An area's resource manager project is `Fabric.ResourceManager.<Area>`.** §12.2 has what was renamed.

**What every area has now.** One public static partial class per area model, in `src/Extensions/`, holds all three
kinds of member:

| Area | Category member | Category | ID helper | Section |
| --- | --- | --- | --- | --- |
| Identity | `Identity` | `cohesion.identity/identity` | `GetIdentityId` | `builder.Identity` |
| Identity | `IdentityRoleDefinition` | `cohesion.identity/roleDefinition` | `GetIdentityRoleDefinitionId` | |
| Identity | `IdentityRoleAssignment` | `cohesion.identity/roleAssignment` | `GetIdentityRoleAssignmentId` | |
| Networking | `NetworkingExposure` | `cohesion.networking/exposure` | `GetNetworkingExposureId` | `builder.Networking` |
| Networking | `NetworkingGateway` | `cohesion.networking/gateway` | `GetNetworkingGatewayId` | |
| Networking | `NetworkingEgressGateway` | `cohesion.networking/egressGateway` | `GetNetworkingEgressGatewayId` | |
| Networking | `NetworkingEgressRule` | `cohesion.networking/egressRule` | `GetNetworkingEgressRuleId` | |
| Storage | `StorageVolume` | `cohesion.storage/volume` | `GetStorageVolumeId` | `builder.Storage` |
| Web | `WebApp` | `cohesion.web/app` | `GetWebAppId` | `builder.Web` |
| Workloads | `Workload` | `cohesion.workloads/workload` | `GetWorkloadId` | `builder.Workloads` |

No category string changed, so no document changes and no stored state is affected.

**Decided on 2026-12-08, after these rules were first built:**

- **A name is the area and then the type.** You named `WebApp` and the three of Identity. I named the others after
  them (`StorageVolume`, `NetworkingGateway`). A second, independent read of the rules chose the type alone, I asked,
  and you first answered "Shorten the prefix", so five members and their helpers lost the area. When I then asked
  whether your four lose it too, you looked at the code and reversed the choice: "They should all be prefixed". The
  five carry the area again, as in the table. No category string changed in either direction. What the area in front
  buys: every category is a member of the one type `ResourceCategory`, so two areas with a gateway or a volume of
  their own cannot claim one name.
- **Workloads keeps its own section.** Your rule: separate when a workload can be used without a program, combined
  otherwise. It can be. `WorkloadResource` runs an image or a project, so it derives from
  `Resource<WorkloadResourceProperties>`, and its `Program` is null for an image. The section's project method is
  now `AddProject<TProject>`, so a project is declared with the same call in Web and in Workloads.

**Four readings are still mine:**

- **`Identity` and `Workload` say the area once.** By the rule they would read `IdentityIdentity` and
  `WorkloadsWorkload`. `Identity` is your hand and `Workload` follows it: where the type repeats the area, the name
  says it once.
- **Rule 3 covers programs only.** Your sentence says "for programs". A volume, a gateway and an exposure are not
  programs, so Storage and Networking keep a section type of their own behind the same kind of property.
- **The class declares the namespace `Assimalign.Cohesion.Fabric`.** Yours for Web does, in a project whose root
  namespace is `Assimalign.Cohesion.Fabric.Web`. The general rule says a file under `Extensions/` declares its
  project's root namespace. I wrote the exception into both rule files, and each class says so in a comment.
- **Networking's lookups stayed where they were.** `GetGateway`, `GetEgressGateway` and the two reference lookups on a
  model are in the same class as the categories. Their two exception messages moved into the project's resource file.

**One thing the pattern changes, [Certain].** `ResourceCategory` is a class, and its constructor joins the two strings
and checks the result. The removed classes did that once per category. A member written `=> new(...)` does it on every
read. The reads are few: one for each resource that is constructed, one for each provider that is registered, and one
for each type added to a serializer context. The deploy loop finds a provider through `ResourceId.Category`, which
already builds a new object on each read. Your example has the arrow form, so the code has it. A static field behind
each member would give back the single object and change nothing a caller sees.

## 13. The order of work

Your rule of 2026-11-24 still sets the order: "Let's not get ahead of ourselves before we even have at least a basic
provisioning with the ResourceManager and AppHost." A basic provisioning is one storefront that runs on a cluster
after one `dotnet run`. The order below is mine, and each step names what it proves.

| # | Step | Proves | Needs first |
| --- | --- | --- | --- |
| 1 | Finish the branch. Done on 2026-12-07: the commit the pull request was opened on, then the return to .NET 10 and the removal of `InProcess` (§12.5). Your review in the pull request and the merge are left | The branch holds one model, and main can build the fabric packages | Your merge |
| 2 | A resource manager is told its tenant and refuses another | Your decision that one resource manager serves one tenant | Your word on how it is told (§9.6) |
| 3 | The types of Workloads, Storage and Networking read and write themselves. Done on 2026-12-08, inside this pull request, with the shape of §4.4 | A model with a volume or a gateway can travel | Nothing |
| 4 | A project becomes an image | A workload has something to run (§11.5) | The SDK build target the AppHost calls, which is the default, and the pipeline path, where the AppHost only publishes the model. Decided on 2026-12-08, and neither is built (§11.5) |
| 5 | A Kubernetes platform package: a workload provider, then an identity provider | Something reaches a platform, and the first token is read (§0, §10.6) | Steps 3 and 4. The package's name (§7.8) |
| 6 | The listener, the HTTP client, and the wire form of a change and a verb | A model crosses a process boundary outside a test (§5.2) | The framework pair, or public references (§5.1) |
| 7 | The database store, with a version number in the document | A resource manager survives a restart and an upgrade (§5.3, §7.7) | Your answers on the two gaps of §5.3 |
| 8 | Installing a resource manager on a cluster | A tenant can be created by someone who is not us (§9) | Steps 5 to 7 |
| 9 | A local platform, written again on this model. `InProcess` is deleted, and you wrote that "we will need to reimplement at a later date" | A local run starts programs (§11.3) | Step 3 |
| 10 | `Fabric.Database` and `Fabric.IdentityHub` | A resource with a stateful child (§8) | Steps 5 and 7, and the default lock |
| 11 | The SDKs, the hold, predefined roles, a preview of a deploy | What November decided and December has not reached | Each has its own section |

Steps 1 to 5 are the basic provisioning. Everything after step 5 is easier to decide once a storefront has run, which
is what your rule says.

**What you named next.** On 2026-12-07 you wrote that after the merge you "begin the cohesion-platforms work to start
implementing the Kubernetes and Docker functionality". That is step 5, and it began on 2026-12-08, before this pull
request merged: pull request 39 of `cohesion-platforms` (§0). Three things about it:

- **Its pin has to move twice. [Certain]** `cohesion-platforms` consumes this repository as packages, at one pinned CI
  build. Pull request 39 is pinned to a build of this pull request from before the port. It moves first to a build
  after the port, because it uses types the port removed, and then to a build of main after the merge, because the
  packages of a pull request are deleted when it closes. It targets `net10.0`, as this branch did. Main targets
  `net11.0` since 2026-12-08, so **[Likely]** it moves to .NET 11 with the pin to a build of main (§12.5).
- **A model that holds a workload can now be written to a document** (step 3). It still cannot leave the process: the
  listener and the HTTP client are step 6. A test builds a `ResourceManagerHost` with a platform in its own process,
  as the playground did with mocks.
- **It has nothing to run without step 4. [Certain]** A planned workload carries a project path and an assembly name,
  and nothing turns them into an image (§11.5). By its own notes, pull request 39 takes the image of each program as
  an option that someone fills in by hand.

**What I would not do first:** the listener and the database. They are the largest pieces, they bring the cross-root
references and the framework pair with them, and nothing they add is visible until a platform runs a workload.

---

## 14. The biggest risks

Ordered by how much each can cost.

1. **Nothing has met a platform. [Certain]** Every claim about a deploy rests on mocks. **[Likely]** The first real
   provider will change the plan, the reconcile result and the diagnostics, because a real platform is slow, partial
   and eventually consistent, and every mock answers `Ready` at once. `Pending` exists as a state, and no provider has
   ever returned it.
2. **A name is the identity. [Certain]** A resource deleted and created again under the same name inherits every grant
   and every reference that pointed at the old one. A rename is a delete and a create, which for a database means the
   data. The default lock is the guard, and it has no code (§4.1, §8.6).
3. **The document has no version and an unknown field is fatal. [Certain]** The first rename of a property breaks
   every stored document. This is cheap to fix now and expensive after the first tenant exists (§7.7).
4. **One tenant per resource manager multiplies what you operate. [Likely]** An enterprise with an internal and an
   external tenant, each in three stages, runs six resource managers, each with its own store, its own upgrade and its
   own install. That is the price of a hard boundary, and it lands on the installer, which does not exist (§9).
5. **The resource manager's account is powerful. [Certain]** On Kubernetes it holds `escalate` and `bind`. Every
   provider runs in its process with that account, and nothing isolates one provider from another (§7.6, §9.4).
6. **A deploy undoes a change silently. [Certain]** You decided this, and its cost is unchanged: on-call learns that a
   pull request was needed when the next deploy removes the fix. The hold is the only protection, and it has no code
   (§6.1).
7. **Nothing applies a resource outside a deploy. [Certain]** A changed output, an upgraded provider and a drifted
   platform object all wait for the next deploy. November's reconciler has no successor (§6.2).
8. **Values typed `object` cross the client interface. [Certain]** A change and a verb work in one process. Over a
   wire each needs a typed reader, and NativeAOT forbids the reflective one (§5.2, §6.3).
9. **Children are one level deep. [Likely]** IdentityHub with a hidden database is the first resource that wants two.
   Either its provider learns how a database runs, or the deploy loop learns to recurse (§8.3).
10. **Nothing leaves the application. [Certain]** A reference to another application is written and never resolved,
    and a reference to another tenant is to be refused. An application that needs a URL from another one gets it from
    configuration today (§4.3, §11.2).
11. **The hidden parts of the build. [Likely]** Private references from the resource manager's host to two resource
    areas need a framework pair that ships the hidden assemblies, and a rule that today refuses the reference. The
    failure without them is a missing assembly at run time, in every program that hosts a resource manager (§5.1,
    §12.3).

---

## 15. Decisions

### 15.1 Decided in December

Each row is your decision. §1 has the words.

| # | Decision | Decided | Written in |
| --- | --- | --- | --- |
| 1 | You write the fabric abstraction, and the design follows your code | 2026-12-05 | All of it |
| 2 | The build creates each resource's definition, and the type names it | 2026-12-06 | §4, §6.1 |
| 3 | Ids are split by scope and made of names. Tenant and application GUIDs are gone, and names are unique | 2026-12-07 | §4.1 |
| 4 | A typed reference to a resource declared on another statement | 2026-12-07 | §11.2 |
| 5 | A change through the API: a writable list on the type, a switch on the resource, changed properties only, validated and applied like a deploy. Verbs that are not state stay verbs | 2026-12-07 | §6.1 |
| 6 | The resource manager design, eight answers: one client interface, a web resource runs through a child of its plan, one platform per resource manager, the store, the identity provider, both Actions projects removed, the listener and the database inside the host as private references behind a facade | 2026-12-07 | §5, §7 |
| 7 | The order of the roots: libraries, resources, fabric. Only the resource manager side of fabric references resources | 2026-12-07 | §12.1 |
| 8 | The resource manager's host type is `ResourceManagerHost` | 2026-12-07 | §5.1 |
| 9 | The identity design, ten answers: the Kubernetes mapping, one permission format, the credential, the right to deploy from the platform, the access interface and `AsCaller`, the workload's identity, role ids, `RoleValue`, a scope inside the application, verbs on the client | 2026-12-07 | §10 |
| 10 | Serialization, fourteen answers: JSON by default and hidden, XML later, fabric's own reader and writer, each type reads and writes itself, unknown fields fatal | 2026-12-07 | §4.2 |
| 11 | `Fabric.Hosting` becomes `Fabric.Application.Hosting`, and the host type keeps the name `Application` | 2026-12-07 | §11.1, §12.2 |
| 12 | Rewrite this document in full | 2026-12-07 | This revision |
| 13 | The tenant replaces the environment. A resource manager serves exactly one tenant. A tenant is a hard boundary, and the application is the unit of separation inside it | 2026-12-07 | §4.3 |
| 14 | `Fabric.Platforms` is a Core project. The resource manager's hosting project may use the shared host. The playground is deleted | 2026-12-07 | §12.2, §12.3 |
| 15 | The branch is finished for a pull request into main: the rule document and the README are rewritten, one commit carries everything, and the platform packages come next | 2026-12-07 | §12.4, §12.5, §13 |
| 16 | This branch stays on .NET 10, and the move to .NET 11 gets its own pull request. That pull request merged on 2026-12-08 | 2026-12-07 | §12.5 |
| 17 | `fabric/InProcess` is deleted. A local platform is implemented again at a later date | 2026-12-07 | §12.2, §13 |
| 18 | The resources of Workloads, Networking and Storage take the shape of the Web resource, inside this pull request | 2026-12-08 | §4.4 |
| 19 | An AppHost runs every resource's checks before it deploys | 2026-12-08 | §7.5, §11.2 |
| 20 | A workload's properties are flat, like the Web resource's. Properties of a workload and of a volume may change through the API | 2026-12-08 | §4.4, §6.1 |
| 21 | The resource manager puts the resource id on each diagnostic of a deploy | 2026-12-08 | §5.4 |
| 22 | Four design rules for a fabric area: a resource ID helper and a category are static extension members, a program resource is declared through the program resource builder, and the resource manager project is `Fabric.ResourceManager.<Area>` | 2026-12-08 | §12.7 |
| 23 | The inverted name applies to the folder, the project file, the assembly, the root namespace and the package | 2026-12-08 | §12.2 |
| 24 | A category member and its ID helper are named for the area and then the type (`StorageVolume`, `GetStorageVolumeId`). The short form chosen earlier the same day is reversed | 2026-12-08 | §12.7 |
| 25 | Workloads keeps its own section, because a workload can run without a program | 2026-12-08 | §12.7 |
| 26 | A program project's SDK says which resource the project backs, and the AppHost build reads it from each referenced project | 2026-12-08 | §11.2 |
| 27 | The names and the placement of the generator of project types: the SDK property `CohesionProgramResourceType`, a `Path` relative to the AppHost's project, the class `Projects` in the global namespace with an underscore for a character a type name cannot hold, the build step and the generator in the `Fabric.Programs` package until an AppHost SDK exists, and the Web SDK as the only SDK that marks a project | 2026-12-08 | §11.2, §12.6 |
| 28 | A project becomes an image in one of two ways: a build target of the SDK that the AppHost calls, which is the default, or a company's own pipeline, after which the AppHost only publishes the model | 2026-12-08 | §11.5 |

### 15.2 Mine, until you say otherwise

The first eleven are the rows of the questions document, [Rewriting the Application Model document: your
decisions](https://claude.ai/artifact/Li8Za8ydEUsW1yMttdnTyc). A row you leave empty stays here as mine. "Defer" is an
answer.

| # | My pick | Written in |
| --- | --- | --- |
| M1 | A tenant carries nothing but its name. The rest is its resource manager's configuration | §4.3, §9.2 |
| M2 | A reference to another tenant is refused at deploy | §4.3 |
| M3 | A local run is a tenant like any other | §11.3 |
| M4 | An AppHost lists no platforms. A resource manager skips the resources of other platforms and says which | §7.4 |
| M5 | Three escape hatches stay: a property on the type, a platform's own types, platform operations as verbs. The others are open | §7.3 |
| M6 | Groups leave. The scopes are the application as a whole and a resource inside it. This goes past your answer on row 9 of the identity design | §10.3, §10.5 |
| M7 | The writable list and the switch on the resource replace the narrower rights inside a write. Predefined roles stay decided and not built | §10.6 |
| M8 | Creating a tenant is installing its resource manager. A stock resource manager is one such program | §9 |
| M9 | IdentityHub's provider plans its children directly, one level deep | §8.3 |
| M10 | One version number at the top of the document | §7.7 |
| M11 | The agent, and applying a reader again when a value changes, stay open | §5.5, §6.2 |
| M12 | Dev and prod are different tenants. "PROD" survives as the host environment name only | §4.3 |
| M13 | A resource manager is told its tenant where it is built, and refuses a model of another | §9.2 |
| M14 | The store stays an internal seam of the host | §5.3 |
| M15 | The listener serves exactly the four calls of the client interface | §5.2 |
| M16 | A platform ships in two libraries, as an area does | §7.2 |
| M17 | A platform resource does not write its platform into the document | §4.2 |
| M18 | The object form `new() { ... }` stays out of the surface, and an AppHost has no commands | §11.4, §11.5 |
| M19 | The order of work | §13 |
| M20 | The three `...ResourceProvider` project files take their folder's name, `...ResourceManager`, and the three `...ResourceModel.Tests` projects take their area's | §12.2 |
| M21 | Code written against the removed AppHost surface is parked, out of CI and out of the release, and neither ported nor deleted | §12.5 |
| M22 | The two workload types are one, `WorkloadResource`, with `Image` and `Program` side by side. You chose flat properties, and the merge is how I got there | §4.4 |
| M23 | The properties that may change are a volume's `capacityBytes` and a workload's `replicas`, and no other. You answered yes to a question that asked which | §6.1 |
| M24 | A map is written as an object, and read through the new `ResourceModelReader.ReadProperties()` | §4.4 |
| M25 | The resource id goes into a member of its own, `ResourceDiagnostic.Resource`, and `Path` holds a property path only | §5.4 |
| M26 | The check at start throws an `InvalidOperationException` that lists every error, with no new public type | §11.2 |
| M27 | A gateway reference that names the application being built is local | §4.4 |
| M28 | The shape of a resource type is a bullet in `.claude/rules/fabric.md` | §12.4 |
| M29 | `Fabric.Storage.Application` is removed. Its section and `VolumeSize` are in `Fabric.Storage`, and `StoragePermissions` and `VolumeDeclaration` are gone | §12.2 |
| M30 | Each ID helper is named `Get<Category>Id`, after your `GetWebAppId`. `Identity` and `Workload` say the area once, where the type repeats it | §12.7 |
| M31 | The program resource builder is for programs. Storage and Networking keep their own section types | §12.7 |
| M32 | An area's extension class declares `Assimalign.Cohesion.Fabric`, as an exception to the namespace rule | §12.7 |
| M33 | The generator of project types lives in the fabric analyzer project, and that project's four diagnostics left in the same change | §11.2 |
| M39 | On the pipeline path to an image, the AppHost reads the image references from a file the pipeline writes, with one digest for each project | §11.5 |

Rows M34 to M38, the names and the placement of the generator of project types, left this table on 2026-12-08: you
confirmed them, and they are row 27 of §15.1.

### 15.3 Decided in November: what stands

These are yours and are not reopened. "Not built" means no code in the December model.

| Decision | Decided | Where it stands | Code |
| --- | --- | --- | --- |
| Sections, and a resource type that predefines its workload | 2026-11-18 | §7.10, §11.4 | In the branch |
| A deploy overrides a change made through the API, and nobody is told | 2026-11-19 to 2026-11-24 | §6.1 | Applied: the host keeps the last deployed model and applies each deploy whole |
| The resource manager keeps the last deployed document of each application | 2026-11-21 | §5.3 | Applied |
| References set the order of a deploy | 2026-11-23 | §5.1, §6.2 | Applied |
| No AppHost writes a wait for a resource it does not read | 2026-11-24 | §11.2 | In the branch: bindings and references are the only edges |
| A platform's error reaches the caller as data | Your answer to v1 | §5.4 | `ResourceDiagnostic`. November's fault catalog is not built |
| No mixing of platforms | Your answer to v1 | §7.2 | One platform per resource manager |
| Providers and platforms are compile-time references | Your answer to v1 | §7.2 | In the branch |
| Platform operations as verbs through the resource manager | 2026-11-24 | §7.3 | No verb exists |
| The callback, and the project as a type argument | 2026-11-24 | §11.2 | In the branch |
| "Fabric resources" as the name of the portable building blocks | 2026-11-24 | §7.10 | In the branch |
| The hold: on-call can pause a resource so a deploy leaves it alone | 2026-11-21 | §6.1 | Not built |
| The default lock on a resource that holds data | 2026-11-24 | §6.1, §8.4 | Not built |
| New roles under new names, the predefined roles, handing out a right you do not hold | 2026-11-20 and 2026-11-21 | §10.6 | Not built |
| A volume grown through the API stays grown after a deploy | 2026-11-19 | §8.4 | Not built |
| The resource manager is installed by a short-lived installer and never manages itself | 2026-11-22 | §9.3 | Not built |
| One namespace per application on Kubernetes | 2026-11-22 | §10.6 | Not built |
| One stock resource manager per platform, built in `cohesion-platforms` | 2026-11-22 | §9.2 | Not built |
| IdentityHub's database: nine answers | 2026-11-22 to 2026-11-24 | §8.2 | Not built |
| Open decisions wait until a resource manager and an AppHost provision something | 2026-11-24 | The status block, §13 | |

**Two rows of November's table, word for word.** You approved the first with the card "Yes: 29, 35 and 38", whose text
said the rows are decided as written, and the second with your message of 2026-11-21. Both stand and neither is built.
Their section numbers and their words `spec`, `metadata.hold` and `status` are November's: in December the properties
of a resource are what a deploy writes, and the hold and the state are kept by the resource manager's store.

| # | Decision | State | My recommendation | Cost |
| --- | --- | --- | --- | --- |
| 35 | What a deploy leaves alone: holds, API-made authorization entries, approvals, what the RM remembers in status | **Decided by you, 2026-11-21** (decision card, "Yes: 29, 35 and 38") | A deploy writes `spec`. It never writes `metadata.hold`, `metadata.labels` or `status`. It resets spec, and only spec, of the resources its document declares. It creates what the document adds, and it deletes a resource only when the last deployed document declared it and the new one does not. Break-glass is a hold, set by the Sensitive action `pause` with a required expiry. The hold carries the time-boxed exception with it for a holder who still holds `pause` on the held resource and holds `private/read` there, and a holder without `private/read` only stops the reconcile (§10.5; the roles design of 2026-11-21 narrowed this clause, §1). Every authorization entry records its origin, and a deploy creates, changes and removes only the entries its own document declared, a dropped lock excepted, which takes an Owner (§10.6). An action's lasting effect is on the platform, in a record the RM owns (status, or `metadata.hold` for `pause` and `resume`) or in spec, and the catalog says which; an approval is status. `restore` and `rollback-store` are refused unless the composite is held, and a write to a private child answers 404 to a caller without `private/read`. The RM and providers never write the spec of a resource that a document declares: what the RM decides once and must remember is status, so the store tier's placement pin becomes `status.tiers.store.placement` (§8.2) | A `hold` on every resource and an origin on every authorization entry. A held resource runs behind its document until `resume` or the expiry. A lock or a grant made through the API is in no file, and only `Not in code` in `what-if` shows it. A lock that denies write, or a deny, that someone made through the API refuses every deploy that changes the resource it sits on until it is removed, and with it the whole document, because admission is all or nothing, while a deploy that leaves that resource as it is stored is not stopped (§10.6): decision 34 says that a deploy never fails because of a PATCH, and I do not count a lock or a deny as one. Removing or renaming a declaration deletes the resource, and only a declared lock, a reference from another application or a `Retain` volume stands in the way (§6.1). Without this decision the next routine deploy ends a break-glass pause while the holder is still working, and nothing says what a deploy does to a lock or an incident team's grant made in a UI: this document's wording of decision 34, read literally, removes it or fails on it, and the Azure rule you named leaves it alone |
| 42 | The predefined roles: the table of §10.6, with Incident Responder, a provider's Administrator and What-If Reader new | **Decided by you, 2026-11-21**, the same | The twelve rows of §10.6. Owner gains `escalate` and `roleDefinitions/write`. Application Deployer gains `roleDefinitions/write` in its own application. Operator is as decision 29 says. Incident Responder holds `pause` and `resume` on every type. Access Administrator gains `delegate`. What-If Reader holds `environments/whatIf` and nothing else. A provider writes out its Reader, Contributor and Operator, and its Administrator holds the provider's Sensitive actions by name. `Cohesion.Database Operator` does not hold `storage/write`, which is a default you kept | Three more roles to explain. `Cohesion.IdentityHub Operator` loses `actions/*` and keeps the actions marked `Operate`, and `restore` and `rollback-store` become Sensitive. A repair below a composite takes two predefined roles from the access file, Incident Responder and Diagnostics Reader. A DBA group cannot grow a volume with a predefined role: it needs a custom role, which is step 2 (§13). A predefined role still changes at an RM upgrade, when a provider adds a type or marks an action |

### 15.4 Decided in November: what December replaced

§3.2 lists each piece and what replaced it. As decisions: the server-shaped resource manager under `resources/`, with
its route table and its SQL tables as the contract; the `uid` and the environment in the address; the envelope with an
API version on every type; drivers and capabilities; the four tiers of escape hatch; the object form of a declaration;
the AppHost's list of platforms; IdentityHub embedded in the resource manager; `Sdk.Application` and the commands of
the AppHost; groups, by my reading (M6).

The rows of November's table that carried those decisions are in the archived text, with your words and the cards.

### 15.5 Open

Nobody decided these, and none is a question to you now. Each is written where it belongs:

- The agent in a running program (§5.5), and what applies a resource outside a deploy (§6.2).
- A reconcile that fails partway, and the revision after a change (§5.3).
- The wire form of a change and of a verb (§5.2).
- Reading and granting on a child (§10.4). A deny. A wildcard in a permission.
- Sizes, placement and an instance count on an area's resource (§7.10). The other escape hatches (§7.3).
- A value that differs between two tenants, such as a public host name (§7.4).
- On the pipeline path to an image: the property that names an existing image on a program resource, how the AppHost
  learns the references, and what switches an AppHost between the two paths (§11.5).
- The installer, a resource manager's configuration, and two tenants on one cluster (§9.6).
- A preview of a deploy, one deploy at a time per application, and a rollback (§6.1).
- The names of the platform packages and the SDKs (§7.8). NativeAOT for a resource manager with a platform package
  (§7.9).
- The parked code: Networking's resource manager project with its tests, and the tests of Programs (§12.5).
- The local platform that replaces `InProcess`: what it runs, and when it is written (§11.3, step 9 of §13).
- When `cohesion-platforms` follows main to .NET 11. Main moved on 2026-12-08, in its own pull request (§12.5).
- Which SDK marks a project that backs a plain workload, so that the build generates a project type for it (§11.2).
- A check that compiles the examples of the project documents (§12.4).
- Validating the children of a plan (§7.1). Which of the two forms a keyed collection takes in a document (§4.4). What
  a deploy does with a volume that was grown through the API (§8.4).
- An `Application` project for each area, or none (§12.2).

---

## Appendix: what changed from the text of 2026-11-24

The text you approved on 2026-11-24 had 8,284 lines. It is in git history as
`fabric/APPLICATION_MODEL_RESOURCE_PROVIDER.md`.

| Section | 2026-11-24 | Now |
| --- | --- | --- |
| §0 | 22 points about the cost of the November design | 18 points about what the December code and its branch do not do yet |
| §1 | Every answer with its card and my reading | December's answers, then November's that stand. The full record is in the archived text |
| §2 to §4 | A server under `resources/`, an envelope with `apiVersion`, `uid`, environments | A host under `fabric/`, a document of resources with properties, addresses made of names, tenants |
| §5 | Routes, SQL tables, a fault catalog, the agent | One client interface, an internal store seam, `ResourceDiagnostic`. The agent is open |
| §6 | The deploy rule with `what-if`, holds and overrides in detail | The deploy rule as you decided it, the writable list, and what is not built |
| §7 | Drivers, capabilities, four hatches, dated API versions | One provider contract, a platform as a name and its providers, three hatches |
| §8 | Typed tiers, placements and generated packaging | Children of a plan, and your nine answers on IdentityHub's database |
| §9 | A system mode, a system record, a lock, upgrade and rollback of the store | Installing a resource manager creates a tenant. The rest is open |
| §10 | Groups, private children, twelve predefined roles, custom roles, escalation | Three identity resources, one permission format, one access check, one identity provider |
| §11 | Commands, the stub surface, two overloads, five reading rules | Your `Program.cs`, the runner, one callback form |
| §12 to §15 | A new root with five rules, 47 decisions | The rules on the branch and what they do not say yet, the order of work, the risks, the decisions by state |

The surface stubs, the BookStore example and the alternatives beside this document are written on the November
surface. None of them compiles against the December model.
