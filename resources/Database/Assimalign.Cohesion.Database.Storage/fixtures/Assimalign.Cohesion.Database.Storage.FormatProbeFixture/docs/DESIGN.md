# Format-probe crash fixture design

The harness creates a real database with the selected engine, closes its initial setup, then
leaves committed catalog/root changes and stolen uncommitted physical pages in the journal.
Environment.Exit skips unwinding the live brackets. Engine tests invoke this process, preserve
all refused files byte for byte, or tear journal-covered pages and verify exact recovery.
Graph cases include format-4 entities and physical registrations (CG06017), catalog versions
(CG06019) and B-tree root stamps (CK06101).
Graph catalog seeds use v9 as current and v3 as legacy. Graph entity format remains 6.
KeyValuePair tests prepare their catalog before launching the child. They checkpoint
its sentinel, capture any marker change in both the page and the committed journal
before close, and pass the registered primary root to the child. The child still
holds both live crash brackets. Only the model test assembly opens this catalog.
The legacy-index2 and clean-legacy-index2 cases combine an older marker with
B-tree page format 2, pinning the first refusal when both gates could reject the image.

The fixture depends on the model assemblies, which use Storage:

```mermaid
flowchart LR
    Fixture["FormatProbeFixture"] --> Models["SQL, KeyValuePair, Graph, Documents, Blob"]
    Models --> Storage["Database.Storage"]
```

The sql-spill-stop mode executes and starts delivering a real spilled root SELECT, then
reports readiness while its result remains live. The parent kills it without cleanup and
asserts that the next SQL engine open sweeps temporary files and recovers all committed rows.

The fixture adds no shipped API or on-disk format. Each model test imports the common
FormatProbeTests.targets to build/copy the executable; its csproj explicitly links the test-only process helper.

The five engine test projects (SQL, Graph, Documents, KeyValuePair and Blob) drive this
fixture. It lives under Storage because its subject is the shared recovered page view, including
physical commit selection and restoration of stolen uncommitted bytes. This is the deliberate
exception to placing an executable under one driving test project. Storage.Tests excludes the
engine process launcher and does not compile Blob test sources. Each consuming engine csproj
links its own process support explicitly; the common targets only build and copy the executable.

The sentinel pages are allocated and checkpointed during setup, before the committed crash
workload. The uncommitted bracket first touches those pages, so its own full images are in the
journal and must overwrite the stolen 0x55 bytes with checkpointed 0x43 bytes. A separate newly
allocated page supplies committed crash work. The clean-legacy and clean-index modes checkpoint all
changes and close the physical stores, allowing refused clean opens to exercise the writable path.

The format34-owner mode commits SQL marker 34 and an invalid alternate root owner, then leaves
unclean journals. SQL must report its format-35 refusal from the recovered catalog before
physical-owner attachment, preserving every file byte for byte.

The temp-lease-probe mode creates and reopens a real SQL database with disabled Unix file
locking. It requires startup warnings and a later CK05005 spill refusal while the database
remains online. Windows verifies ordinary lease success. A test-only UnsafeAccessor reaches
the internal engine space; no shipped visibility or reference is added.

The sql-ctas-sort-stop and sql-ctas-copy-stop modes stop during spilled CTAS input and
destination assignment respectively. A registered projection stops after 3,000 input calls;
a domain constraint stops at destination row 65, after the first bounded copy bracket.
The parent kills the process, then verifies temp sweeping, unpublished-owner reclamation,
the unchanged source and successful retry. Neither stop introduces durable state (#1789).

The `database-lease-probe` mode exercises the [file ownership rules](../../../../Assimalign.Cohesion.Database/docs/DESIGN.md#file-ownership-during-creation-and-drop)
in a child process with Unix file locking disabled. It verifies all five models and observes
SQL claim issuance, publication and catalog restart separately.
