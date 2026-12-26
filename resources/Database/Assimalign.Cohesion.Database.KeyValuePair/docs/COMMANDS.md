# The Key-Value Command Grammar

**Status: wire contract.** The server's internal `ExecuteCommandTextAsync` entry parses
the text and parameters of the protocol's Execute message into typed `KeyValueRequest`
objects. The public `KeyValueDatabaseSession` derives from
`DatabaseExecutionSession<KeyValueRequest>` and accepts typed requests only.

## Why a command grammar

The model has no query language. Its grammar is deliberately not a language: no expressions,
composition or literals except the `LIMIT` count; data operands are named parameters.
The 2026-07-14 decision reused the existing Execute frame and then-shared server pump.
Per-model servers later replaced that pump. The owner decision of 2026-10-16 keeps the
wire encoding and removes the inherited public text capability (#1576).

Update `Internal/Execution/KeyValueCommandParser.cs`, this document, and the command/introspection
corpus tests together whenever the grammar changes.

## Parse memory limit

A command has 64 MiB of estimated memory for splitting and binding its words. The first word
that would exceed it gets `CV05005`. The server returns `ParseFailure` and the connection stays
ready. There is no limit on the number of arguments, or of the puts and deletes in a `WRITE`. The
number that fits depends on the word lengths.

The parameter values of a command have another 64 MiB for their decoded form. A command over it
gets `ExecutionFailure` with `CV05005` before a value is decoded.

## Validation and reporting order

1. The server measures the parameter values, then decodes the Execute frame and each tuple-codec
   parameter. Values over their limit return `ExecutionFailure`. Malformed encoding
   returns fatal `ProtocolViolation` before session checks or grammar parsing.
2. The internal entry checks closed session, blank command, cancellation, offline database,
   then a refusing explicit transaction, in that order.
3. Parse the command and operands into the model's request. Parse failures report event 10,
   `StatementParseFailed`, before returning `ParseFailure`; the connection stays ready.
4. Execute through the public typed NVI, including its validation and tracing. Root statement
   events name the verb request type. Pre-parse refusals and parse failures do not enter this
   NVI and produce no root statement event. Offline refusal returns `Unavailable` and an
   aborted transaction returns `ExecutionFailure`.

Event 10 reports at most once per second with `suppressedCount`. The
`total-statement-parse-failures` counter counts every occurrence, including suppressed
events and failures with no listener. See [DESIGN.md](DESIGN.md) for event payloads.

## Grammar

```
command  :=  get | put | delete | write | exists | scan | keyspaces | call

get      :=  GET @key
exists   :=  EXISTS @key
put      :=  PUT @key @value [ IF ABSENT | IF @etag ]
delete   :=  DELETE @key [ IF @etag ]
write    :=  WRITE ( put | delete ) { put | delete }
scan     :=  SCAN [ FROM @start ] [ TO @end ] [ PREFIX @prefix ] [ LIMIT limit ]
keyspaces := KEYSPACES
call     := CALL function-name { @argument }
function-name := ASCII-letter-or-underscore { ASCII-letter-or-digit-or-underscore }
limit    :=  <non-negative integer literal> | @limit
```

- **Keywords** (`GET`, `PUT`, `DELETE`, `WRITE`, `EXISTS`, `SCAN`, `KEYSPACES`, `CALL`, `IF`,
  `ABSENT`, `FROM`, `TO`, `PREFIX`, `LIMIT`) are case-insensitive. Tokens separate on
  whitespace.
- **Operands are parameter references** (`@name`), bound by bare name from the
  execute call's parameter map (the wire's named tuple-codec parameters). The
  only literal the grammar admits is the `LIMIT` count.
- **Clause rules:** `SCAN` clauses may appear in any order, each at most once;
  a non-empty `PREFIX` cannot combine with non-empty `FROM`/`TO` bounds.

## Operand types

| Operand | Required parameter type | Wire encoding |
|---|---|---|
| `@key`, `@value`, `@start`, `@end`, `@prefix` | `byte[]` | `Binary` component |
| `@etag` | `long` (or `int`) | `Int64` component |
| `@limit` | non-negative `int`/`long` | `Int32`/`Int64` component |
| CALL arguments | NULL or an exact native primitive (tags 0–16) | Existing `DatabaseValueCodec` component |

