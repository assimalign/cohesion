# Resource manager host design

## One writer per scope

A scope is either `/tenants/{tenant}` or `/tenants/{tenant}/applications/{application}`.
Each owns an independent deployment (decided 2026-12-16). A resource address pairs that scope
with a local ID. Neither deployment inherits definitions from the other.

For a write, the manager checks for a credential when access control is enabled, verifies the
tenant and only then calls the access provider. Authorization and the revision comparison happen
before provider work. The failure branch below covers operations that may already have had effects.

```mermaid
flowchart TD
    Auth["Check credential, tenant and permission"] --> Lease["Acquire the scope writer lease"]
    Lease --> Read["Read current snapshot and check If-Match"]
    Read -->|Mismatch| Stale["Reject stale revision"]
    Read -->|Match| Admit["Admit the complete model"]
    Admit --> Plan["Plan in prerequisite order"]
    Plan --> Apply["Reconcile in apply order"]
    Apply -->|Ready| Commit["Compare and commit with removals pending"]
    Apply -->|Failure| Undo["Compensate new resources only"]
    Commit -->|Failed compare or exception| Undo
    Undo --> Save["Record leftovers or warn about incomplete recovery"]
    Commit -->|Saved| Release["Release removals in reverse order"]
    Release --> Amend["Amend leftovers at the new revision and return success"]
```

The host calls `IResourceManagerStore.AcquireWriterAsync` for the target scope.
The store grants one lease per scope across all its manager clients. The manager reads the current
snapshot and checks the expected revision inside that lease. It holds the lease through actions,
provider calls and the final commit, recovery write or delete. Other scopes can proceed independently.
Custom stores must coordinate writers even when separate manager processes open the same backend.

An absent scope matches expected revision zero. Omitting the precondition also allows creation.
A delete returns the removed revision, hides the deployment from reads and lists, and retains its
last assigned revision. `GetLastRevisionAsync` returns that high-water mark, or zero for a scope
that has never been committed. Every successful publish advances it by one, even for an identical
document. Publishing revisions 1 and 2, deleting 2 and creating again yields 3. The old revision
2 can never authorize another write.

The memory store owns a semaphore per scope. The file store uses an in-process gate before each
exclusive file lock. A writer lock covers the whole operation. A separate commit lock serializes
compare-and-commit and conditional delete, including direct store callers. Both lock files persist
under `.state` so all waiters open the same file on platforms that allow unlinking open files.
Each live scope has one JSON file keyed by the SHA-256 digest of its UTF-8 canonical path. Under the
commit lock, the store verifies the expected live revision. A positive matching revision permits
an amendment to pending releases. A new deployment must use the next unused revision.
It flushes a temporary document before replacing the old one. Delete persists a small tombstone
before removing the live snapshot. If interrupted between those steps the live snapshot still wins.
A reopened store reads the tombstone when there is no live snapshot.

The snapshot contains the complete Core model document, ordered resource documents, owner IDs,
reconcile states and scoped outputs. Reads and subsequent releases recover from that snapshot
after a restart. Operational data such as open sockets and running processes stays with providers.

## Admission and effects

The host persists the entire model. Every category, including each provider-owned child, needs
a registered resource JSON converter. Provider authors must also register a converter for each
test resource and enable the `Assimalign.Cohesion.SourceGeneration.Fabric` generator in the test project.

1. Validate every definition and check category coverage against the selected platform and the
   manager's providers. Check Core can round-trip the complete model. Only the platform selection
   participates in planning. A missing provider, invalid graph or validation error stops admission.
2. Read external output references from one committed snapshot per source scope. Check the caller's
   read access, the source's ready state and the named output before applying effects. Missing
   outputs produce `OutputMissing`. Local references add prerequisite edges and resolve from this
   reconciliation. They cannot reuse an old revision's values.
3. Plan in prerequisite order. Validate owned children, reject duplicate IDs and nested children,
   and apply children before their owner. Poll a pending operation with the same context, starting
   at 25 ms and doubling up to one second. The default timeout is two minutes per resource.
   Only ready operations publish outputs. Diagnostics retain the provider's resource ID when present.
