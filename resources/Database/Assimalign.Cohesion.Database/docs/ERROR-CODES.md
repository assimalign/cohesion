# Database error codes

A Database diagnostic identity is two uppercase letters followed by five decimal digits.
The prefix identifies the component that owns the failure. The suffix is allocated within
one of the categories below; it is an identity, not an ordinal that callers should interpret.
The suffix has the form `CCNNN`: two category digits and three condition digits.
Use the complete code for branching. A code's meaning never changes while it is in use.
Before the first public release, a retired code may be removed. `00000` is unassigned.

| Prefix | Owner |
|---|---|
| CK | Shared Database kernel and infrastructure |
| CS | SQL |
| CD | Documents |
| CB | Blob |
| CG | Graph |
| CV | KeyValuePair |
| CC | Cache |

| Suffix range | Category |
|---|---|
| 00001–00100 | Language and syntax |
| 00101–00999 | Reserved |
| 01000–01999 | Binding and name resolution |
| 02000–02999 | Values, types and encoding |
| 03000–03999 | Schema, catalog and constraints |
| 04000–04999 | Transactions, locking and transaction state |
| 05000–05999 | Execution, capabilities and budgets |
| 06000–06999 | Storage, durability and format |
| 07000–07999 | Protocol, transport, authentication and sessions |
| 08000–08999 | Configuration and argument validation |
| 09000–09999 | Hosting, pooling and lifecycle |
| 10000–99999 | Reserved |

A diagnostic carries its code separately from its unprefixed message. Wire errors carry plain detail.
SQLSTATE values and numeric wire error kinds have separate definitions.
Framework argument guards keep .NET exception contracts
and do not gain synthetic database identities. Compiler/analyzer diagnostic identifiers such as
`COHDBSDK` and `COHRES` are independent and remain unchanged.

This registry covers the Database edit boundary. CK does not reserve codes for unrelated
Cohesion libraries or resource areas. Cache has its prefix reserved even when an operation
reports through the existing cache result vocabulary rather than an exception diagnostic.

Language stack backstops use SQL `CS05004`, Graph `CG05008` and Documents `CD05021`.
Each refuses the statement while keeping the session usable, including over TCP; none ends
the process. The per-model rows below describe the guarded stages.

