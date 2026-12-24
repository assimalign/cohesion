# Graph recovery fixture design

The fixture depends only on the Graph engine's public composition and session surfaces. A separate
process is required so ending the process bypasses automatic transaction disposal and rollback.
Manual page-writeback exercises recovery of physical pages containing uncommitted logical writes;
the WAL commit record determines which effects remain after reopening.

The `allocations injectedKind [injectedBytes]` mode runs a separate, fully disposed in-memory
engine with hour-long worker intervals. CREATE LABEL and SHOW LABELS establish the order
of the measured labels in the index. If Counter does not sort before Temporary, the fixture
disposes the engine and tries a fresh one. Label removal also needs Counter, U and Extra in
that order. The fixture warms 100 write rounds,
then takes each INSERT/SET/DELETE minimum over five 100-round samples using the current thread's
allocation counter. Every operation must complete synchronously and affect one entity. The
optional injected payload is allocated inside that measured bracket, testing both 1 KiB
regressions and the 128-byte SET/DELETE headroom. Recovery's `seed directory` and `verify directory`
modes retain their existing process-crash behavior.

The indexed-allocations mode creates exact indexes on both measured properties before
warmup, independently pinning INSERT, update and delete allocation minima and injected controls.
The exact-index checks allow 128 bytes of headroom and inject 129 bytes in the SET and DELETE
controls. All allocation children run with DOTNET_TieredCompilation=0.

The typed-allocations mode takes the same arguments and publishes required Int64 properties
for both measured labels before warmup. It uses the same measurement and injected controls.
The closed-allocations mode closes those declarations before creating the seed node. Its INSERT
and SET guards require the exact minima and use independent 129-byte injected controls.
The [engine design](../../../docs/DESIGN.md) lists the byte counts.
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