4. Commit the new revision with every removed resource in `PendingReleases`. Include earlier
   pending IDs, omit reintroduced IDs and record each ID once. Until this comparison succeeds,
   the manager has released none of the prior deployment's resources.
5. Release the removals in reverse apply order, visiting owners before their children. Amend
   only the outstanding releases at the committed revision. The caller can cancel further
   releases. The manager still attempts the amendment with an uncancelled token.

A committed replacement returns success and HTTP 200. A false release result or a release
interrupted by cancellation produces a `ReleaseIncomplete` warning for each unconfirmed ID.
A throwing provider produces a `ProviderFailed` warning. These resources stay pending. If the
amendment loses its comparison or throws, the manager reports `ReleaseAmendFailed` for each
confirmed release it could not record. The committed list still covers the removals. A subsequent
deployment or delete can safely retry them, including releases that succeeded before a restart.
If writer lease disposal throws, the operation keeps its outcome. Successful deployments, changes
and deletes carry a `WriterReleaseFailed` warning. Action results carry no diagnostic list.

## Recovery after effects

An unsuccessful upgrade or delete keeps the previous revision. A client can retry with the same
`If-Match` unless a different write has succeeded. The error carries the current revision. The
manager records each attempted reconcile, including the call that fails, since a provider can
create a resource before failing.

After a failure, timeout, caller cancellation or exception before commit, the manager releases
newly attempted resources in reverse apply order using an uncancelled token. IDs already in
`Resources` or `PendingReleases` belong to the existing deployment and are protected. The manager
does not roll back updates to those resources. The next deployment converges them. A lost
compare-and-commit also protects IDs in the winning snapshot. If the winner cannot be read, the
manager releases nothing and adds a `RecoveryIncomplete` warning for each attempted ID.

If cleanup leaves resources behind, the manager amends `PendingReleases` at the same positive
revision. The manifest, active resources and outputs stay intact. A failed delete returns
`releaseIncomplete` and keeps all resources readable until a later delete succeeds. A retry
visits each ID at most once. Releasing an already absent resource must succeed.

There is one exception for a scope without a live snapshot. Successful cleanup leaves it absent.
If cleanup also fails, the manager commits an empty deployment with the outstanding releases at
revision 1 on first use, or the next unused revision after a delete. This gives cleanup a durable
owner without reusing an old revision.

A provider exception or missing result during planning or reconciliation yields a
`ProviderFailed` error diagnostic and `reconcileFailed`. A provider's own cancellation counts as
a provider failure unless the supplied token was cancelled. A failed commit leaves the previous
snapshot intact. Recovery runs before the original failure or caller cancellation propagates.
If a recovery amendment loses its comparison, the manager reads the winner and retries once. If recovery
cannot record a leftover, it adds a `RecoveryIncomplete` warning naming that resource to the
original error. A process crash during reconciliation can still prevent cleanup.

Reads and writes map I/O errors, denied storage access, invalid stored data and JSON errors
while reading stored documents to `storeFailure` (HTTP 500). This includes corrupt or foreign
snapshots, missing declarations and invalid tombstones. Other unexpected exceptions propagate
after recovery and become `serverError` (HTTP 500). Malformed request documents return HTTP 400.

## Application lifetime

A build attempt closes the builder. A failed build disposes factory results and preserves the
build exception. On success the application owns factory-created platforms and providers,
including unselected platforms. Disposal stops HTTP first and visits each owned instance once
in reverse creation order, preferring asynchronous disposal. It finishes cleanup before rethrowing
a single failure or grouping multiple failures in an `AggregateException`. The caller retains
ownership of directly supplied platforms, providers and stores, even when a factory returns the same instance.

## Changes and actions

