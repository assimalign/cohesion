using System.Runtime.CompilerServices;

// The tests reach this assembly's internals for seven purposes:
// - the deferred-undo retry schedule, driven by their own clock (TransactionCoordinator's
//   internal TimeProvider constructor, DeferredUndoBackoff);
// - the internal TransactionLog base and its CreateInMemory/CreateJournalBound factories, which
//   the fault-injecting logs (FailingCommitLog, ControlledLog) derive from and the recovery tests
//   call (#1257);
// - the internal TransactionManager.Create(TransactionLog, ...) overload that installs those logs
//   (#1257);
// - the coordinator's BeforeCheckpoint, SequenceReserved and BeforeAbortRecord hooks, which
//   replaced the deleted IStorage/IStorageJournal test doubles (#1257);
// - the BeforeCommitRecord hook, which exercises reentry during logical commit;
// - the private protected VersionStore constructor, which the fault-injecting
//   ControlledVersionStore derives through (#1258);
// - the internal TransactionEventSource, whose name, manifest, events and counters the
//   TransactionEventSourceTests check (event-source.md, "Tests").
[assembly: InternalsVisibleTo("Assimalign.Cohesion.Database.Transactions.Tests")]
