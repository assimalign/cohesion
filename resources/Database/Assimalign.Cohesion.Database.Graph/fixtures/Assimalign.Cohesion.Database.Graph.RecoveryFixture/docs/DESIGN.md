# Graph recovery fixture design

The fixture depends only on the Graph engine's public composition and session surfaces. A separate
process is required so ending the process bypasses automatic transaction disposal and rollback.
Manual page-writeback exercises recovery of physical pages containing uncommitted logical writes;
the WAL commit record determines which effects remain after reopening.

The `allocations injectedKind [injectedBytes]` mode runs a separate, fully disposed in-memory
engine with fixed label identities and hour-long worker intervals. It warms 100 write rounds,
then takes each INSERT/SET/DELETE minimum over five 100-round samples using the current thread's
allocation counter. Every operation must complete synchronously and affect one entity. The
optional injected payload is allocated inside that measured bracket, testing both 1 KiB
regressions and the 128-byte SET/DELETE headroom. Recovery's `seed directory` and `verify directory`
modes retain their existing process-crash behavior.

The indexed-allocations mode creates exact indexes on both measured properties before
warmup, independently pinning INSERT, update and delete allocation minima and injected controls.
The exact-index minima are 42,072/71,536/53,096 bytes for INSERT/SET/DELETE, with
128-byte headroom and 129-byte injected update/delete controls. All allocation children run with DOTNET_TieredCompilation=0.

The typed-allocations mode takes the same arguments and publishes required Int64 properties
for both measured labels before warmup. It uses the same measurement and injected controls.
The closed-allocations mode closes those declarations before creating the seed node. Its INSERT
and SET guards pin 39,016 and 66,392 bytes per statement respectively, with independent
129-byte injected controls.
The remove-label-allocations mode measures untyped MATCH (a:U) REMOVE a:Extra without indexes,
restoring Extra before each measured statement. It keeps the same warmup, sampling and injected
controls, and reserves and verifies the existing no-GC window so warmed pools survive every sample.
The fixture reports its process architecture alongside the minima; the test launches the
matching runtime host and checks that architecture under native and --arch x64 execution.

The diagram shows the fixture and test dependencies described above.

```mermaid
flowchart LR
    Test["GraphProcessTests"] --> Fixture["Recovery fixture executable"]
    Fixture --> Engine["GraphDatabaseEngine"]
```