A patch replaces declared properties under the category's registered patch contract. The manager
reads the current model, applies the patch and admits the entire updated model. An action callback
receives a detached resource and returns either an error or the resource with the same ID. Equal
Core resource documents mean a read-only action. A different document goes through full admission
and becomes visible only when the new snapshot commits. A rejected patch or action callback leaves
the committed revision unchanged. If subsequent provider effects need recovery, the same recovery
rules apply. Publishing an earlier declaration again replaces the changed state.

Callbacks and providers run inside the writer lease. While a flow holds that lease, any nested
local write through the same store instance returns `refused` and names the held scope. This
includes writes to a different scope through another manager sharing the store. Reads remain
available. Independent flows may still write different scopes concurrently. An action exception
or missing result returns `actionFailed` with an `ActionFailed` diagnostic and makes no commit.

Providers and platforms may read the store from the context. They must never take writer
leases or commit snapshots. Two store instances over one directory are separate writers for the
guard and must never be nested. A call to the manager's own HTTP write route for the held scope
starts a separate request and deadlocks until the client times out.

## HTTP

Let `{scope}` stand for either scope path above and `{resource}` stand for
`{scope}/providers/{namespace}/{type}/resources/{name}`.

| Request | Body and response |
| --- | --- |
| `POST {scope}` | Complete Core document with matching `scope` and `definitions`. Returns scope, revision and diagnostics. |
| `GET {scope}` | Returns scope, revision and summaries of the deployed declarations. |
| `DELETE {scope}` | Releases the deployment and removes its snapshot. |
| `GET /tenants/{tenant}/applications` | Lists readable application scopes and revisions. |
| `GET {resource}` | Returns the revision and the Core resource document. |
| `PATCH {resource}` | Accepts `{"revision":1,"changes":[{"property":"count","value":2}]}` and returns revision and diagnostics. |
| `POST {resource}/actions/{verb}` | Accepts `{"revision":1,"input":null}` and returns revision and resource. |

Successful scope GET, POST and DELETE responses and resource GET, PATCH and action responses
include the quoted revision in `ETag`. On deletion this is the removed revision. A client can
send that tag as a precondition on a subsequent request.

An optional `If-Match` carries one nonnegative decimal revision, quoted or bare. For changes and
actions it must agree with the body revision. A stale precondition returns 412 before provider effects. A lost commit comparison also returns 412 after recovery. The HTTP
adapter uses source-generated JSON with unmapped members refused and delegates resource and model
documents to Core. Successful responses use 200. HTTP is opt-in and requires an access provider
outside loopback.

## Permissions and errors

Tenant and application scopes share deploy and read permission strings (decided 2026-12-16).
Delete requires the deploy permission. Deploy and delete use
`cohesion.fabric/application/deploy`. Scope reads and list filtering use
`cohesion.fabric/application/read`. Resource reads, patches and actions use `{category}/read`,
`{category}/write` and `{category}/actions/{verb}`. With an access provider, in-process callers must use
`AsCaller(credential)` and HTTP callers must send a bearer credential. Without a provider, local
and loopback calls are open.

| HTTP status | Error codes |
| --- | --- |
| 400 | `invalidDocument`, `scopeMismatch`, `refused`, or an action returning `argument` |
| 401, 403 | `credentialRequired`, `accessDenied` |
| 404 | `deploymentMissing` for a missing scope or a route outside the tenant, `resourceMissing` for a missing resource in an existing scope |
| 412 | `revisionConflict` |
| 422 | `invalidModel`, `reconcileFailed`, `releaseIncomplete`, `actionFailed` and other callback errors |
| 500 | `storeFailure`, `serverError` |

A local deployment for a different tenant returns `tenantMismatch`.
Local operations use the native success/error union. Inspect the error's revision and diagnostics
for validation and readiness details such as `ProviderMissing` or `ReconcileTimedOut`.

## Open work

`IResourceManagerPipeline.InvokeAsync<TContext>` currently dispatches `ResourceActionContext` only.
Other contexts throw `NotSupportedException`. The wider pipeline remains open. Final naming and
packaging are deferred to the SDK step.