A missing parameter, a non-`@` operand token, or a wrong operand type is a
**parse error** (`DatabaseParseException` → `ParseFailure` on the wire) — the
command never reaches execution.

For `SCAN`, a zero-length `@prefix`, `@start` or `@end` byte array means an absent
bound (#1088). Previously, `TO @empty` returned no entries; it now means no upper bound.
Thus `SCAN TO @empty` equals `SCAN`, and `SCAN PREFIX @p FROM @empty`
equals `SCAN PREFIX @p`. A null operand remains a `CV02012` parse error. An empty
operand still counts as a clause: `FROM @empty FROM @s` is `CV00010`.
`KeyValueScanOptions`, `KeyValueScanRange` and `KeyValueScanRequest` use the same
zero-length-as-absent rule, including a null `byte[]` implicitly converted to
`ReadOnlyMemory<byte>?`. The request normalizes before validating prefix conflicts;
the typed client omits empty clauses and their parameters from the wire command.

## Diagnostic codes (#1105)

Statement Error carries a category and plain detail. The preceding Diagnostics frame
carries the model code from the [database error code registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md).
Parser refusals use ParseFailure and keep the session ready. The server uses CV04019
for execution errors without a model code.

| Code | Refusal |
|---|---|
| `CV00001` | Empty command |
| `CV03002` | Attempted catalog mutation |
| `CV00003` | Unknown command verb |
| `CV00004` | Request-constructor validation failed, for example two writes for one key in a `WRITE` |
| `CV00005` | Invalid PUT arity |
| `CV00006` | PUT requires IF |
| `CV00007` | Invalid DELETE arity |
| `CV00008` | DELETE requires IF |
| `CV00009` | SCAN clause operand missing |
| `CV00010` | Repeated SCAN clause |
| `CV00011` | Unknown SCAN clause |
| `CV02012` | Byte operand required |
| `CV02013` | Integer etag required |
| `CV02014` | Nonnegative LIMIT literal required |
| `CV02015` | Nonnegative integer LIMIT parameter required |
| `CV00016` | Parameter reference required |
| `CV01017` | Parameter value missing |
| `CV00018` | Command arity mismatch |
| `CV00019` | CALL function name missing |
| `CV00020` | WRITE without a put or delete |
| `CV04019` | Execution failure without an engine diagnostic |

Storage reads fail with structured CV06105 for StorageIOException/IOException (SQLSTATE
58030), or CK06003 for corruption (XX001). The wire sends ExecutionFailure and keeps the
session. Such a failure aborts an explicit transaction; rollback is required before another
command. Other command errors retain their existing statement-atomic behavior (#1364).

## Semantics and result shapes

| Command | Result | Notes |
|---|---|---|
| `GET @k` | result set `key` (binary), `value` (binary), `etag` (int64) — 0 or 1 rows | absence = zero rows |
| `EXISTS @k` | result set `exists` (boolean) — 1 row | |
| `PUT @k @v` | result set `applied` (boolean), `etag` (int64, nullable) — 1 row; affected count 1/0 | unconditional upsert; `applied` is always true |
| `PUT @k @v IF ABSENT` | same | `applied=false` with the key's current etag when the key exists |
| `PUT @k @v IF @etag` | same | compare-and-swap: `applied=false` with the current etag (null when the key has no visible entry) on a mismatch |
| `DELETE @k [IF @etag]` | plain result; affected count 1/0 | 0 = no visible entry, or the condition missed |
| `WRITE …` | result set `applied` (boolean), `etag` (int64, nullable) — one row for each put or delete, in the order of the command; affected count = entries written or deleted | all or nothing, see below |
| `SCAN …` | result set `key`, `value`, `etag` — n rows in ascending key order | `FROM` inclusive, `TO` exclusive; `PREFIX p` = `[p, successor(p))` |
| `KEYSPACES` | key-space metadata result set — one row for the implicit space | current database only; columns below |
| `CALL name @p0 ...` | one nullable `value` column of the declared primitive type, exactly one row, affected count -1 | zero arguments allowed; catalog resolution precedes invocation |

- **`WRITE` applies all of its puts and deletes, or none of them.** For example
  `WRITE PUT @k0 @v0 IF ABSENT PUT @k1 @v1 IF @e1 DELETE @k2 IF @e2`. When one condition misses,
  nothing changes. `applied` is the same in every row. When it is true, `etag` is the new etag of a
  put, the same one for every put of the command, and null for a delete. When it is false, `etag` is
  the key's current etag, or null when the key has no visible entry, so the rows tell which
  conditions missed. A delete without a condition of a key without an entry holds nothing back and
  is not counted. A key can have only one write in a command.
- **Etag** = the sequence of the transaction that wrote the entry's visible
  version; every applied write produces a new one. A conditional miss is a
  first-class outcome (`applied=false` / affected 0), never an error.
- **A write waits for another writer of its key** and then works on what that one left: it decides
  its conditions and counts what it changed by the present entry. Only a write in an explicit
  transaction at `SNAPSHOT` that would replace or delete a version somebody changed since, or
  insert a key somebody inserted since, is refused with the retryable first-updater-wins
  conflict (`ExecutionFailure` on the wire; the command writes nothing, and the session stays
  usable).
- Commands execute under the session's current explicit transaction when one is
  active, and auto-commit otherwise — identical to the typed request seam (the
  parser produces the same request objects).

## Key-space discovery (C2)

`KEYSPACES` takes no parameters, clauses, or database selector. It returns the
current database's single implicit key space, including before any entries have
been written. The implicit key-space identifier is `1` in each database and is
scoped by `database_name`. The result columns are ordered as follows.

| Column | Type | Meaning |
|---|---|---|
| `database_name` | string | The receiving session's database |
| `keyspace_id` | int64 | Catalog identity of the implicit key space |
| `entry_space_format_version` | int32 | Catalog's persisted entry-format marker |
| `primary_index_name` | string | Name of the key space's primary index, currently `key` |
| `index_kind` | string | Catalog index kind, currently `BTree` |
| `is_unique` | boolean | Whether the primary index enforces unique keys |

Each command captures the current catalog's format and registrations together.
Its returned rows stay fixed; the next command captures fresh metadata, including
inside an explicit transaction. These metadata publications are self-committing
and are separate from entry MVCC visibility. No metadata entries are stored in
the user key space; index page locations are not exposed. Schema ownership does
not exist in this model, so there are no invented owner/schema columns.

The surface is read-only. `PUT KEYSPACES ...` and `DELETE KEYSPACES ...`, on their own
or in a `WRITE`, fail with `DatabaseParseException` (`ParseFailure` over the wire) and diagnostic
`CV03002` with the text `The KEYSPACES catalog surface is read-only.` A parameter-bound key
whose bytes spell `KEYSPACES` remains ordinary user data. A session executes the
same read through `KeyValueKeySpacesRequest`. `KeyValueConnection.GetKeySpacesAsync`
sends `KEYSPACES` over Execute.

## Function discovery

`KeyValueConnection.GetFunctionsAsync` sends an empty `ListFunctions` request. The request is scoped to the database selected
at startup. In process, execute `KeyValueFunctionsRequest` on the database session.
Both paths return these columns in order, with affected count `-1`.

| Column | Type | Meaning |
|---|---|---|
| `name` | string | Registered function name |
| `parameter_types` | binary | One `DatabaseType` identifier per parameter, in signature order |
| `return_type` | int8 | The declared `DatabaseType` identifier |
| `called_on_null_input` | boolean | Whether NULL arguments reach the function body |

The result contains one row per registered overload, in registration order. An
engine with no registrations returns zero rows. Built-in commands are outside the
scalar function registry. `ListFunctions` has its own message identifier and leaves
the text grammar unchanged.

## Database statistics

Execute a parameterless `KeyValueStatisticsRequest` in the session or call
`KeyValueConnection.GetStatisticsAsync`. The client sends the empty `Statistics`
message for the connected database. There is no text verb or database selector.

The result has affected count `-1` and one row with two non-null columns in order.

| Column | Type | Meaning |
|---|---|---|
| `entry_count` | int64 | Number of live entries in the connected database |
| `approximate_bytes` | int64 | Sum of each live key's and value's lengths in bytes before encoding |

Each request takes a fresh view of committed data and includes the session's own
pending changes, even in an explicit transaction. Other sessions' pending changes
are invisible. Rollback discards the changes and a savepoint rollback retains only
the earlier writes. Replacing a value changes the byte total by the length difference.
Deleted and superseded entries, stamps, encoding, indexes, page overhead and journals
contribute no bytes. Entries have no expiration time.

## Non-goals

- No `BEGIN`/`COMMIT`/`ROLLBACK` verbs — explicit transaction control over the
  wire is the protocol's documented deferral (transaction frames), not a model
  grammar concern.
- No database-management verbs — the wire carries none by area principle
  (code-first provisioning, DESIGN §2.4).

## Model failure producer completion

The engine adds structured identities to existing runtime refusals; parser codes and command
semantics are unchanged.

| Code | Refusal |
| --- | --- |
| `CV06107` | Unsupported entry-space format on open; existing remedy preserved |
| `CV07001` | Session belongs to another database |
| `CV05001` | A completed put supplies no outcome row |
| `CV05002` | Request type has no executor |
| `CK04001` | Unsupported isolation |
| `CK04003` | No active applying statement bracket |
| `CK02001` | Result field has the wrong value type for byte access |
| `CK02002` | Required result field is NULL |

Messages remain code-free in-process and the wire includes the carrier code once. These codes
add no SQLSTATE mapping and do not change the entry-space format, protocol layout or version.

## Registered scalar functions

An engine builder registers `KeyValueFunction` instances in `Functions` before `BuildAsync`.
The engine's immutable `KeyValueFunctionCatalog` is shared by all its databases and sessions.
`KeyValueFunctionRequest(name, arguments)` and `CALL name @p0 @p1` use the same resolver
and nonvirtual `Invoke` contract. `KeyValueConnection.InvokeFunctionAsync(name, arguments)`
constructs that command with invariant ordinal names `p0`, `p1`, and so on. Values stay in
parameters; names use the shared `KeyValueFunctionName` identifier validation.

Names and signature collisions compare ordinally ignoring case. GET, PUT, DELETE, WRITE,
EXISTS, SCAN, KEYSPACES and CALL are reserved. Overloads match arity and exact non-NULL native
types, with no numeric widening or SQL casts. NULL is compatible with every parameter type;
multiple compatible overloads are ambiguous even for strict functions. Strict NULL input
returns NULL without invoking the body; `CalledOnNullInput` invokes it once. Otherwise the
body executes once per CALL. Typed called-on-NULL delegates require nullable argument types.

| Code | Execution refusal |
| --- | --- |
| `CV01018` | Unknown function |
| `CV01019` | No overload with this arity |
| `CV01020` | No overload with these exact non-NULL primitive types |
| `CV01021` | More than one NULL-compatible overload |
| `CV05003` | Application callback failed; original cause retained in-process |
| `CV02016` | Callback returned an unsupported value or another declared primitive type |

These execution refusals use ExecutionFailure and keep the connection usable; the existing
parse failures still use ParseFailure. No new SQLSTATE mapping is introduced. Ordinary
callback errors, including application timeout, I/O and storage exceptions, use CV05003 and leave
an explicit transaction active. DatabaseException, out-of-memory, insufficient stack and actual
statement cancellation retain their identity at Invoke. Function codes are preserved before
storage classification, even with an I/O inner cause. Commands attempted during a CALL
are refused with CK07003 before the nested command executes. External callback effects are not rolled
back. Callbacks are trusted application code, not sandboxed, and must be stateless or thread-safe.
The context supplies only database identity and statement cancellation, with no storage handle.
The other seven commands are not functions and keep their semantics; this model
has no built-in scalar library and no aggregates. No frame, wire version or disk format changes.

Binary argument snapshots are deduplicated per request by original backing-buffer and range
identity, including repeated CALL references to one decoded parameter. Each unique input range
is copied once, and argument slots share that detached snapshot; equal bytes in independent
buffers and distinct slices remain separate. Thus owned payload bytes follow unique supplied
ranges plus the argument slots, rather than multiplying a payload by its alias count. Typed
`byte[]` delegate access still returns a defensive copy, and binary results remain detached.
No arity limit, message limit, public API, disk format or wire version is added by this ownership rule.