A sharing or lock conflict during open gives `CK06008` with the I/O error as its cause.
Only the process-crash test harness retries these conflicts (#1713). Other failures propagate
immediately. The 30-second test timeout names the file and last error.

## Kernel

| Code | Condition family |
|---|---|
| CK00001 | Unsupported language clause, including COPY FROM, array use in VIRTUAL generation, JSON_TABLE PLAN or PLAN DEFAULT and a direct LATERAL source item in UPDATE FROM, DELETE USING or MERGE USING |
| CK03003 | Schema ownership or a conflicting schema operation prevents the requested change |
| CK04015 | The transaction kernel selected a deadlock victim in Blob, Documents, Graph or KeyValuePair |
| CK05001 | Engine temporary physical-byte quota exceeded |
| CK05002 | Statement temporary physical-byte quota exceeded |
| CK05003 | Temporary page would cross the engine free-space reserve |
| CK05004 | Temporary page/record integrity failure, including a join directory hash mismatch, or retry of a failed reader; retries raise no damage event/counter (no durable-storage fence) |
| CK05005 | Temporary space unavailable: probe, lease, sweep, create, read, write or close I/O failure |
| CK05006 | Encoded sort record exceeds its declared maximum |
| CK06001 | Storage format refusal |
| CK06002 | Storage offline |
| CK06003 | Record or page corruption |
| CK06006 | Write admission paused for a pending journal checkpoint (Degraded health) |
| CK06007 | Unix root grants group write or access to others; a named foreign entry, failed directory inspection or failed mode change prevents automatic tightening |
| CK06008 | Another engine or process is using or creating the database. Close it there and retry. |
| CK06009 | The server is still opening the database at the login's deadline. Connect again later. |
| CK06101 | A registered index root has an unsupported physical format |
| CK06102 | An attached index reaches damaged metadata or node data |
| CK06103 | Full-text prefix expansion exceeded its term or dictionary visit limit |
| CK06104 | Full-text negation has no positive posting operand to supply candidates |
| CK06105 | Rank normalization unavailable from a posting index (unique-word divisors; cover density with a document-length divisor) |
| CK06107 | Full-text key is empty, not valid UTF-8, contains a null character or exceeds 1,024 bytes |
| CK06108 | Sorted index build input has an invalid length, key, payload, document reference or ordering |
| CK06109 | Sorted index build requires a newly created, empty index reserved for this build |
| CK07001 | Diagnostic truncation notice |
| CK07002 | Transaction status refusal |
| CK07101 | TCP listener host/address refusal |
| CK07102 | HTTP health listener bind failure; structured diagnostic retains the socket cause |
| CK07103 | A listener reports a non-loopback IP address or a DNS name, and the server has no explicit authenticator and accepts no passwords |
| CK07104 | A TCP listener requires TLS but its options supply no server certificate |
| CK07105 | The bound listener still reports a file handle. Hand over a listening TCP or Unix domain socket |
| CK07106 | The request needs a higher role than the session's principal has |
| CK07107 | The database has no principal for the caller. The server refuses the login |
| CK07108 | The server accepts passwords and has `DatabaseAuthenticator.AllowAll`, which makes every caller an owner without one |
| CK07109 | The server accepts passwords on a non-loopback IP address or a DNS name, and its listener does not encrypt connections |
| CK07110 | The SQL login is no longer valid. The server ends the connection with NotAuthorized. Connect again. |
| CK08001 | Listener option refusal |
| CK08002 | Session count refusal |
| CK08003 | Server timeout refusal |
| CK08004 | Embedded engine registration is empty, contains a null engine or repeats an engine name |

SQL root sort spilling (#1789, SQ-L2b) carries CK05001–CK05006 as located SQL execution or
delivery errors, retaining each identity. Temporary I/O never becomes a durable-storage
failure, aborts an explicit transaction, or takes a database offline, including aggregated
temporary close failures. CS05067 remains the memory/codec/eligibility refusal and also
reports eight undisposed SQL spilled results or exhausted active-reader workspace;
no new diagnostic identity is allocated.

COPY query result admission reports CS05067 before CopyStart when retained output
exceeds the statement memory budget and no spill headroom remains. For this export,
engine quota (CK05001), statement quota (CK05002) and free-space reserve (CK05003)
refusals during materialization report CS05067. Temporary integrity and I/O failures
keep their own codes.

A large UPDATE or DELETE reports CS05067 when the engine has no temporary files and the places of
its rows do not fit into the statement memory budget. In an engine with temporary files it reports
the refusal of these files instead (CK05001, CK05002 or CK05003).

## Sql

An omitted statement semicolon produces the informational note `CS00009`.
Parsing and execution continue. Recognized unsupported clauses use `CK00001`.
Foreign-key ON UPDATE execution (#1723, SQ-F2) adds CS05085 for different action origins
proposing conflicting stored values. A same-parent-row/constraint revisit replaces its earlier
proposal; actions match the statement's completed direct assignments. Every referential closure,
including plain UPDATE, upsert and DELETE, obeys CS05067's retained-memory budget.
RESTRICT reports CS03039 immediately. A deferred child or NO ACTION check reports CS03039 when SET CONSTRAINTS switches it to IMMEDIATE or at commit.
Update-action snapshot conflicts retain CS04064 (40001) through the existing serialization condition. Malformed/duplicate
action syntax retains CS00003; malformed catalog action metadata retains CS06059, unsupported
table extensions CS06060, and earlier SQL record-space formats CS06041. Compiled v8 is refused as the
existing InvalidDocument schema.format condition.
ILIKE and postfix casts (#1721, SQ-O1) allocate no diagnostic identity. ILIKE reuses
CS02034 for malformed ESCAPE.
Postfix casts use the existing CAST CS02 conditions; malformed suffixes use CS00003.
The PostgreSQL LIKE operator spellings `~~`, `~~*`, `!~~` and `!~~*` produce CK00001. Exponentiation uses the diagnostics of POWER.

Sequence session reset (#1717) reuses CS04070 for DISCARD inside BEGIN and CK07002 for malformed
two-byte statement Ready (I/T/E plus 0/1 retained state). Host timeout reset values survive DISCARD;
clean Ready certification avoids a reset exchange. No new diagnostic identity is allocated.

Identity integration corrections (#1717) preserve CS02002 for allocator exhaustion, including
column-context wrapping. A changed identity grant triggers replanning. An allocation against a
dropped sequence incarnation reports CS04067.
CS06061 reports malformed persisted sequence metadata. Catalog admission checks for live and
retired owner collisions before writing even on malformed images. OVERRIDING
USER performs binding and assignment checks before discarding an input, retaining their existing
diagnostics. Unknown literals under CAST retain CS02022 (22P02) for invalid text; existing
constant-fold failures also propagate before discard. Typed numeric casts and volatile inputs
that are discarded are not executed.
CS05067 also bounds rewrite/backfill chunk rows and conversion buffers; refusal leaves the old
table published and releases retained charges. Hidden sequence names/snapshots, conditional DML
grants, allocation reductions and metadata precision corrections add no diagnostic, persisted
format or wire change.

SQL UPDATE ... FROM and DELETE ... USING execute (#1714). Multiple source associations for
one UPDATE target report CS05068 before any mutation; DELETE deduplicates physical targets.
Quantified comparisons (#1718) reuse CS01015 for name binding, CS02055 for incompatible
compared non-NULL values, and CS05013 for the existing single-column scalar/IN/ANY/SOME/ALL
subquery shape condition. No new diagnostic identity is allocated.

Within category 03, condition bands 000–099 cover catalog/DDL, 100–199 provisioning,
200–299 declared scripts, 300–399 registered definitions, and 400–499 generic constraint failures.
These bands make allocation predictable while callers continue to match the complete identity.
Declared-script failures carry `CS03201`–`CS03204` or `CS03206` in their diagnostics. A script message
may include the code for display. Consumers branch on the structured diagnostic.

| Code | Category |
|---|---|
| CS00001 | Language/syntax |
| CS00002 | Language/syntax |
| CS00003 | Invalid SQL syntax, including INITIALLY DEFERRED without DEFERRABLE or timing on CHECK or NOT NULL (42601) |
| CS00005 | Language/syntax |
| CS00006 | Language/syntax |
| CS00007 | Language/syntax |
| CS00008 | Language/syntax |
| CS00009 | Language/syntax — omitted semicolon (Information) |
| CS00010 | Language/syntax — GROUPING SETS inside ROLLUP or CUBE (42601) |
| CS00011 | Window function argument count or call modifier (42601) |
| CS00012 | Malformed or incomplete transaction isolation mode (42601) |
| CS00013 | LATERAL introduces an invalid source, such as a bare table name or a parenthesized join |
| CS01005 | Invalid column reference in INSERT VALUES or a row count, including a count subquery referencing its owner or an ancestor. Also used for a generated column in a COPY table list (42P10). |
| CS01006 | Binding/names, including an invalid ARRAY_TO_JSON argument or arity and unresolved polymorphic JSON input, or a missing search signature such as array `&&` query (42883) |
| CS01008 | Binding/names |
| CS01009 | Binding/names |
| CS01014 | Binding/names |
| CS01015 | A column or qualified relation cannot be bound, including an unknown or ambiguous reference, an unusable NATURAL or USING column, or a LATERAL body referencing a later FROM item |
| CS01016 | Binding/names |
| CS01019 | Binding/names |
| CS01020 | Binding/names |
| CS01023 | Binding/names |
| CS01026 | Binding/names |
| CS01028 | Binding/names |
| CS01051 | Binding/names |
| CS01052 | A referenced object is undefined, including a SET CONSTRAINTS name absent from its schema or an unsupplied SQL/JSON path variable (42704) |
| CS01053 | Binding/names — merge_action() outside MERGE RETURNING |
| CS01054 | Binding/names — Recursive definition lacks a top-level anchor UNION [ALL] recursive term (42P19) |
| CS01055 | Binding/names — Recursive reference in the anchor (42P19) |
| CS01056 | Binding/names — Recursive reference inside a scalar, IN, quantified or EXISTS subquery (42P19) |
| CS01057 | Binding/names — Recursive reference on the nullable side of an outer join (42P19) |
| CS01058 | Binding/names — Recursive reference under INTERSECT ALL (42P19) |
| CS01059 | Binding/names — Recursive reference in a prohibited EXCEPT operand (42P19) |
| CS01060 | Binding/names — Recursive term has more than one self-reference (42P19) |
| CS01061 | Binding/names — Aggregate at the query level containing a recursive reference (42P19) |
| CS01062 | Binding/grouping — GROUPING argument is not a grouping expression of the associated query level (42803) |
| CS01063 | Binding/grouping — GROUPING requires 1–31 non-star expression arguments (54023) |
| CS01064 | Duplicate WINDOW name (42P20) |
| CS01065 | Unknown window or forward WINDOW reference (42704) |
| CS01066 | Copied window overrides PARTITION BY/ORDER BY or copies an explicit frame (42P20) |
| CS01067 | Invalid JSON access or IS JSON operand signature (42883) |
| CS01068 | SQL/JSON path requires a string constant or parameter. JSON_TABLE paths require string literals (42804) |
| CS01069 | Invalid SQL/JSON context, path, DEFAULT or RETURNING signature (42804) |
| CS01070 | Invalid, duplicate or incompatible COPY option |
| CS01071 | Duplicate COPY output column or FORCE_QUOTE column outside the export |
| CS01072 | A LATERAL body or table function argument references the left input from the right side of a RIGHT or FULL join (42P10) |
| CS01073 | A derived query or VALUES source references a preceding FROM item without LATERAL. The hint to add the keyword appears when the intervening joins permit that reference (42P01 for a table, 42703 for an unqualified column) |
| CS01074 | An ORDER BY expression precedes a still-unmatched DISTINCT ON key (42P10) |
| CS01075 | Subquery in a CHECK constraint, including domain CHECK (permanent refusal, 0A000) |
| CS01076 | Subquery in a DEFAULT expression, including a domain DEFAULT or an indirect read through a SQL function (permanent refusal, 0A000) |
| CS01077 | SELECT INTO in a COPY query (permanent refusal, 0A000) |
| CS01078 | Utility command in a COPY query (permanent refusal, 0A000) |
| CS01079 | Row lock outside a top-level SELECT (permanent refusal, 0A000) |
| CS01080 | Multiple locking clauses on one SELECT (0A000) |
| CS01081 | Row locking with a set operation (0A000) |
| CS01082 | Row locking with DISTINCT or DISTINCT ON (0A000) |
| CS01083 | Row locking with GROUP BY (0A000) |
| CS01084 | Row locking with HAVING (0A000) |
| CS01085 | Row locking with an aggregate (0A000) |
| CS01086 | Row locking with a window function (0A000) |
| CS01087 | Set-returning function in a locking SELECT list (0A000) |
| CS01088 | System relation as a row lock target (0A000) |
| CS01089 | View as a row lock target (0A000) |
| CS01090 | Derived table, CTE, table function or VALUES source as a row lock target (0A000) |
| CS01091 | Row lock target on the nullable side of an outer join (0A000) |
| CS01092 | Missing or ambiguous row lock target in FROM |
| CS01093 | Missing, misplaced, redundant or incompatible column-definition list on a table function |
| CS01094 | A set-returning function appears in a scalar expression, including a SELECT target or WHERE predicate |
| CS01095 | No unique supported generate_series or unnest signature matches the supplied arguments (42883 or 42725) |
| CS01096 | FORMAT JSON on a JSON constructor argument, query or output (0A000) |
| CS01097 | Duplicate JSON_TABLE column or path name anywhere in the same source (42712) |
| CS01110 | ALTER TYPE requires an enum and the named type is a domain or built-in type (42809) |
| CS01111 | A stored column DEFAULT parses but cannot bind. Replace or drop the default (42P17, invalid_object_definition). Unresolved function calls use CS01009. |
| CS02001 | Division or remainder by zero, including SQL/JSON path arithmetic outside a predicate (22012) |
| CS02002 | Values/types — identity or standalone sequence range exhaustion (#1717) |
| CS02003 | Values/types |
| CS02010 | Values/types |
| CS02011 | Unsupported cast, including incompatible array elements and direct casts between SQL arrays and JSON or JSONB. The latter include a conversion hint. |
| CS02012 | Values/types |
| CS02018 | Invalid ordering ordinal, CAST declaration or row count. A NULL, negative or noninteger count names LIMIT, OFFSET, FETCH or TOP |
| CS02022 | Invalid text representation, including an unknown enum label (22P02) |
| CS02034 | A LIKE, ILIKE or SIMILAR TO escape is neither empty nor one Unicode scalar, or a LIKE or ILIKE pattern ends with its escape character |
| CS02046 | Values/types |
| CS02047 | Values/types |
| CS02048 | Values/types |
| CS02055 | Incompatible value types, including distinct enums, COLLATE on an enum, an undeclared enum result, JSONB containment and key operands, array operand or element types, and an array index, dimension or start argument of the wrong SQL type (42804) |
| CS02062 | Values/types |
| CS02063 | Values/types |
| CS02064 | An old column value, USING result, dependent DEFAULT or generation expression lacks an assignment cast (42804). This includes array elements. For ALTER COLUMN TYPE, the schema script renderer checks only built-in casts and refuses changes that require an application cast. |
| CS02065 | Values/types — Recursive anchor, recursive output or declared column-list width mismatch (42601) |
| CS02066 | Values/types — Recursive UNION changes the anchor type, domain or type modifiers; cast hint (42804) |
| CS02067 | Values/types — Recursive UNION changes or conflicts with the anchor collation; COLLATE hint (42P21) |
| CS02068 | Non-integer navigation offset or bucket count (42804) |
| CS02069 | Incompatible navigation value and default types (42804) |
| CS02070 | Noninteger ROWS frame offset (42804) |
| CS02071 | NULL frame offset (22004) |
| CS02072 | Negative frame offset (22013) |
| CS02073 | Noninteger NTH_VALUE index (42804) |
| CS02074 | Unsupported RANGE offset ordering-key domain (0A000) |
| CS02075 | Incompatible RANGE offset domain (0A000) |
| CS02076 | Negative or NaN RANGE offset (22013) |
| CS02077 | Invalid bitwise operand or non-INTEGER shift count (42804) |
| CS02078 | Malformed JSON access or assignment input, invalid Unicode/UTF-8 or depth over 128 (22032) |
| CS02079 | JSON kind cannot convert to the requested numeric or Boolean scalar (22023) |
| CS02080 | Incompatible declared CASE/COALESCE alternatives, incompatible types in a VALUES source column or an unresolved polymorphic/unsupported parameter alternative (42804/42846) |
| CS02081 | Invalid or unsupported SQL/JSON path, including a datetime template, refused before rows (42601/0A000) |
| CS02082 | SQL/JSON structural error, including strict size on a scalar, keyvalue on a non-object or subscript outside INTEGER range (22033/22039/2203A/2203C) |
| CS02083 | Empty SQL/JSON sequence with ERROR ON EMPTY (2203F) |
| CS02084 | JSONB input or a SQL/JSON context, literal, arithmetic result, item method or descent level exceeds its numeric bounds (22003/22023/22036) |
| CS02085 | An ARE, SIMILAR TO or SQL/JSON like_regex pattern has invalid syntax or uses an unsupported construct |
| CS02086 | A pattern exceeds a syntax or automaton admission limit |
| CS02087 | A regex operand, SIMILAR TO pattern or escape has a non-text type |
| CS02088 | The effective collation of a regular-expression operator or function is nondeterministic |
| CS02089 | A regex or SQL/JSON like_regex flag is unknown, requests an unsupported syntax mode or requests global matching outside REGEXP_REPLACE and REGEXP_MATCHES |
| CS02090 | A scalar regex start, N, endoption or subexpr value is outside its allowed range (PostgreSQL 22023) |
| CS02091 | A generate_series step is zero (22023) |
| CS02092 | A requested series value cannot be represented exactly or a series count or ordinal exceeds BIGINT |
| CS02093 | A referenced SQL/JSON PASSING value cannot be mapped to a path item (22023) |
| CS02094 | Invalid SQL/JSON datetime method input, source type or time precision, or a datetime outside the JSON rendering range (22031/22008) |
| CS02095 | A SQL/JSON datetime conversion or comparison requires a session time zone (0A000) |
| CS02096 | Malformed one-dimensional array input, incompatible element types, an array-valued input to ARRAY(query) or array_agg, an empty constructor without a cast, or an unsupported CLR array parameter shape |
| CS02097 | A JSON object constructor or aggregate received a SQL NULL, array, JSON or JSONB key (22023 or 22004) |
| CS02098 | A JSON object constructor or aggregate with UNIQUE KEYS received a duplicate coerced key (22030) |
| CS02099 | ARRAY_POSITION requires a non-NULL initial position when the search reaches its start argument (22004) |
| CS02100 | Values/types — Conflicting explicit COLLATE clauses (42P21). Names both collations and locates the second operand. |
| CS02101 | Values/types — Implicit collations disagree (42P22). Use COLLATE on either operand. For USING or NATURAL, write ON with COLLATE on either side. The diagnostic names the join column. |
| CS02110 | An enum label exceeds 63 UTF-8 bytes or contains a zero byte (42602). |
| CS02111 | No enum order key fits between the neighbors within 32 bytes (54000). |
| CS02112 | ALTER TYPE names a missing neighbor or a missing label to rename (22023). |
| CS02113 | ENUM_FIRST or ENUM_LAST on an empty enum (55000). |
| CS03024 | Schema/constraints |
| CS03025 | Schema/constraints |
| CS03027 | Schema/constraints |
| CS03029 | Schema/constraints |
| CS03030 | Schema/constraints |
| CS03031 | Schema/constraints |
| CS03033 | Schema/constraints, including a view replacement that changes a declared array element type |
| CS03035 | Schema/constraints |
| CS03037 | Schema/constraints |
| CS03038 | Schema/constraints |
| CS03039 | A foreign-key check fails at the statement, SET CONSTRAINTS IMMEDIATE, or commit (23503) |
| CS03049 | Schema/constraints |
| CS03050 | Duplicate definition, including a repeated enum label |
| CS03053 | Schema/constraints |
| CS03054 | Invalid foreign-key definition, including actions that would assign a generated referencing column. |
| CS03056 | A dependency prevents a column, index or key change, including a generated expression input, a primary key's index, or a primary key or unique index whose columns a foreign key references. |
| CS03059 | Schema/constraints, including a non-immutable call in an array CHECK |
| CS03061 | Schema/constraints |
| CS03065 | Schema/constraints |
| CS03066 | Schema/constraints |
| CS03067 | Schema/constraints — TRUNCATE omits a required referencing table (0A000) |
| CS03068 | Schema/catalog — CTAS output names are missing, blank, duplicate or have the wrong width (42601) |
| CS03069 | Schema/catalog — invalid resolved sequence options (22023) |
| CS03070 | Schema/catalog — occupied sequence/table/view relation name (42P07) |
| CS03071 | Schema/catalog — sequence namespace is absent (3F000) |
| CS03072 | Schema/catalog — sequence definition exceeds the record limit (54000) |
| CS03073 | Schema/catalog — sequence name or object identity is absent (42P01) |
| CS03074 | Schema/catalog — sequence operation in a persisted expression or declared provisioning script is unsupported (0A000) |
| CS03075 | Schema/catalog — setval value is outside the sequence bounds (22003) |
| CS03076 | Schema/expression — sequence value in an unsupported evaluation context, including NEXT VALUE FOR in RETURNING, or detached from execution (0A000) |
| CS03077 | Schema/expression — malformed sequence reference or runtime sequence-call argument (22023) |
| CS03078 | Schema/identity — ADD GENERATED requires NOT NULL (55000) |
| CS03079 | Schema/identity — column has no identity (55000) |
| CS03080 | Schema/dependency — sequence required by identity or column default (2BP01) |
| CS03081 | Schema/ownership — invalid sequence OWNED BY target or identity ownership change (55000) |
| CS03082 | Partial predicate on a primary key (42P16) |
| CS03083 | Type change of a column read by a partial-index predicate (0A000) |
| CS03084 | Inconsistent index predicate text/dependency metadata (42P17) |
| CS03085 | Invalid per-column index key orders or directed primary-key metadata (42P17) |
| CS03086 | An INCLUDE list repeats a key or included column, or the index exceeds 32 key and included columns together. The repetition rule also applies to a key whose collation or encoding loses its original representation. |
| CS03087 | Invalid generation expression, including a subquery, aggregate or non-immutable array expression, or incompatible ALTER of a generated column. |
| CS03088 | An explicit write targets a generated column. Use DEFAULT or omit the target. |
| CS03089 | DROP EXPRESSION targets an ordinary column without IF EXISTS. |
| CS03090 | A virtual generated column uses a user-defined function, conversion or type, appears in an index key, predicate, INCLUDE, primary key, UNIQUE or foreign key, or is the target of DROP EXPRESSION. |
| CS03091 | The user name, password, issuer, subject or group fails principal validation. |
| CS03092 | The user name is taken. |
| CS03093 | Another user has this subject or group of this issuer. |
| CS03094 | The named user does not exist. |
| CS03095 | A program declaration protects this user from ALTER and DROP. |
| CS03096 | An external user cannot take a password. |
| CS03101 | Schema validation or declared database configuration failed, including an incomplete declaration or an unknown CHECK column |
| CS03102 | The stored and declared default collations differ |
| CS03103 | Verification found a missing database, an unfinished creation or other files preventing open, or the add-on found a missing or different recorded schema. |
| CS03105 | Destructive change without opt-in, including a schema drop, or an unsupported operation such as in-place domain redefinition |
| CS03106 | A migration plan has a mismatched source hash or an invalid operation payload |
| CS03406 | SET CONSTRAINTS DEFERRED names a nondeferrable constraint (42809) |
| CS03201 | Declared script checksum, target, ownership or receipt is inconsistent |
| CS03202 | Verification found an incomplete or missing script receipt, or a declared principal that is not stored as it is declared |
| CS03203 | Declared script contains transaction control |
| CS03204 | A declared script statement was refused, a new schema or object collides with an existing one, or a schema to drop contains an unrecorded object |
| CS03206 | A supplier returned invalid script declarations or a duplicate name. |
| CS03301 | Invalid SQL definition, including recursive calls, incompatible volatility or a result incompatible with a declared array or set result |
| CS03302 | A dependent object blocks DROP or ALTER, including a query in a SQL function or a function or domain used in stored generation (2BP01) |
| CS03303 | Schema/constraints |
| CS03304 | CREATE OR REPLACE FUNCTION changes the existing return type or declared output shape (42P13) |
| CS03305 | Replacement renames an existing input parameter (42P13) |
| CS03306 | Replacement changes an input type within the same storage signature |
| CS03307 | An IMMUTABLE function has a scalar query body or reads a table, view or system relation in a set-returning body |
| CS03308 | Replacing a function would change partial-index membership for a live row |
| CS03401 | Schema/constraints — For unfinished creation declare the database in Apply mode. For missing sidecars or inconsistent creation evidence preserve the files and restore a complete backup. |
| CS04001 | Transactions/locking |
| CS04002 | Transactions/locking |
| CS04003 | Transactions/locking |
| CS04004 | Transactions/locking — storage went offline during open or while the database was in use |
| CS04005 | Transactions/locking |
| CS04006 | Transactions/locking — the transaction's snapshot predates a table replacement; use a new transaction |
| CS04021 | Transactions/locking |
| CS04044 | Transactions/locking — lock timeout, including DDL that waits for the definition lease |
| CS04064 | Transactions/locking — serialization failure, including a concurrently changed MERGE target (#1715) or locking SELECT target in a Snapshot transaction, or after ten tries of a statement outside one (40001) |
| CS04065 | Transactions/locking — hard deadlock (`40P01`) |
| CS04066 | Transactions/locking — TRUNCATE inside an explicit transaction (25001) |
| CS04067 | Transactions/locking — dropped or replaced sequence incarnation (40001) |
| CS04068 | Transactions/session state — currval is undefined for this sequence in this session (55000) |
| CS04069 | Transactions/session state — lastval is undefined or its sequence was dropped (55000) |
| CS04070 | Transactions/session state — DISCARD ALL inside an explicit transaction (25001) |
| CS04071 | SET TRANSACTION outside a transaction block: Warning with successful no-op (25000) |
| CS04072 | SET TRANSACTION after the first data statement or during an operation (25001) |
| CS04073 | SERIALIZABLE text transaction isolation is unsupported (0A000) |
| CS04074 | SET TRANSACTION inside an active named savepoint (25001) |
| CS04075 | COPY inside an explicit transaction (25001, Cohesion policy) |
| CS04076 | SET CONSTRAINTS runs outside a transaction block and returns a warning (25P01) |
| CS04077 | NOWAIT could not acquire a requested table intent or row lock (55P03) |
| CS04078 | A locking SELECT would exceed 10,000 distinct physical row keys (54000) |
| CS05004 | Statement parsing, planning or execution needs more execution stack than the executing thread has left; the statement fails and the session stays open (SQLSTATE 54001) |
| CS05007 | Execution/budgets |
| CS05013 | Execution/budgets, including an aggregate in a DEFAULT or excess column names in a table function or VALUES alias list |
| CS05017 | Execution/budgets |
| CS05032 | Execution/budgets |
| CS05036 | Repeated target modification by ON CONFLICT or MERGE |
| CS05042 | An execution limit is exceeded, including an 8,076-byte catalog definition limit or a 1,024-byte encoded index payload limit per row version (54000) |
| CS05043 | Execution/budgets |
| CS05045 | Execution/budgets |
| CS05057 | Execution/budgets, including an aggregate in a CHECK |
| CS05060 | Execution/budgets |
| CS05067 | Execution/budgets — retained statement memory, including recursive working/intermediate ranges, shared CTE buffers and DISTINCT state (#1719), grouping-set state, index-build chunk workspace (CREATE [UNIQUE] INDEX, UNIQUE/PRIMARY KEY constraints and migration/rollback rebuilds; #1808), rewrite/backfill chunks and plain DELETE CASCADE closures (about 840 B per two-column row; default 64 MiB caps the closure at about 79,900 rows; the 100,000-row chain needs about 84 MB and a larger StatementMemoryBudget); plain SELECT join buffers, matches, groups, aggregate inputs, sorting/top-N, output/DISTINCT, retained results, relation/subquery caches, LATERAL loop frames, retained inner rows and joined output, and set state share the grant; SQL spilled-result reader workspace, retained decoded rows and decoding overlap share the result grant; application-produced binary rows/keys and an undeliverable first reader refuse spilling and a session caps undisposed spilled client results at eight; CTAS admits kept rows, independent of capacity (#1776, #1762); plain hash aggregation/DISTINCT spill eligibility, key/record codec limits, an over-budget single group and eight-level repartition exhaustion retain this code; hash joins retain it for ineligible or oversized build records, decoded records that cannot fit G/4, insufficient minimum working sets, and reservations that optional arenas cannot satisfy (#1789). Also raised when the parameter values of one request need more memory than the statement budget (#2317), and when the undo of the transaction found no room in memory or in a temporary file. The message gives the reason |
| CS05068 | Execution/budgets — UPDATE target matched by multiple source associations (before writes) |
| CS05069 | Execution/budgets — direct RIGHT, FULL or parenthesized joined DML source would require a different target-outer execution tree |
| CS05070 | Execution/capabilities — FULL JOIN lacks a safe mandatory hash equality or has an unproven ON evaluation |
| CS05071 | Action planning — MERGE WHEN follows an unconditional clause of the same match kind |
| CS05072 | Execution/placement — FILTER on a non-aggregate call (42809) |
| CS05073 | Execution/placement — same-scope aggregate in FILTER (42803) |
| CS05074 | Execution/placement — GROUPING outside grouped output, or in grouping/aggregate inputs (42803) |
| CS05075 | Execution/expansion — more than 4096 grouping sets before DISTINCT (54001) |
| CS05076 | Window function placement or missing OVER (42P20) |
| CS05077 | Nested window function (42P20) |
| CS05078 | Non-positive NTILE bucket count (22014) |
| CS05079 | Window state exceeds statement memory grant (54000) |
| CS05080 | Invalid frame boundary categories (42P20) |
| CS05081 | Row variable, aggregate or window in frame offset (42P20) |
| CS05082 | Nonpositive NTH_VALUE index (22016) |
| CS05083 | OVER on a scalar function (42809) |
| CS05084 | Window frame recomputation exceeds 1,000,000 candidate input visits per statement (54000) |
| CS05085 | Execution — conflicting replacement of one column through referential actions (27000) |
| CS05086 | Offset RANGE requires exactly one ORDER BY key (42P20) |
| CS05087 | GROUPS requires ORDER BY (42P20) |
| CS05088 | NULL treatment on a function other than LAG/LEAD/FIRST_VALUE/LAST_VALUE/NTH_VALUE (42601) |
| CS05090 | Execution/internal invariant — a CTE opens more readers than its plan counted (XX000) |
| CS05091 | Prohibited expression or non-immutable function in a partial-index predicate (42P17) |
| CS05092 | Non-row-local ON CONFLICT inference predicate |
| CS05093 | SQL/JSON result cardinality or scalar-kind violation, invalid arithmetic or subscript operand, or item method operand that cannot be converted (22033/22034/22036/22038/2203B) |
| CS05094 | SQL/JSON path size, transient result memory or per-value JSONB normalization budget exceeded, or more than 1,000,000 steps in one evaluation of a SQL/JSON path, a JSONB operator or an array comparison (54000) |
| CS05095 | A streaming COPY consumer was given another statement kind |
| CS05096 | COPY TO requires the CopyTo consumer API |
| CS05097 | Syntactic or expanded target list exceeds 1,664 entries (54011); reports limit and attempted count |
| CS05098 | The history of SET CONSTRAINTS in one transaction exceeds the statement memory budget |
| CS05099 | The deterministic work charge for one regular-expression evaluation exceeds its limit |
| CS05100 | Expression-only TSVECTOR or TSQUERY in a declaration, array or JSON constructor, or collection aggregate (0A000) |
| CS05101 | Unknown text search configuration (42704) |
| CS05102 | Nonconstant text search configuration (0A000) |
| CS05103 | FULLTEXT requires 1 to 32 distinct character columns. Array, JSONB and enum keys are invalid (42804) |
| CS05104 | Malformed text vector or query (42601) |
| CS05105 | Invalid phrase distance or rank weight (22023) |
| CS05106 | Text vector, query or operand exceeds its representation limit (54000) |
| CS05107 | Text query nesting exceeds 4,096 (54001) |
| CS05108 | Rank weight array has fewer than four entries (2202E) |
| CS05109 | Rank weight array contains NULL (22004) |
| CS05110 | Indexed term exceeds 1,024 UTF-8 bytes (54000) |
| CS05111 | SPATIAL requires a stored geometry or geography column of the indexed family (42804) |
| CS05112 | A planar index requires an explicitly declared geometry SRID (42804) |
| CS05113 | Missing required geometry extent or extent specified for geography (22023) |
| CS05114 | Estimated SQL parse memory exceeds the configured byte limit |
| CS06041 | Storage or index operation failure, including denied access and storage going offline during creation. Also reports a database record-space marker other than the supported format 54, checked before any file write |
| CS06058 | Storage/durability |

[The SQL dialect](../../Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md) lists the SQLSTATE for each condition.

## Documents

OQL null placement (#1730) adds CD00013 for a malformed NULLS suffix and CD01032 for an
invalid directly constructed placement. Existing CD05018 still bounds sorting; #1632 ordering
proof probes fall back on exhaustion and add no execution failure or format change.

OQL aggregate quantifiers and native aggregates (#1729, OQ-G1) add CD00011 for a scalar/star
quantifier and CD01029 for an invalid directly constructed call quantifier. Existing CD02007
covers a statistical result outside the decimal domain, CD02008 preserves SUM/AVG nonnumber refusal, CD05001 covers
aggregate placement and CD05018 covers the same statement retained-memory exhaustion condition
for DISTINCT sets and ARRAY_AGG as for RETURNING. No disk or wire identity changes.

OQL ARRAY/FIRST comprehensions (#1728) reuse CD00002/CD00005 for malformed/deep syntax,
CD01005 for missing parameters, CD02006/CD02007/CD02008 for scalar failures and CD05001 for
invalid grouping, aggregate or metadata contexts. CD01027 identifies an empty variable in a
direct AST. Existing constructor depth and surrounding retained-result budgets also apply;
no disk or wire format changes.

OQL RETURNING (#1727) preserves existing syntax, binding and value identities for malformed
projections, duplicate names, missing parameters and scalar failures. Unsupported subqueries
and ELEMENT calls retain CK00001. CD01026 rejects empty output names in direct ASTs, CD05018
identifies retained-result budget exhaustion, and CD05019 identifies serialized result depth
including the named wrapper. Existing CD05016 covers frame-size preflight. A failure
rolls back statement writes before results become visible. The existing two-count Complete
payload accepts rows plus a matching affected count without capability negotiation.

| Code | Category |
|---|---|
| CD00001 | Language/syntax |
| CD00002 | Language/syntax |
| CD00003 | Language/syntax |
| CD00004 | Language/syntax |
| CD00005 | Language/syntax |
| CD00006 | Language/syntax |
| CD00007 | Language/syntax |
| CD00008 | Language/syntax |
| CD00009 | Language/syntax |
| CD00010 | Language/syntax |
| CD00011 | Language/syntax — ALL/DISTINCT on a scalar or star call |
| CD00012 | Language/syntax — GROUP AS without preceding GROUP BY terms |
| CD00013 | Language/syntax — NULLS without FIRST or LAST |
| CD00014 | Language/syntax — IN subquery requires SELECT RAW or SELECT VALUE (direct SELECT or compound, including a parenthesized first operand) |
| CD00015 | Language/syntax — derived FROM subquery has no alias |
| CD01002 | Binding/names |
| CD01003 | Binding/names |
| CD01005 | Binding/names |
| CD01009 | Binding/names |
| CD01014 | Binding/names |
| CD01017 | Binding/names |
| CD01023 | Binding/names |
| CD01039 | Binding/names — direct MERGE AST has an invalid source, form or action shape |
| CD01025 | Binding/names |
| CD01026 | Binding/names — empty RETURNING output name in a directly constructed AST |
| CD01027 | Binding/names — empty comprehension variable in a directly constructed AST |
| CD01028 | Binding/names — array index projection or WHEN path is not rooted in its element variable |
| CD01029 | Binding/names — invalid aggregate quantifier or target in a directly constructed call AST |
| CD01030 | Binding/names — invalid grouping alias declaration, shape or collision with FROM/UNNEST |
| CD01031 | Binding/names — GROUP AS referenced in an aggregate's row input |
| CD01032 | Binding/names — invalid null placement in a direct ordering AST |
| CD01033 | Binding/names — FROM expression has no explicit alias or implicit field name |
| CD01034 | Binding/names — unbound variable in a FROM expression without an input-row scope |
| CD01035 | Binding/names — unbound/self/forward key source reference or ambiguous/invalid joined META receiver |
| CD01040 | Binding/names — MERGE references the unavailable ON KEY target, an unnamed AST root or an invalid metadata receiver |
| CD01041 | Binding/names — empty or duplicate WINDOW name |
| CD01042 | Binding/names — unknown, self or forward window reference |
| CD01043 | Binding/names — copied window overrides PARTITION/ORDER BY or direct OVER has neither/both a name and specification |
| CD01044 | Binding/names — window in an invalid position or a window-only function without OVER |
| CD01045 | Binding/names — window nested in another window's argument or key |
| CD01046 | Binding/names — multiple MERGE UPDATE or DELETE actions select the same target document |
| CD01047 | The window frame start and end categories cannot form a frame |
| CD01048 | An explicit window frame has no ORDER BY after named windows are resolved |
| CD01049 | The invoked function does not accept an explicit window frame |
| CD01050 | FROM FIRST or FROM LAST is applied to a function other than NTH_VALUE |
| CD01051 | RESPECT NULLS or IGNORE NULLS is applied to a function other than FIRST_VALUE, LAST_VALUE, NTH_VALUE, LAG or LEAD |
| CD01052 | OVER is applied to a known scalar function |
| CD01053 | A parenthesized specification copies a named window that carries a frame |
| CD01054 | An offset RANGE frame resolves to more than one ORDER BY term |
| CD01055 | A RANGE offset is not a nonnegative numeric literal exactly representable as Decimal |
| CD01056 | A GROUPS offset is not a nonnegative Int64 integer literal |
| CD01057 | EXCLUDE appears without an explicit window frame |
| CD01058 | SEARCH needs a visible full-text index covering the requested paths and matching the optional index name |
| CD01059 | SEARCH requires a collection source alias or its path in a supported filter |
| CD01060 | SEARCH_SCORE requires a matching SEARCH in this query block and a projection or ordering context |
| CD01036 | Binding/names — VALUES references its destination binding without a source row or local declaration |
| CD01037 | Binding/names — ORDER BY over an all-RAW/VALUE compound has no named result members |
| CD01038 | Binding/names — compound ORDER BY uses an unbound result member, source metadata or star |
| CD02006 | Values/types |
| CD02007 | Values/types |
| CD02008 | Values/types |
| CD02013 | Values/types |
| CD02016 | Values/types |
| CD02018 | Values/types |
| CD02019 | Values/types |
| CD02021 | Values/types |
| CD02026 | Index key or full-text term including any field tag exceeds 1,024 bytes |
| CD02027 | Values/types — array index WHEN constant is not a supported scalar literal |
| CD02028 | Values/types — JOIN/NEST key is neither a string, NULL nor MISSING (arrays unsupported) |
| CD02029 | Invalid search argument or option object for SEARCH or USING FTS |
| CD02030 | Invalid query string, unsupported operator, positional query limit or prefix expansion limit |
| CD02031 | Analyzed document vector exceeds the full-text payload limit |
| CD02032 | A well-formed document point falls outside a planar index's half-open extent during creation or maintenance |
| CD02033 | Invalid planar query point, box, circle radius or polygon |
| CD02034 | Invalid GEO query geometry or a negative or nonfinite distance in metres |
| CD03010 | Schema/constraints |
| CD03011 | Schema/constraints |
| CD03012 | Schema/constraints |
| CD03020 | Schema/constraints |
| CD03022 | Schema/constraints |
| CD03024 | Schema/constraints |
| CD03025 | Schema/constraints — multiple array keys, UNIQUE array index, or INCLUDE MISSING with a leading array key |
| CD03026 | Schema/constraints — encoded index definition exceeds the 8,092-byte catalog record limit; refused before posting extraction or tree creation |
| CD03027 | Schema/constraints — array key source, projection or WHEN is outside the restricted expression grammar |
| CD03028 | Schema/constraints — array index WHEN exceeds 32 levels or 128 predicate nodes |
| CD03029 | USING FTS conflicts with UNIQUE, DISTINCT ARRAY, INCLUDE MISSING or WHERE |
| CD03030 | Unknown full-text analyzer |
| CD04004 | Transactions/locking |
| CD04101 | Transactions/locking |
| CD05001 | Execution/budgets |
| CD05015 | Execution/budgets — constructor, SELECT projection or result formatter depth, including its row wrapper (#1731) |
| CD06102 | Storage/durability — storage went offline during open or while the database was in use |
| CD06103 | Storage/durability |
| CD06104 | Storage/durability — storage operation failure, including denied access, ordinary index failure during create or open, or storage going offline during creation |
| CD06105 | Storage/durability — malformed or unsupported catalog or index metadata, including a repeated index registration |

## Graph

GQL path modes (#1733) retain the existing identities: malformed mode values or INSERT modes in
hand-built ASTs use CG05001; text repetition bounds above 64 use CG00005; a visited qualifying
65th hop or physical-work exhaustion uses CG05004; retained-memory exhaustion uses CG05020.
Selector execution (#1734) reuses these conditions for endpoint search, retained history states,
identity comparisons and selected output. Shortest quotas stop before longer paths; unresolved
ANY identity prefixes or exhaustive ALL WALK beyond 64 hops refuse with CG05004.
Multiple owners or properties on a point index and unsupported point options,
including nested indexConfig, dotted keys and backtick-quoted keys, use CK00001.
Unsupported vector index owners, property lists, nested indexConfig, quantization, search expansion and WITH options use CK00001.
Nested explicit modes/selectors and unselected unbounded WALK use CK00001. Selected unbounded WALK and inline predicates execute within these search budgets (#1734). BEGIN [TRANSACTION] (#1725) shares START TRANSACTION's
transaction-state diagnostics; it allocates no new identity. These changes add no disk or wire format.

| Code | Category |
|---|---|
| CG00001 | Language/syntax |
| CG00002 | Language/syntax, including a CALL body ending in WITH or having neither a write nor a final RETURN, invalid point index bounds, a missing vector LIMIT or an invalid vector dimension or similarity option |
| CG00003 | Language/syntax |
| CG00004 | Language/syntax |
| CG00005 | Language/syntax |
| CG00006 | Language/syntax |
| CG00007 | Language/syntax |
| CG00008 | Language/syntax |
| CG00009 | Language/syntax |
| CG00010 | Language/syntax |
| CG00011 | Language/syntax — SHORTEST selector requires a positive Int64 literal count |
| CG00012 | Language/syntax — list slice omits both bounds; rejected during planning |
| CG00013 | Language/syntax — EXISTS omits its nonempty braced pattern |
| CG00014 | Language — pattern comprehension requires a nonempty path and projection |
| CG00015 | A composite operation is missing its query operand |
| CG00016 | UNION and UNION ALL are mixed within one composite tree |
| CG01002 | Binding/names |
| CG01010 | Binding/names |
| CG01011 | Binding/names |
| CG01014 | Binding/names |
| CG01015 | Binding/names |
| CG01016 | Binding/names — path search prefilter references a binding introduced by a peer path in the same MATCH, with or without an explicit selector, or an inner SEARCH filter references another binding |
| CG01017 | Binding/names — missing/empty comprehension iterator declaration in a hand-built AST |
| CG01018 | Binding/names — missing reduce/list-predicate declaration or identical accumulator and iterator names |
| CG01019 | Binding/names — outer binding has a proven incompatible correlated pattern kind |
| CG01020 | Composite operand column names, order or count differ |
| CG01021 | Binding/names — named index or constraint to drop is absent |
| CG01022 | Binding/names — schema property references a variable other than its FOR declaration |
| CG01023 | Warning — statically named entity property is unknown database-wide in a read-only statement |
| CG01024 | Binding/names — a CALL result shadows an outer binding, including imported names and star expansion |
| CG01025 | Warning — OPTIONAL modifies a unit CALL, which already preserves each incoming row |
| CG01026 | SEARCH requires a visible index of the requested family and element kind |
| CG02009 | Graph size limit including 16 MiB for a node or an edge, 8,092 bytes for a definition, 127 full-text fields and 1,024-byte encoded terms |
| CG02013 | Value error including invalid point coordinates, CRS, point member, vector dimension or component, vector inequality, an unrankable vector, mismatched similarity dimensions or an invalid vector SEARCH query or limit |
| CG02014 | Values/types — invalid list-operation source or numeric slice-bound kind/range |
| CG02015 | Values/types — reduce or list predicate source is neither list nor NULL |
| CG02016 | Values/types — runtime correlated argument has an incompatible entity kind |
| CG02017 | Composite operand result shapes are incompatible |
| CG02018 | Unsupported or malformed Lucene query string with a UTF-16 offset |
| CG02019 | Full-text prefix expansion exceeded its dictionary bound |
| CG03003 | Schema, parameter or constraint mismatch, dropping a label or type that shares a full-text index, invalid GraphPoint construction, non-point literals or direct parameters in spatial functions, unsupported exact index key including point or vector, and inspecting, updating, matching or returning an entity deleted earlier in a statement with a writing CALL |
| CG03004 | Constraints — MERGE equality is null, non-finite or non-scalar |
| CG03005 | Constraints — bound MERGE node is null, absent or incompatible with its node pattern |
| CG03006 | Constraints — repeated or already-bound MERGE node has labels or properties |
| CG03007 | Constraints — MERGE relationship variable is already declared before the clause |
| CG03008 | Schema — database-wide index/constraint name is already used |
| CG03009 | Constraints — duplicate constraint kind or incompatible property type rule |
| CG03010 | Constraints — existing data violates a new named constraint, a proposed graph type, or the requirements for closing the current type |
| CG03011 | Schema — graph-type declaration or ADD/ALTER/DROP element name is invalid, an edge endpoint asks for a node type that the resulting type does not declare, a remaining edge type names the label of a dropped node type, identifying and implied labels overlap, or a request closes an absent type |
| CG03012 | Constraints — a node write omits an implied label required by its node type |
| CG03013 | Constraints — a relationship or endpoint-label write leaves the source or target node without the label its edge type requires |
| CG03014 | Constraints — a data write under a CLOSED graph type requires a new token, leaves a node without a matching node type, or leaves an undeclared label, relationship type or property on an element |
| CG03015 | Unknown full-text analyzer |
| CG03016 | Verify found a missing database, an unfinished creation or files that prevent opening the database. |
| CG03017 | Verify found a pending named script, a callback returned statements, or a declared principal is not stored as it is declared |
| CG03018 | A named script controls a transaction or savepoint, a callback returned no list or a null or blank entry, or a statement left a transaction open |
| CG03019 | A named Graph script already ran with different text. Register the new statement under a new name |
| CG03101 | Graph schema declaration error. A label, relationship type, property or index name repeats, an endpoint is missing, a property type or index kind is missing or repeated, or an index names an undeclared or incompatible property. |
| CG04007 | Transactions/locking |
| CG04022 | Transactions/locking |
| CG04023 | Transactions/locking |
| CG04024 | Transactions/locking — retryable stale Snapshot MERGE pattern decision |
| CG04025 | Transactions — schema DDL inside an explicit transaction (Cohesion policy) |
| CG05001 | Execution/budgets |
| CG05004 | Execution/budgets — physical work or qualifying 65th hop, including selectors and full-text operations |
| CG05008 | Statement parsing, planning or execution needs more execution stack than the executing thread has left; the statement fails and the session stays open |
| CG05020 | Execution/budgets — retained statement memory, including vectors, points, selector history, full-text workspace and output. Also raised when the parameter values of one request need more memory than the statement budget (#2317), and when the undo of the transaction found no room in memory or in a temporary file. The message gives the reason |
| CG05022 | Execution — selected shortest-path record is absent while reconstruction's operation remains active |
| CG05023 | Execution — invalid bound MERGE pattern lock identity |
| CG05024 | Execution — aggregate inside a list comprehension predicate or projection |
| CG05025 | Execution — malformed reduce/list-predicate body or aggregate inside that body |
| CG05026 | Planning — reduce shape/type analysis exceeds 65,536 visited nodes or closure steps |
| CG05027 | Execution — malformed or missing correlated subplan or missing argument |
| CG05028 | Execution — malformed pattern comprehension, aggregate projection, or missing collection plan |
| CG05029 | A composite query contains a modifying operand |
| CG05030 | UNION duplicate-elimination state exceeds the statement memory budget |
| CG05031 | Internal statement lookup unexpectedly lacks its key; original cause is retained |
| CG05032 | EXCEPT or INTERSECT retained frames/rows/hash state exceeds the statement memory budget |
| CG05033 | A composite operand contains a writing CALL, or a CALL body combines a composite query with a write |
| CG05034 | Estimated GQL parse memory exceeds the configured byte limit |
| CG06006 | Storage/durability — storage or index failure, including denied access and storage going offline during creation. Also reports malformed catalog records, including unknown owner bytes, invalid point extents and invalid vector dimensions or similarities |
| CG06012 | Storage/durability — storage went offline during open or while the database was in use |
| CG06017 | Unsupported Graph record or tree registration version, including format 6 during clean or crash open |
| CG06018 | Storage/durability |
| CG06019 | Format — the graph catalog record version differs from 12. Recreate the database. |
| CG07005 | Protocol or transport error including malformed typed values and invalid result headers |
| CG08021 | Configuration |
| CG09019 | Lifecycle |

## Blob

| Code | Category |
|---|---|
| CB02007 | Values/types |
| CB04001 | Transactions/locking |
| CB05001 | The undo of the transaction found no room in memory or in a temporary file. The message gives the reason. Commit in smaller transactions |
| CB06002 | Storage/durability — storage went offline during open or while the database was in use |
| CB06003 | Storage/durability |
| CB06004 | Storage/durability |
| CB06005 | Storage/durability — storage operation failure, including denied access, ordinary index failure during create or open, or storage going offline during creation |
| CB06006 | Storage/durability — malformed or unsupported catalog or index metadata |
| CB09003 | The engine state prevents a Blob session from starting an exchange |

| Code | Condition | Client behavior |
|---|---|---|

## KeyValuePair

| Code | Category |
|---|---|
| CV00001 | Language/syntax |
| CV00003 | Language/syntax |
| CV00004 | Language/syntax |
| CV00005 | Language/syntax |
| CV00006 | Language/syntax |
| CV00007 | Language/syntax |
| CV00008 | Language/syntax |
| CV00009 | Language/syntax |
| CV00010 | Language/syntax |
| CV00011 | Language/syntax |
| CV00016 | Language/syntax |
| CV00018 | Language/syntax |
| CV00020 | Language/syntax — a WRITE has no put or delete |
| CV01017 | Binding/names |
| CV02012 | Values/types |
| CV02013 | Values/types |
| CV02014 | Values/types |
| CV02015 | Values/types |
| CV03002 | Schema/constraints |
| CV04019 | Transactions/locking |
| CV04101 | Transactions/locking |
| CV06102 | Storage/durability — storage went offline during open or while the database was in use |
| CV06104 | Storage/durability — unsafe creation state, missing sidecars or incomplete durable data |
| CV06105 | Storage/durability — storage or index failure, including denied access and storage going offline during creation, or malformed catalog records |
| CV06106 | Storage/durability — interrupted creation, including an unfinished primary-index bootstrap |

## Rules-audit condition additions

These identities fill previously empty diagnostic carriers. Existing messages, public exception types,
SQLSTATEs, wire error categories and storage formats remain unchanged unless a SQLSTATE is shown.
The CK conditions are shared where all models perform the same operation. Framework argument
and invariant exceptions and lower child-root typed failures retain their documented contracts.

| Code | Condition | SQLSTATE |
|---|---|---|
| CK02001 | Row accessor requires another value type | — |
| CK02002 | Required row value is NULL | — |
| CK02003 | A dense vector has a dimension outside 1 through 16,000 | — |
| CK02004 | A dense vector component is nonfinite or its encoded zero is noncanonical | — |
| CK02005 | A distance comparison receives vectors with different dimensions | — |
| CK02006 | An array descriptor or cell lacks a supported scalar element type | — |
| CK02007 | An array exceeds 65,535 elements | — |
| CK02008 | Malformed array header, bitmap, element payload or wire cell boundary | — |
| CK02009 | Malformed or unsupported two-dimensional geometry structure or encoding | — |
| CK02010 | Z or M dimension in spatial input | — |
| CK02011 | Geometry exceeds 32 levels, 65,536 positions or 4,096 descendants | — |
| CK02012 | Nonfinite spatial ordinate | — |
| CK02013 | Invalid or inconsistent spatial reference identifier | — |
| CK02014 | Unsupported geographic SRID or out-of-range longitude or latitude | — |
| CK02015 | Length, precision or scale on a spatial type descriptor | — |
| CK02016 | Invalid UTF-8 in a string component read or skipped in a key, value or array | — |
| CK03001 | Logical database or storage already exists | — |
| CK03002 | Logical database is absent | — |
| CK04001 | Requested isolation level is unsupported | — |
| CK04002 | Statement operation has already completed; MERGE includes session end during writer/parent/pattern waits or late grants while the database is live (database disposal retains CG09019) | — |
| CK04003 | Active statement apply bracket is absent | — |
| CK04004 | Session already has an active transaction | — |
| CK04005 | Transaction has already ended | — |
| CK04006 | Transaction commit or rollback is in progress | — |
| CK04007 | Running operation prevents transaction commit | — |
| CK04008 | Undo marker is foreign, released, discarded or ended; undo control context is foreign, stale, a statement view or a snapshot pin (#1726) | — |
| CK04009 | Partial undo or failed statement memory compensation is running or incomplete, or a statement/control/end prevents control admission; retry its target or an earlier marker, or roll back the transaction (#1726). Also after a temporary undo file could not be read | — |
| CK04010 | An open write stream prevents undo marker creation, release or rollback-to (#1726) | — |
| CK04011 | A transaction has reached the supported limit of 65,535 open write streams (#1726) | — |
| CK04012 | Savepoint control requires an explicit transaction with an owned kernel binding (#1726) | — |
| CK04013 | The named savepoint does not exist in the current transaction (#1726) | — |
| CK04014 | The SQL statement deadline expired while waiting for a journal checkpoint. This wait can retain model grants, a snapshot pin, the DDL definition lease and a script's apply lease. LockTimeout applies only to lock waits (#1283) | 57014 |
| CK06004 | Database path lookup failed, the directory is unsafe, automatic restart cannot prove exclusive access, or sidecar bytes or foreign entries remain without a data file. | — |
| CK06005 | Physical storage is absent | — |
| CK06006 | Write admission paused for a pending journal checkpoint; persistent failures retain the offline window (#1283) | — |
| CK06008 | Another engine or process is using or creating the database. Close it there and retry. | — |
| CK06009 | The server is still opening the database at the login's deadline. Connect again later. | — |
| CK07003 | Session operations overlap | — |
| CK07004 | Session is closed | — |
| CK07005 | SQL export has invalid request parameters, response ordering, payload size or terminal counters | — |
| CK07006 | The database of the session was closed or dropped. The server ends the session | — |
| CS06059 | Malformed persisted SQL catalog metadata, including a duplicate table id or name, a live table id pending reclamation or a missing, duplicate or invalid script receipt continuation | XX001 |
| CS06060 | SQL catalog metadata format/version is unsupported | 0A000 |
| CS06062 | Recorded text analyzer or version is unavailable | 0A000 |
| CS06061 | Sequence catalog definition, reservation or ownership is malformed | XX001 |
| CS07001 | A full COPY window waited 30 seconds without delivery progress | — |
| CS07002 | A COPY acknowledgment is malformed, decreases, exceeds the frames sent or arrives out of order | — |
| CD04102 | Write conflict, in a transaction at SNAPSHOT, with a change committed after the snapshot; the message names the document, the collection, its indexes or its documents | — |
| CD04103 | Expected document version differs | — |
| CD04104 | No explicit document transaction is open for COMMIT or ROLLBACK (#1725) | — |
| CD04105 | OQL collection/index DDL inside an explicit transaction (#1725) | — |
| CD05016 | Result byte/frame limit exceeded | — |
| CD05018 | Retained SELECT sources/groups, window partitions/keys/frames/replay inputs/results, compound equality/multiset/sort/output state, ordered candidate buckets, aggregate state/values, DML pending buffers including MERGE actions, RETURNING results or index-build workspace exceed the statement memory budget (#1632, #1727, #1729, #1753, #1755, #1804, #1805, #1808). Also raised when the parameters or the stored document of one request need more memory than the budget (#2317), and when the undo of the transaction found no room in memory or in a temporary file. The message gives the reason | — |
| CD05019 | Serialized RETURNING value exceeds 256 levels, including the named projection wrapper (#1727) | — |
| CD05020 | Shared work budget exhausted in subqueries, expression sources, key joins, MERGE probes, set operations or windows (#1731, #1732, #1804, #1805) | — |
| CD05021 | Statement planning, EXPLAIN or evaluation needs more execution stack than the executing thread has left; the statement fails and the session stays open (#1803) | — |
| CD05023 | Multiple MERGE INSERT actions select the same destination key (#1804) | — |
| CD05024 | Replaying frames for registered aggregates or volatile aggregate arguments visits more than 1,000,000 members across the statement (#1805) | — |
| CD05025 | Estimated OQL parse memory exceeds the configured byte limit | — |
| CD07001 | Session belongs to another database | — |
| CD09001 | Collection handle is stale | — |
| CB01001 | Container is absent | — |
| CB01002 | Blob is absent | — |
| CB03001 | Container already exists | — |
| CB03002 | Blob exists while overwrite is disabled | — |
| CB04002 | Write conflict, in a transaction at SNAPSHOT, with a change committed after the snapshot; the message names the blob, the container or its blobs | — |
| CB09001 | Container handle is stale | — |
| CB09002 | Engine cannot start the requested server | — |
| CV05001 | Put execution produced no outcome row | — |
| CV05002 | Executor request kind is unsupported | — |
| CV06107 | Entry-space marker is unsupported or missing from a registered primary | — |
| CV07001 | Session belongs to another database | — |

## Developer function conditions

Engine builders register application functions in the same frozen per-engine catalog as native
functions. Callback failures retain the original exception as their inner exception. At the function
boundary, existing Database, storage and timeout failures keep their identity. Engine execution
retains its existing failure classification and statement cancellation contract. These additions
change no persisted format, wire frame, protocol version, or SQLSTATE. Function-name and overload
failures use the binding category; return-type failures use the value category.

| Code | Condition | SQLSTATE |
|---|---|---|
| CG05021 | Graph application function callback failed | — |
| CD05017 | Document application function callback failed | — |
| CV00019 | CALL is missing its function name | — |
| CV01018 | Key-value function is absent from the engine catalog | — |
| CV01019 | No key-value function overload accepts the argument count | — |
| CV01020 | No key-value function overload accepts the exact argument types | — |
| CV01021 | More than one key-value function overload accepts the NULL-compatible arguments | — |
| CV02016 | Key-value function result violates its declared return type | — |
| CV02017 | A key-value parameter, function argument or declaration uses a dense vector, spatial value or SQL array | — |
| CV05003 | Key-value application function callback failed | — |
| CV05004 | The undo of the transaction found no room in memory or in a temporary file. The message gives the reason. Commit in smaller transactions | — |
| CV05005 | Estimated command parse memory, or the memory for the decoded parameter values of one command (#2317), exceeds 64 MiB | — |

## Planar operations

`Database.Types.Spatial` owns `SpatialException.Code`. Models can translate its
`SpatialErrorCode` independently. `IsValid` reports a `SpatialValidity`
reason for invalid topology without throwing.

General geometry and geography remain unsupported in model columns and parameters.
Graph accepts its own point value with a shared XY coordinate and optional Z.
The model refusal codes are `CS05057` for SQL, `CD02008` for Documents,
`CG03003` for Graph and `CV02017` for KeyValuePair. SQL compiled schemas
report `UnsupportedType`.

| Condition | Meaning |
|---|---|
| `MixedSrid` | The operands have unequal SRIDs, including zero versus a specified identifier |
| `InvalidDistance` | The comparison threshold is negative or nonfinite |

## Text analysis conditions

`Database.Types.Text` is an independently consumable child root. Its `TextException.Code` uses
`TextErrorCode`, outside the model diagnostic namespace, like the other typed child-root failures.
No model translates these codes yet; model-owned diagnostics belong with the future text consumers.

| Code | Condition |
| --- | --- |
| `UnknownAnalyzer` | Analyzer name is unavailable (names are case-sensitive) |
| `AnalyzerVersionMismatch` | The requested analyzer version is unavailable |
| `InvalidUnicode` | Input contains an invalid Unicode scalar sequence |
| `InvalidLexeme` | An explicit lexeme is empty, contains a null or exceeds 2,047 UTF-8 bytes |
| `VectorTooLarge` | The vector's lexeme/position payload exceeds 1,048,575 bytes |
| `QuerySyntax` | The input contains an unexpected token, an unclosed group, or an incomplete query expression |
| `QueryTooLarge` | A query operand exceeds 2,046 UTF-8 bytes or its starting byte offset reaches 1,048,575 |
| `QueryTooDeep` | The input or resulting expression exceeds 4,096 nesting levels |
| `InvalidQueryDistance` | An input phrase distance falls outside 0 through 16,384 |
| `UnsupportedQueryConstruct` | A Lucene query uses a construct outside the supported subset |
| `InvalidRankWeights` | Fewer than four rank weights were supplied, or one of the first four exceeds one |
