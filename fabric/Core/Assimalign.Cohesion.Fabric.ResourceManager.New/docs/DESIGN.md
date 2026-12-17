# Resource manager contracts design

## Ownership

Arrows show project references. Area providers implement the manager contracts. The in-process
host combines the hosting library and the in-process platform.

```mermaid
flowchart LR
    Local["Hosting.InProcess"] --> Host["ResourceManager.Hosting"]
    Local --> InProcess["ResourceManager.InProcess"]
    InProcess --> Area["Storage and Workloads providers"]
    Area --> Contracts["ResourceManager.New"]
    Other["Identity and Web providers"] --> Contracts
    InProcess --> Contracts
    Host --> Contracts
    Host --> Platforms["Platforms"]
    InProcess --> Platforms
    Contracts --> Platforms
    Contracts --> Core["Fabric Core"]
    Platforms --> Core
```

Core owns the typed resource model, scope, addresses, output references and resource codecs.
The manager owns admission, patch documents, patch validation, patch application and revision
assignment. Hosting owns delivery and HTTP (decided 2026-12-16). Resource categories and providers
are independent of the deployment's scope kind.

`IResourceManagerApplication` exposes the manager context, lifecycle and local operations.
`IResourceManagerOperations` is also the surface of a credential-bound caller. The access provider
checks a scope permission or a resource permission at the full address. A scope read returns
`ResourceScopeResult` with declared resource summaries. Listing returns visible
`ResourceScopeSummary` entries. Deploy and delete return `ResourceDeployResult`. A resource read
or action returns `ResourceReadResult`. A change returns `ResourceChangeResult`. Errors carry a
stable code and message and may include the current revision and diagnostics.

## Providers

`ResourceManagerManifest.Create` orders local dependencies, including output prerequisites,
and rejects missing endpoints, duplicate IDs and cycles. A provider plans resources it owns in
`ProviderResourcePlan.Children`. Shared dependencies remain separate declarations. Reconcile and
release receive the scoped address, typed resource, plan and available outputs in
`ProviderResourceOperationContext`. A reconcile result reports `Ready`, `Pending` or `Failed`,
diagnostics and named outputs. The host records only ready outputs. Repeated calls must be safe.

## Patches and actions

`ResourcePatchOptions` maps categories to sealed contracts for their declared properties.
`ResourcePatchDocument<TProperties>` records typed replacements. Serialized replacements use
the same contract and its configured codecs. A `ResourceChangeRequest` supplies the address,
expected revision and patch. The resulting declaration must pass whole-model admission.

The pipeline builder selects a platform and registers tenant and application actions separately.
`ResourceActionContext` carries the address, revision, detached resource, name, JSON input and
optional credential. A callback returns the native `ResourceActionResult` union of
`ResourceActionError` and `Resource`. The host compares Core documents to detect a read-only result.
Changed state needs a committed revision. The wider pipeline remains open. The current host
accepts only action contexts and throws `NotSupportedException` for other contexts.

## Snapshots and revisions

`IResourceManagerStore` reads one scope, lists a tenant's snapshots, compares and commits the next
revision, and conditionally deletes a scope. An absent scope has revision zero. Commit and delete
must compare and modify atomically. A rejected write leaves the stored snapshot intact.
`AcquireWriterAsync` gives one writer an asynchronous lease covering effects and commit across
all manager clients of that store. `GetLastRevisionAsync` returns the last assigned revision even
after a delete. A create compares against zero and must assign one more than that last revision.

`ResourceManagerSnapshot` retains the canonical scope, revision, complete UTF-8 Core manifest,
ordered `DeployedResource` entries with owner, state and Core document, and a table keyed by
`ResourceOutputReference`. Order is the actual apply order so removal can run in reverse after
restart. A provider-owned child can be absent from the submitted definitions and still needs its
own persisted document. Referenced scopes keep ownership of their resources and outputs.

The manager compares `TryCommitAsync` against the live revision. A successful publish uses the
next assigned revision. A positive proposed revision equal to the expected revision amends only
`PendingReleases`. An unsuccessful upgrade or delete keeps its revision, manifest, active
resources and outputs. A client can retry with the same precondition.

The manager reconciles before committing a replacement. It publishes the complete list of
removals in `PendingReleases` with the new revision, releases those resources in reverse apply
order and amends the list to retain only leftovers. Owners release before their children.
A release failure or cancellation after commit leaves a successful deployment with warnings.
An amendment failure yields `ReleaseAmendFailed` and leaves the published list available for
idempotent retry. Delete releases first and then conditionally removes the snapshot. An
incomplete delete returns `releaseIncomplete` and keeps the resources listed for retry.

A failed comparison or exception before commit leaves the prior removals untouched. Recovery
releases only newly attempted resources, in reverse order with an uncancelled token. It protects
existing and pending IDs and any IDs held by a winning snapshot. An unreadable winner prevents
all compensation. The manager reports `RecoveryIncomplete` for every attempted ID in that case,
or for each leftover it cannot record after a recovery failure or two lost amendments.
A failed first deployment normally leaves no snapshot. If cleanup also fails, an empty deployment
holds the leftovers at revision 1, or the next unused revision after deletion.

A provider cancellation counts as `ProviderFailed` unless its caller cancelled the supplied
token. Recovery preserves the original failure or cancellation. Storage I/O failures, access
errors, invalid stored data and malformed JSON read from storage produce `storeFailure`.
Other unexpected exceptions propagate after recovery and become HTTP 500 `serverError`.

Store implementations preserve Core documents without reflection serialization. Invalid stored
documents and missing declarations produce `storeFailure` on reads and writes, including
`ListScopesAsync`. Resource operations and lists use the native success/error union. The host
refuses any nested write through the store instance holding the lease, even for a different
scope. Reads remain available. Separate instances over the same directory must never be nested.
Providers and platforms may read the store but must leave leases and commits to the manager.
