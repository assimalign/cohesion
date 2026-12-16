# Database error codes

A Database diagnostic identity is two uppercase letters followed by five decimal digits.
The prefix identifies the component that owns the failure. The suffix is allocated within
one of the categories below; it is an identity, not an ordinal that callers should interpret.
The suffix has the form `CCNNN`: two category digits and three condition digits.
Use the complete code for branching. Allocation is append-only within a category; never
reuse a published identity for another condition. Allocate after the highest assigned number
in the chosen category or documented subcategory; leave retired identities reserved. `00000` is unassigned.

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

The code migration changes diagnostic strings and corresponding legacy message prefixes.
It does not change SQLSTATE values, numeric wire error kinds, frame layouts, protocol versions,
or disk formats. A diagnostic carries its code separately from its unprefixed message; legacy
message-only failures carry one prefix. Framework argument guards keep .NET exception contracts
and do not gain synthetic database identities. Compiler/analyzer diagnostic identifiers such as
`COHDBSDK` and `COHRES` are independent and remain unchanged.

This registry covers the Database edit boundary. CK does not reserve codes for unrelated
Cohesion libraries or resource areas. Cache has its prefix reserved even when an operation
reports through the existing cache result vocabulary rather than an exception diagnostic.

Language stack backstops use SQL `CS05004`, Graph `CG05008` and Documents `CD05021`.
Each refuses the statement while keeping the session usable, including over TCP; none ends
the process. The per-model rows below describe the guarded stages.

Process-crash test reopening (#1713) changes no error identity or engine behavior. An underlying
sharing/lock violation (Windows HRESULT 0x80070020/0x80070021, or EWOULDBLOCK/EAGAIN errno
11 on Linux and 35 on macOS) still fails open with Blob CB06005,
Documents CD06104 or Graph CG06006, retaining the I/O cause. Only the test harness retries those
causes; unrelated errors propagate immediately. Its 30-second timeout names the file and last
error and has no production diagnostic code.

## Kernel migration

| Previous code | Code | Condition family |
|---|---|---|
| COHDBL001 | CK00001 | Unsupported language clause, including COPY FROM, array use in VIRTUAL generation, JSON_TABLE PLAN or PLAN DEFAULT and a direct LATERAL source item in UPDATE FROM, DELETE USING or MERGE USING |
| New (#1789, EN-X1) | CK05001 | Engine temporary physical-byte quota exceeded |
| New (#1789, EN-X1) | CK05002 | Statement temporary physical-byte quota exceeded |
| New (#1789, EN-X1) | CK05003 | Temporary page would cross the engine free-space reserve |
| New (#1789, EN-X1) | CK05004 | Temporary page/record integrity failure, including a join directory hash mismatch, or retry of a failed reader; retries raise no damage event/counter (no durable-storage fence) |
| New (#1789, EN-X1) | CK05005 | Temporary space unavailable: probe, lease, sweep, create, read, write or close I/O failure |
| New (#1789, EN-X1) | CK05006 | Encoded sort record exceeds its declared maximum |
| COHDBS001 | CK06001 | Storage format refusal |
| COHDBS002 | CK06002 | Storage offline |
| COHDBS003 | CK06003 | Record or page corruption |
| New (#1283) | CK06006 | Write admission paused for a pending journal checkpoint (Degraded health) |
| New (owner decisions 115 and 121) | CK06007 | Unix root grants group write or access to others; a named foreign entry, failed directory inspection or failed mode change prevents automatic tightening |
| COHDBI001 | CK06101 | A registered index root has an unsupported physical format |
| COHDBI002 | CK06102 | An attached index reaches damaged metadata or node data |
| New (#1626) | CK06103 | Full-text prefix expansion exceeded its term or dictionary visit limit |
| New (#1626) | CK06104 | Full-text negation has no positive posting operand to supply candidates |
| New (#1626) | CK06105 | Rank normalization unavailable from a posting index (unique-word divisors; cover density with a document-length divisor) |
| New (#1626) | CK06107 | Full-text key is empty, not valid UTF-8, contains a null character or exceeds 1,024 bytes |
| New (#1626) | CK06108 | Sorted posting build input has an invalid length, key, payload, document reference or ordering |
| New (#1626) | CK06109 | Sorted posting build requires a newly created, empty index reserved for this build |
| COHDBP001 | CK07001 | Diagnostic truncation notice |
| COHDBP002 | CK07002 | Transaction status refusal |
| COHDBTCP001 | CK07101 | TCP listener host/address refusal |
| New (#1790) | CK07102 | HTTP health listener bind failure; structured diagnostic retains the socket cause |
| COHDBO001 | CK08001 | Listener option refusal |
| COHDBO002 | CK08002 | Session count refusal |
| COHDBO003 | CK08003 | Server timeout refusal |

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

## Sql migration

SQL syntax uses `CS00001`–`CS00099`. `CS00009` is the informational note for an omitted
statement semicolon; it does not refuse parsing or execution. `CS00100` is retired and reserved:
the migration described it as a profile refusal, but the parser used it for this note.
Recognized unsupported clauses use `CK00001`.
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
CS02034 for malformed ESCAPE and CS05040 for the existing linguistic work budget.
Postfix casts use the existing CAST CS02 conditions; malformed suffixes use CS00003.
The PostgreSQL LIKE operator spellings `~~`, `~~*`, `!~~` and `!~~*` produce CK00001. Exponentiation uses the diagnostics of POWER.

Sequence session reset (#1717) reuses CS04070 for DISCARD inside BEGIN and CK07002 for malformed
two-byte statement Ready (I/T/E plus 0/1 retained state). Host timeout reset values survive DISCARD;
clean Ready certification avoids a reset exchange. No new diagnostic identity is allocated.

Identity integration corrections (#1717) preserve CS02002 for allocator exhaustion, including
column-context wrapping, and CS04067 for an identity incarnation removed during planning.
CS06061 remains a persisted sequence metadata failure; live/retired owner collisions retain
their existing catalog refusal, and admission is read-only even on malformed images. OVERRIDING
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
The declared-script `CS03201`–`CS03205` refusals retain their existing message-only contract;
structured-carrier messages remain unprefixed.

| Previous code | Code | Category |
|---|---|---|
| SQL0001 | CS00001 | Language/syntax |
| SQL0002 | CS00002 | Language/syntax |
| SQL0003 | CS00003 | Invalid SQL syntax, including INITIALLY DEFERRED without DEFERRABLE or timing on CHECK or NOT NULL (42601) |
| SQL0004 | CS00004 | Retired (E3): non-built-in type names are left to the engine catalog; identity remains reserved |
| SQL0005 | CS00005 | Language/syntax |
| SQL0006 | CS00006 | Language/syntax |
| SQL0007 | CS00007 | Language/syntax |
| SQL0008 | CS00008 | Language/syntax |
| SQL0100 / CS00100 (retired) | CS00009 | Language/syntax — omitted semicolon (Information) |
| New (#1720, SQ-H2 fixes) | CS00010 | Language/syntax — GROUPING SETS inside ROLLUP or CUBE (42601) |
| New (#1526, SQ-W1) | CS00011 | Window function argument count or call modifier (42601) |
| New (#1012, SQ-I1) | CS00012 | Malformed or incomplete transaction isolation mode (42601) |
| New (#1792) | CS00013 | LATERAL introduces an invalid source, such as a bare table name or a parenthesized join |
| COHSQLE005 | CS01005 | Invalid column reference in INSERT VALUES or a row count, including a count subquery referencing its owner or an ancestor. Also used for a generated column in a COPY table list (42P10). |
| COHSQLE006 | CS01006 | Binding/names, including an invalid ARRAY_TO_JSON argument or arity and unresolved polymorphic JSON input, or a missing search signature such as array `&&` query (42883) |
| COHSQLE008 | CS01008 | Binding/names |
| COHSQLE009 | CS01009 | Binding/names |
| COHSQLE014 | CS01014 | Binding/names |
| COHSQLE015 | CS01015 | A column or qualified relation cannot be bound, including an unknown or ambiguous reference, an unusable NATURAL or USING column, or a LATERAL body referencing a later FROM item |
| COHSQLE016 | CS01016 | Binding/names |
| COHSQLE019 | CS01019 | Binding/names |
| COHSQLE020 | CS01020 | Binding/names |
| COHSQLE023 | CS01023 | Binding/names |
| COHSQLE026 | CS01026 | Binding/names |
| COHSQLE028 | CS01028 | Binding/names |
| COHSQLE051 | CS01051 | Binding/names |
| COHSQLE052 | CS01052 | A referenced object is undefined, including a SET CONSTRAINTS name absent from its schema or an unsupplied SQL/JSON path variable (42704) |
| New (#1715, SQ-M1) | CS01053 | Binding/names — merge_action() outside MERGE RETURNING |
| New (#1719, SQ-R1) | CS01054 | Binding/names — Recursive definition lacks a top-level anchor UNION [ALL] recursive term (42P19) |
| New (#1719, SQ-R1) | CS01055 | Binding/names — Recursive reference in the anchor (42P19) |
| New (#1719, SQ-R1) | CS01056 | Binding/names — Recursive reference inside a scalar, IN, quantified or EXISTS subquery (42P19) |
| New (#1719, SQ-R1) | CS01057 | Binding/names — Recursive reference on the nullable side of an outer join (42P19) |
| New (#1719, SQ-R1) | CS01058 | Binding/names — Recursive reference under INTERSECT ALL (42P19) |
| New (#1719, SQ-R1) | CS01059 | Binding/names — Recursive reference in a prohibited EXCEPT operand (42P19) |
| New (#1719, SQ-R1) | CS01060 | Binding/names — Recursive term has more than one self-reference (42P19) |
| New (#1719, SQ-R1) | CS01061 | Binding/names — Aggregate at the query level containing a recursive reference (42P19) |
| New (#1720, SQ-H2) | CS01062 | Binding/grouping — GROUPING argument is not a grouping expression of the associated query level (42803) |
| New (#1720, SQ-H2) | CS01063 | Binding/grouping — GROUPING requires 1–31 non-star expression arguments (54023) |
| New (#1526, SQ-W1) | CS01064 | Duplicate WINDOW name (42P20) |
| New (#1526, SQ-W1) | CS01065 | Unknown window or forward WINDOW reference (42704) |
| New (#1526, SQ-W1) | CS01066 | Copied window overrides PARTITION BY/ORDER BY or copies an explicit frame (42P20) |
| New (#1722, SQ-N1) | CS01067 | Invalid JSON access or IS JSON operand signature (42883) |
| New (#1722, SQ-N2) | CS01068 | SQL/JSON path requires a string constant or parameter. JSON_TABLE paths require string literals (42804) |
| New (#1722, SQ-N2) | CS01069 | Invalid SQL/JSON context, path, DEFAULT or RETURNING signature (42804) |
| New (#1724, SQ-C1) | CS01070 | Invalid, duplicate or incompatible COPY option |
| New (#1724, SQ-C1) | CS01071 | Duplicate COPY output column or FORCE_QUOTE column outside the export |
| New (#1792) | CS01072 | A LATERAL body or table function argument references the left input from the right side of a RIGHT or FULL join (42P10) |
| New (#1792) | CS01073 | A derived query or VALUES source references a preceding FROM item without LATERAL. The hint to add the keyword appears when the intervening joins permit that reference (42P01 for a table, 42703 for an unqualified column) |
| New (#1793) | CS01074 | An ORDER BY expression precedes a still-unmatched DISTINCT ON key (42P10) |
| New | CS01075 | Subquery in a CHECK constraint, including domain CHECK (permanent refusal, 0A000) |
| New | CS01076 | Subquery in a DEFAULT expression, including a domain DEFAULT or an indirect read through a SQL function (permanent refusal, 0A000) |
| New | CS01077 | SELECT INTO in a COPY query (permanent refusal, 0A000) |
| New | CS01078 | Utility command in a COPY query (permanent refusal, 0A000) |
| New | CS01079 | Row lock outside a top-level SELECT (permanent refusal, 0A000) |
| New | CS01080 | Multiple locking clauses on one SELECT (0A000) |
| New | CS01081 | Row locking with a set operation (0A000) |
| New | CS01082 | Row locking with DISTINCT or DISTINCT ON (0A000) |
| New | CS01083 | Row locking with GROUP BY (0A000) |
| New | CS01084 | Row locking with HAVING (0A000) |
| New | CS01085 | Row locking with an aggregate (0A000) |
| New | CS01086 | Row locking with a window function (0A000) |
| New | CS01087 | Set-returning function in a locking SELECT list (0A000) |
| New | CS01088 | System relation as a row lock target (0A000) |
| New | CS01089 | View as a row lock target (0A000) |
| New | CS01090 | Derived table, CTE, table function or VALUES source as a row lock target (0A000) |
| New | CS01091 | Row lock target on the nullable side of an outer join (0A000) |
| New | CS01092 | Missing or ambiguous row lock target in FROM |
| New | CS01093 | Missing, misplaced, redundant or incompatible column-definition list on a table function |
| New | CS01094 | A set-returning function appears in a scalar expression, including a SELECT target or WHERE predicate |
| New | CS01095 | No unique supported generate_series or unnest signature matches the supplied arguments (42883 or 42725) |
| New | CS01096 | FORMAT JSON on a JSON constructor argument, query or output (0A000) |
| New | CS01097 | Duplicate JSON_TABLE column or path name anywhere in the same source (42712) |
| New | CS01110 | ALTER TYPE requires an enum and the named type is a domain or built-in type (42809) |
| COHSQLE001 | CS02001 | Division or remainder by zero, including SQL/JSON path arithmetic outside a predicate (22012) |
| COHSQLE002 | CS02002 | Values/types — identity or standalone sequence range exhaustion (#1717) |
| COHSQLE003 | CS02003 | Values/types |
| COHSQLE010 | CS02010 | Values/types |
| COHSQLE011 | CS02011 | Unsupported cast, including incompatible array elements and direct casts between SQL arrays and JSON or JSONB. The latter include a conversion hint. |
| COHSQLE012 | CS02012 | Values/types |
| COHSQLE018 | CS02018 | Invalid ordering ordinal, CAST declaration or row count. A NULL, negative or noninteger count names LIMIT, OFFSET, FETCH or TOP |
| COHSQLE022 | CS02022 | Invalid text representation, including an unknown enum label (22P02) |
| COHSQLE034 | CS02034 | A LIKE, ILIKE or SIMILAR TO escape is neither empty nor one Unicode scalar, or a LIKE or ILIKE pattern ends with its escape character |
| COHSQLE046 | CS02046 | Values/types |
| COHSQLE047 | CS02047 | Values/types |
| COHSQLE048 | CS02048 | Values/types |
| COHSQLE055 | CS02055 | Incompatible value types, including distinct enums, COLLATE on an enum, an undeclared enum result, JSONB containment and key operands, array operand or element types, and an array index, dimension or start argument of the wrong SQL type (42804) |
| COHSQLE062 | CS02062 | Values/types |
| COHSQLE063 | CS02063 | Values/types |
| New (#1447) | CS02064 | ALTER COLUMN TYPE old value, USING result, dependent DEFAULT or generation expression lacks an assignment cast, including an array element coercion (42804) |
| New (#1719, SQ-R1) | CS02065 | Values/types — Recursive anchor, recursive output or declared column-list width mismatch (42601) |
| New (#1719, SQ-R1) | CS02066 | Values/types — Recursive UNION changes the anchor type, domain or type modifiers; cast hint (42804) |
| New (#1719, SQ-R1) | CS02067 | Values/types — Recursive UNION changes or conflicts with the anchor collation; COLLATE hint (42P21) |
| New (#1526, SQ-W1) | CS02068 | Non-integer navigation offset or bucket count (42804) |
| New (#1526, SQ-W1) | CS02069 | Incompatible navigation value and default types (42804) |
| New (#1526, SQ-W2) | CS02070 | Noninteger ROWS frame offset (42804) |
| New (#1526, SQ-W2) | CS02071 | NULL frame offset (22004) |
| New (#1526, SQ-W2) | CS02072 | Negative frame offset (22013) |
| New (#1526, SQ-W2) | CS02073 | Noninteger NTH_VALUE index (42804) |
| New (#1526, SQ-W3) | CS02074 | Unsupported RANGE offset ordering-key domain (0A000) |
| New (#1526, SQ-W3) | CS02075 | Incompatible RANGE offset domain (0A000) |
| New (#1526, SQ-W3) | CS02076 | Negative or NaN RANGE offset (22013) |
| New (#1721, SQ-O2) | CS02077 | Invalid bitwise operand or non-INTEGER shift count (42804) |
| New (#1722, SQ-N1) | CS02078 | Malformed JSON access or assignment input, invalid Unicode/UTF-8 or depth over 128 (22032) |
| New (#1722, SQ-N1) | CS02079 | JSON kind cannot convert to the requested numeric or Boolean scalar (22023) |
| New (#1722, #1788) | CS02080 | Incompatible declared CASE/COALESCE alternatives, incompatible types in a VALUES source column or an unresolved polymorphic/unsupported parameter alternative (42804/42846) |
| New (#1722) | CS02081 | Invalid or unsupported SQL/JSON path, including a datetime template, refused before rows (42601/0A000) |
| New (#1722) | CS02082 | SQL/JSON structural error, including strict size on a scalar, keyvalue on a non-object or subscript outside INTEGER range (22033/22039/2203A/2203C) |
| New (#1722, SQ-N2) | CS02083 | Empty SQL/JSON sequence with ERROR ON EMPTY (2203F) |
| New (#1722) | CS02084 | JSONB input or a SQL/JSON context, literal, arithmetic result, item method or descent level exceeds its numeric bounds (22003/22023/22036) |
| New | CS02085 | An ARE, SIMILAR TO or SQL/JSON like_regex pattern has invalid syntax or uses an unsupported construct |
| New | CS02086 | A pattern exceeds a syntax or automaton admission limit |
| New | CS02087 | A regex operand, SIMILAR TO pattern or escape has a non-text type |
| New | CS02088 | The effective collation of a regular-expression operator or function is nondeterministic |
| New | CS02089 | A regex or SQL/JSON like_regex flag is unknown, requests an unsupported syntax mode or requests global matching outside REGEXP_REPLACE and REGEXP_MATCHES |
| New | CS02090 | A scalar regex start, N, endoption or subexpr value is outside its allowed range (PostgreSQL 22023) |
| New | CS02091 | A generate_series step is zero (22023) |
| New | CS02092 | A requested series value cannot be represented exactly or a series count or ordinal exceeds BIGINT |
| New (#1798) | CS02093 | A referenced SQL/JSON PASSING value cannot be mapped to a path item (22023) |
| New (#1798) | CS02094 | Invalid SQL/JSON datetime method input, source type or time precision, or a datetime outside the JSON rendering range (22031/22008) |
| New (#1798) | CS02095 | A SQL/JSON datetime conversion or comparison requires a session time zone (0A000) |
| New (#1796) | CS02096 | Malformed one-dimensional array input, incompatible element types, an array-valued input to ARRAY(query) or array_agg, an empty constructor without a cast, or an unsupported CLR array parameter shape |
| New | CS02097 | A JSON object constructor or aggregate received a SQL NULL, array, JSON or JSONB key (22023 or 22004) |
| New | CS02098 | A JSON object constructor or aggregate with UNIQUE KEYS received a duplicate coerced key (22030) |
| New | CS02099 | ARRAY_POSITION requires a non-NULL initial position when the search reaches its start argument (22004) |
| New | CS02110 | An enum label exceeds 63 UTF-8 bytes or contains a zero byte (42602). |
| New | CS02111 | No enum order key fits between the neighbors within 32 bytes (54000). |
| New | CS02112 | ALTER TYPE names a missing neighbor or a missing label to rename (22023). |
| New | CS02113 | ENUM_FIRST or ENUM_LAST on an empty enum (55000). |
| COHSQLE024 | CS03024 | Schema/constraints |
| COHSQLE025 | CS03025 | Schema/constraints |
| COHSQLE027 | CS03027 | Schema/constraints |
| COHSQLE029 | CS03029 | Schema/constraints |
| COHSQLE030 | CS03030 | Schema/constraints |
| COHSQLE031 | CS03031 | Schema/constraints |
| COHSQLE033 | CS03033 | Schema/constraints, including a view replacement that changes a declared array element type |
| COHSQLE035 | CS03035 | Schema/constraints |
| COHSQLE037 | CS03037 | Schema/constraints |
| COHSQLE038 | CS03038 | Schema/constraints |
| COHSQLE039 | CS03039 | A foreign-key check fails at the statement, SET CONSTRAINTS IMMEDIATE, or commit (23503) |
| COHSQLE049 | CS03049 | Schema/constraints |
| COHSQLE050 | CS03050 | Duplicate definition, including a repeated enum label |
| COHSQLE053 | CS03053 | Schema/constraints |
| COHSQLE054 | CS03054 | Invalid foreign-key definition, including actions that would assign a generated referencing column. |
| COHSQLE056 | CS03056 | A dependent schema object prevents the requested column change, including DROP or TYPE on a generation input of either kind. A joint migration that would remove or retype a generated column or its inputs, or rewrite their table, reports this dependency under CS03105. This includes a joint migration removing a column from a retained INCLUDE index and a SQL column drop retiring a unique index required by a foreign key. |
| COHSQLE059 | CS03059 | Schema/constraints, including a non-immutable call in an array CHECK |
| COHSQLE061 | CS03061 | Schema/constraints |
| COHSQLE065 | CS03065 | Schema/constraints |
| COHSQLE066 | CS03066 | Schema/constraints |
| New (#1716) | CS03067 | Schema/constraints — TRUNCATE omits a required referencing table (0A000) |
| New (#1716) | CS03068 | Schema/catalog — CTAS output names are missing, blank, duplicate or have the wrong width (42601) |
| New (#1717) | CS03069 | Schema/catalog — invalid resolved sequence options (22023) |
| New (#1717) | CS03070 | Schema/catalog — occupied sequence/table/view relation name (42P07) |
| New (#1717) | CS03071 | Schema/catalog — sequence namespace is absent (3F000) |
| New (#1717) | CS03072 | Schema/catalog — sequence definition exceeds the record limit (54000) |
| New (#1717, SQ-S2) | CS03073 | Schema/catalog — sequence name or object identity is absent (42P01) |
| New (#1717, SQ-S2) | CS03074 | Schema/catalog — sequence operation in a persisted expression or declared provisioning script is unsupported (0A000) |
| New (#1717, SQ-S2) | CS03075 | Schema/catalog — setval value is outside the sequence bounds (22003) |
| New (#1717, SQ-S2) | CS03076 | Schema/expression — sequence value in an unsupported evaluation context, including NEXT VALUE FOR in RETURNING, or detached from execution (0A000) |
| New (#1717, SQ-S2) | CS03077 | Schema/expression — malformed sequence reference or runtime sequence-call argument (22023) |
| New (#1717, SQ-S3) | CS03078 | Schema/identity — ADD GENERATED requires NOT NULL (55000) |
| New (#1717, SQ-S3) | CS03079 | Schema/identity — column has no identity (55000) |
| New (#1717, SQ-S3) | CS03080 | Schema/dependency — sequence required by identity or column default (2BP01) |
| New (#1717, SQ-S3) | CS03081 | Schema/ownership — invalid sequence OWNED BY target or identity ownership change (55000) |
| New (#1630, SQ-P1) | CS03082 | Partial predicate on a primary key (42P16) |
| New (#1630, SQ-P1) | CS03083 | Type change of a column read by a partial-index predicate (0A000) |
| New (#1630, SQ-P1) | CS03084 | Inconsistent index predicate text/dependency metadata (42P17) |
| New (#1631, SQ-K1) | CS03085 | Invalid per-column index key orders or directed primary-key metadata (42P17) |
| New | CS03086 | An INCLUDE list repeats a key or included column, or the index exceeds 32 key and included columns together. The repetition rule also applies to a key whose collation or encoding loses its original representation. |
| New | CS03087 | Invalid generation expression, including a subquery, aggregate or non-immutable array expression, or incompatible ALTER of a generated column. |
| New | CS03088 | An explicit write targets a generated column. Use DEFAULT or omit the target. |
| New | CS03089 | DROP EXPRESSION targets an ordinary column without IF EXISTS. |
| New | CS03090 | A virtual generated column uses a user-defined function, conversion or type, appears in an index key, predicate, INCLUDE, primary key, UNIQUE or foreign key, or is the target of DROP EXPRESSION. |
| COHSQLP001 | CS03101 | Schema/constraints |
| COHSQLP002 | CS03102 | Schema/constraints |
| COHSQLP003 | CS03103 | Schema/constraints |
| COHSQLP004 | CS03104 | Retired (#1778): every schema apply uses joint publication and CS03402/CS03403 |
| COHSQLP005 | CS03105 | The typed schema would adopt an index with SQL INCLUDE columns, or another compiled-schema policy refuses the change, including explicit apply of an earlier first-applied declaration with non-Safe steps, dropped-table/column re-creation or existing-data validation; rollback ignores destructive opt-in; non-literal compiled DEFAULT (imperative apply and script generation; Build phase 3 leads its message with CS03101) (#1779, #1788) |
| New (#1447, SQ-A3) | CS03402 | Joint preparation/space admission failed or unpublished target/route discarded; old schema retained, unsafe-storage latches still apply |
| New (#1447, SQ-A3 fix) | CS03403 | Joint publication commit unconfirmed; recovery determines old/new schema |
| New (#1447, SQ-A3 fix) | CS03404 | Session relation creation or table rename names an unpublished table reserved by a pending joint plan |
| New (#1779, SQ-A7) | CS03405 | Build holds an earlier first-applied schema whose reversal is non-Safe, re-creates a dropped table/column or validates existing data; stored schema stays online, Degraded, with hashes and refused steps |
| New | CS03406 | SET CONSTRAINTS DEFERRED names a nondeferrable constraint (42809) |
| COHSQLS001 | CS03201 | Schema/constraints |
| COHSQLS002 | CS03202 | Schema/constraints |
| COHSQLS003 | CS03203 | Schema/constraints |
| COHSQLS004 | CS03204 | Schema/constraints |
| COHSQLS005 | CS03205 | Schema/constraints |
| COHSQLD001 | CS03301 | Invalid SQL definition, including recursive calls, incompatible volatility or a result incompatible with a declared array or set result |
| COHSQLD002 | CS03302 | A dependent object blocks DROP or ALTER, including a query in a SQL function or a function or domain used in stored generation (2BP01) |
| COHSQLD003 | CS03303 | Schema/constraints |
| New | CS03304 | CREATE OR REPLACE FUNCTION changes the existing return type or declared output shape (42P13) |
| New | CS03305 | Replacement renames an existing input parameter (42P13) |
| New | CS03306 | Replacement changes an input type within the same storage signature |
| New | CS03307 | An IMMUTABLE function has a scalar query body or reads a table, view or system relation in a set-returning body |
| New | CS03308 | Replacing a function would change partial-index membership for a live row |
| COHSQLC001 | CS03401 | Schema/constraints |
| COHSQLT001 | CS04001 | Transactions/locking |
| COHSQLT002 | CS04002 | Transactions/locking |
| COHSQLT003 | CS04003 | Transactions/locking |
| COHSQLT004 | CS04004 | Transactions/locking |
| COHSQLT005 | CS04005 | Transactions/locking |
| COHSQLT006 | CS04006 | Transactions/locking |
| COHSQLE021 | CS04021 | Transactions/locking |
| COHSQLE044 | CS04044 | Transactions/locking — lock timeout, including sequence DDL waiting for a definition lease |
| COHSQLE064 | CS04064 | Transactions/locking — serialization failure, including a concurrently changed MERGE target under Snapshot (#1715) or a changed locking SELECT target at either supported isolation level (40001) |
| New (w11 review) | CS04065 | Transactions/locking — hard deadlock (`40P01`) |
| New (#1716) | CS04066 | Transactions/locking — TRUNCATE inside an explicit transaction (25001) |
| New (#1717) | CS04067 | Transactions/locking — dropped or replaced sequence incarnation, or live referential default requires an unplanned sequence grant (40001) |
| New (#1717, SQ-S2) | CS04068 | Transactions/session state — currval is undefined for this sequence in this session (55000) |
| New (#1717, SQ-S2) | CS04069 | Transactions/session state — lastval is undefined or its sequence was dropped (55000) |
| New (#1717, SQ-S2 fix) | CS04070 | Transactions/session state — DISCARD ALL inside an explicit transaction (25001) |
| New (#1012, SQ-I1) | CS04071 | SET TRANSACTION outside a transaction block: Warning with successful no-op (25000) |
| New (#1012, SQ-I1) | CS04072 | SET TRANSACTION after the first data statement or during an operation (25001) |
| New (#1012, SQ-I1) | CS04073 | SERIALIZABLE text transaction isolation is unsupported (0A000) |
| New (#1726, XT-4) | CS04074 | SET TRANSACTION inside an active named savepoint (25001) |
| New (#1724, SQ-C1) | CS04075 | COPY inside an explicit transaction (25001, Cohesion policy) |
| New | CS04076 | SET CONSTRAINTS runs outside a transaction block and returns a warning (25P01) |
| New | CS04077 | NOWAIT could not acquire a requested table intent or row lock (55P03) |
| New | CS04078 | A locking SELECT would exceed 10,000 distinct physical row keys (54000) |
| COHSQLE004 | CS05004 | Statement parsing, planning or execution needs more execution stack than the executing thread has left; the statement fails and the session stays open (SQLSTATE 54001) |
| COHSQLE007 | CS05007 | Execution/budgets |
| COHSQLE013 | CS05013 | Execution/budgets, including an aggregate in a DEFAULT or excess column names in a table function or VALUES alias list |
| COHSQLE017 | CS05017 | Execution/budgets |
| COHSQLE032 | CS05032 | Execution/budgets |
| COHSQLE036 | CS05036 | Repeated target modification by ON CONFLICT or MERGE |
| COHSQLE040 | CS05040 | Execution/budgets |
| COHSQLE042 | CS05042 | An execution limit is exceeded, including an 8,092-byte catalog definition or script receipt limit or a 1,024-byte encoded index payload limit per row version (54000) |
| COHSQLE043 | CS05043 | Execution/budgets |
| COHSQLE045 | CS05045 | Execution/budgets |
| COHSQLE057 | CS05057 | Execution/budgets, including an aggregate in a CHECK |
| COHSQLE060 | CS05060 | Execution/budgets |
| COHSQLE067 | CS05067 | Execution/budgets — retained statement memory, including recursive working/intermediate ranges, shared CTE buffers and DISTINCT state (#1719), grouping-set state, index-build chunk workspace (CREATE [UNIQUE] INDEX, UNIQUE/PRIMARY KEY constraints and migration/rollback rebuilds; #1808), rewrite/backfill chunks and plain DELETE CASCADE closures (about 840 B per two-column row; default 64 MiB caps the closure at about 79,900 rows; the 100,000-row chain needs about 84 MB and a larger StatementMemoryBudget); plain SELECT join buffers, matches, groups, aggregate inputs, sorting/top-N, output/DISTINCT, retained results, relation/subquery caches, LATERAL loop frames, retained inner rows and joined output, and set state share the grant; SQL spilled-result reader workspace, retained decoded rows and decoding overlap share the result grant; application-produced binary rows/keys and an undeliverable first reader refuse spilling and a session caps undisposed spilled client results at eight; CTAS admits kept rows, independent of capacity (#1776, #1762); plain hash aggregation/DISTINCT spill eligibility, key/record codec limits, an over-budget single group and eight-level repartition exhaustion retain this code; hash joins retain it for ineligible or oversized build records, decoded records that cannot fit G/4, insufficient minimum working sets, and reservations that optional arenas cannot satisfy (#1789) |
| New (#1714) | CS05068 | Execution/budgets — UPDATE target matched by multiple source associations (before writes) |
| New (#1525, SQ-J1) | CS05069 | Execution/budgets — direct RIGHT, FULL or parenthesized joined DML source would require a different target-outer execution tree |
| New (#1525, SQ-J2) | CS05070 | Execution/capabilities — FULL JOIN lacks a safe mandatory hash equality or has an unproven ON evaluation |
| New (#1715, SQ-M1) | CS05071 | Action planning — MERGE WHEN follows an unconditional clause of the same match kind |
| New (#1720, SQ-H1) | CS05072 | Execution/placement — FILTER on a non-aggregate call (42809) |
| New (#1720, SQ-H1) | CS05073 | Execution/placement — same-scope aggregate in FILTER (42803) |
| New (#1720, SQ-H2) | CS05074 | Execution/placement — GROUPING outside grouped output, or in grouping/aggregate inputs (42803) |
| New (#1720, SQ-H2) | CS05075 | Execution/expansion — more than 4096 grouping sets before DISTINCT (54001) |
| New (#1526, SQ-W1) | CS05076 | Window function placement or missing OVER (42P20) |
| New (#1526, SQ-W1) | CS05077 | Nested window function (42P20) |
| New (#1526, SQ-W1) | CS05078 | Non-positive NTILE bucket count (22014) |
| New (#1526, SQ-W1) | CS05079 | Window state exceeds statement memory grant (54000) |
| New (#1526, SQ-W2) | CS05080 | Invalid frame boundary categories (42P20) |
| New (#1526, SQ-W2) | CS05081 | Row variable, aggregate or window in frame offset (42P20) |
| New (#1526, SQ-W2) | CS05082 | Nonpositive NTH_VALUE index (22016) |
| New (#1526, SQ-W2) | CS05083 | OVER on a scalar function (42809) |
| New (#1526, SQ-W2 fixes) | CS05084 | Window frame recomputation exceeds 1,000,000 candidate input visits per statement (54000) |
| New (#1723, SQ-F2) | CS05085 | Execution — conflicting replacement of one column through referential actions (27000) |
| New (#1526, SQ-W3) | CS05086 | Offset RANGE requires exactly one ORDER BY key (42P20) |
| New (#1526, SQ-W3) | CS05087 | GROUPS requires ORDER BY (42P20) |
| New (#1526, SQ-W3) | CS05088 | NULL treatment on a function other than LAG/LEAD/FIRST_VALUE/LAST_VALUE/NTH_VALUE (42601) |
| New (#1719, SQ-R2 reader fix) | CS05090 | Execution/internal invariant — a CTE opens more readers than its plan counted (XX000) |
| New (#1630, SQ-P1) | CS05091 | Prohibited expression or non-immutable function in a partial-index predicate (42P17) |
| New (#1630, SQ-P2) | CS05092 | Non-row-local ON CONFLICT inference predicate |
| New (#1722) | CS05093 | SQL/JSON result cardinality or scalar-kind violation, invalid arithmetic or subscript operand, or item method operand that cannot be converted (22033/22034/22036/22038/2203B) |
| New (#1722) | CS05094 | SQL/JSON path size, statement work, transient result memory, JSONB operator work or memory, array operation work, or per-value JSONB normalization budget exceeded (54000) |
| New (#1724, SQ-C1) | CS05095 | A streaming COPY consumer was given another statement kind |
| New (#1724) | CS05096 | COPY TO requires the `sql.outbound-window` capability and consumer API |
| New (#1792, SQ-J3 fix) | CS05097 | Syntactic or expanded target list exceeds 1,664 entries (54011); reports limit and attempted count |
| New | CS05098 | Deferred foreign-key checks and their rollback records exceed the transaction memory budget |
| New | CS05099 | The deterministic work charge for one regular-expression evaluation exceeds its limit |
| New | CS05100 | Expression-only TSVECTOR or TSQUERY in a declaration, array or JSON constructor, or collection aggregate (0A000) |
| New | CS05101 | Unknown text search configuration (42704) |
| New | CS05102 | Nonconstant text search configuration (0A000) |
| New | CS05103 | FULLTEXT requires 1 to 32 distinct character columns. Array, JSONB and enum keys are invalid (42804) |
| New | CS05104 | Malformed text vector or query (42601) |
| New | CS05105 | Invalid phrase distance or rank weight (22023) |
| New | CS05106 | Text vector, query or operand exceeds its representation limit (54000) |
| New | CS05107 | Text query nesting exceeds 4,096 (54001) |
| New | CS05108 | Rank weight array has fewer than four entries (2202E) |
| New | CS05109 | Rank weight array contains NULL (22004) |
| New | CS05110 | Indexed term exceeds 1,024 UTF-8 bytes (54000) |
| COHSQLE041 | CS06041 | A SQL storage or durability operation fails, including when the database record-space marker differs from the supported format 47. The marker check precedes any file write |
| COHSQLE058 | CS06058 | Storage/durability |

SQLSTATE meanings remain those in [the SQL dialect](../../Assimalign.Cohesion.Database.Sql.Language/docs/DIALECT.md); the Cohesion identities changed, not ISO/PostgreSQL SQLSTATE values.

## Documents migration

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

| Previous code | Code | Category |
|---|---|---|
| OQL0001 | CD00001 | Language/syntax |
| OQL0002 | CD00002 | Language/syntax |
| OQL0003 | CD00003 | Language/syntax |
| OQL0004 | CD00004 | Language/syntax |
| OQL0005 | CD00005 | Language/syntax |
| OQL0006 | CD00006 | Language/syntax |
| OQL0007 | CD00007 | Language/syntax |
| OQL0008 | CD00008 | Language/syntax |
| OQL0009 | CD00009 | Language/syntax |
| OQL0010 | CD00010 | Language/syntax |
| New (#1729, OQ-G1) | CD00011 | Language/syntax — ALL/DISTINCT on a scalar or star call |
| New (#1729, OQ-G2) | CD00012 | Language/syntax — GROUP AS without preceding GROUP BY terms |
| New (#1730) | CD00013 | Language/syntax — NULLS without FIRST or LAST |
| New (#1731, OQ-Q1) | CD00014 | Language/syntax — IN subquery requires SELECT RAW or SELECT VALUE (direct SELECT or compound, including a parenthesized first operand) |
| New (#1731, OQ-Q2) | CD00015 | Language/syntax — derived FROM subquery has no alias |
| Retired (#1767) | CD00016 | Reserved — former JOIN/NEST statement-wide explicit-alias requirement |
| COHDOC002 | CD01002 | Binding/names |
| COHDOC003 | CD01003 | Binding/names |
| COHDOC005 | CD01005 | Binding/names |
| COHDOC009 | CD01009 | Binding/names |
| COHDOC014 | CD01014 | Binding/names |
| COHDOC017 | CD01017 | Binding/names |
| COHDOC023 | CD01023 | Binding/names |
| New (#1804, OQ-M1) | CD01039 | Binding/names — direct MERGE AST has an invalid source, form or action shape |
| COHDOC025 | CD01025 | Binding/names |
| New (#1727) | CD01026 | Binding/names — empty RETURNING output name in a directly constructed AST |
| New (#1728) | CD01027 | Binding/names — empty comprehension variable in a directly constructed AST |
| New (#1530, OQ-I2) | CD01028 | Binding/names — array index projection or WHEN path is not rooted in its element variable |
| New (#1729, OQ-G1) | CD01029 | Binding/names — invalid aggregate quantifier or target in a directly constructed call AST |
| New (#1729, OQ-G2) | CD01030 | Binding/names — invalid grouping alias declaration, shape or collision with FROM/UNNEST |
| New (#1729, OQ-G2) | CD01031 | Binding/names — GROUP AS referenced in an aggregate's row input |
| New (#1730) | CD01032 | Binding/names — invalid null placement in a direct ordering AST |
| New (#1731, OQ-Q2) | CD01033 | Binding/names — FROM expression has no explicit alias or implicit field name |
| New (#1731, OQ-Q2) | CD01034 | Binding/names — unbound variable in a FROM expression without an input-row scope |
| New (#1732) | CD01035 | Binding/names — unbound/self/forward key source reference or ambiguous/invalid joined META receiver |
| New (#1804, OQ-M1) | CD01040 | Binding/names — MERGE references the unavailable ON KEY target, an unnamed AST root or an invalid metadata receiver |
| New (#1805, OQ-W1) | CD01041 | Binding/names — empty or duplicate WINDOW name |
| New (#1805, OQ-W1) | CD01042 | Binding/names — unknown, self or forward window reference |
| New (#1805, OQ-W1) | CD01043 | Binding/names — copied window overrides PARTITION/ORDER BY or direct OVER has neither/both a name and specification |
| New (#1805, OQ-W1) | CD01044 | Binding/names — window in an invalid position or a window-only function without OVER |
| New (#1805, OQ-W1) | CD01045 | Binding/names — window nested in another window's argument or key |
| New (#1804, OQ-M2) | CD01046 | Binding/names — multiple MERGE UPDATE or DELETE actions select the same target document |
| New (#1805, OQ-W2) | CD01047 | The window frame start and end categories cannot form a frame |
| New (#1805, OQ-W2) | CD01048 | An explicit window frame has no ORDER BY after named windows are resolved |
| New (#1805, OQ-W2) | CD01049 | The invoked function does not accept an explicit window frame |
| New (#1805, OQ-W2) | CD01050 | FROM FIRST or FROM LAST is applied to a function other than NTH_VALUE |
| New (#1805, OQ-W2) | CD01051 | RESPECT NULLS or IGNORE NULLS is applied to a function other than FIRST_VALUE, LAST_VALUE, NTH_VALUE, LAG or LEAD |
| New (#1805, OQ-W2) | CD01052 | OVER is applied to a known scalar function |
| New (#1805, OQ-W2) | CD01053 | A parenthesized specification copies a named window that carries a frame |
| New (#1805) | CD01054 | An offset RANGE frame resolves to more than one ORDER BY term |
| New (#1805) | CD01055 | A RANGE offset is not a nonnegative numeric literal exactly representable as Decimal |
| New (#1805) | CD01056 | A GROUPS offset is not a nonnegative Int64 integer literal |
| New (#1805) | CD01057 | EXCLUDE appears without an explicit window frame |
| New | CD01058 | SEARCH needs a visible full-text index covering the requested paths and matching the optional index name |
| New | CD01059 | SEARCH requires a collection source alias or its path in a supported filter |
| New | CD01060 | SEARCH_SCORE requires a matching SEARCH in this query block and a projection or ordering context |
| New (#1767) | CD01036 | Binding/names — VALUES references its destination binding without a source row or local declaration |
| New (#1803, OQ-S1) | CD01037 | Binding/names — ORDER BY over an all-RAW/VALUE compound has no named result members |
| New (#1803, OQ-S1) | CD01038 | Binding/names — compound ORDER BY uses an unbound result member, source metadata or star |
| COHDOC006 | CD02006 | Values/types |
| COHDOC007 | CD02007 | Values/types |
| COHDOC008 | CD02008 | Values/types |
| COHDOC013 | CD02013 | Values/types |
| COHDOC016 | CD02016 | Values/types |
| COHDOC018 | CD02018 | Values/types |
| COHDOC019 | CD02019 | Values/types |
| COHDOC021 | CD02021 | Values/types |
| COHDOC026 | CD02026 | Index key or full-text term including any field tag exceeds 1,024 bytes |
| New (#1530, OQ-I2) | CD02027 | Values/types — array index WHEN constant is not a supported scalar literal |
| New (#1732) | CD02028 | Values/types — JOIN/NEST key is neither a string, NULL nor MISSING (arrays unsupported) |
| New | CD02029 | Invalid search argument or option object for SEARCH or USING FTS |
| New | CD02030 | Invalid query string, unsupported operator, positional query limit or prefix expansion limit |
| New | CD02031 | Analyzed document vector exceeds the full-text payload limit |
| COHDOC010 | CD03010 | Schema/constraints |
| COHDOC011 | CD03011 | Schema/constraints |
| COHDOC012 | CD03012 | Schema/constraints |
| COHDOC020 | CD03020 | Schema/constraints |
| COHDOC022 | CD03022 | Schema/constraints |
| COHDOC024 | CD03024 | Schema/constraints |
| New (#1530) | CD03025 | Schema/constraints — multiple array keys, UNIQUE array index, or INCLUDE MISSING with a leading array key |
| New (#1530) | CD03026 | Schema/constraints — encoded index definition exceeds the 8,092-byte catalog record limit; refused before posting extraction or tree creation |
| New (#1530, OQ-I2) | CD03027 | Schema/constraints — array key source, projection or WHEN is outside the restricted expression grammar |
| New (#1530, OQ-I2) | CD03028 | Schema/constraints — array index WHEN exceeds 32 levels or 128 predicate nodes |
| New | CD03029 | USING FTS conflicts with UNIQUE, DISTINCT ARRAY, INCLUDE MISSING or WHERE |
| New | CD03030 | Unknown full-text analyzer |
| COHDOC004 | CD04004 | Transactions/locking |
| COHDBD001 | CD04101 | Transactions/locking |
| COHDOC001 | CD05001 | Execution/budgets |
| COHDOC015 | CD05015 | Execution/budgets — constructor, SELECT projection or result formatter depth, including its row wrapper (#1731) |
| COHDBD002 | CD06102 | Storage/durability |
| COHDBD003 | CD06103 | Storage/durability |
| COHDBD004 | CD06104 | Storage/durability |
| COHDBD005 | CD06105 | Storage/durability |

## Graph migration

GQL path modes (#1733) retain the existing identities: malformed mode values or INSERT modes in
hand-built ASTs use CG05001; text repetition bounds above 64 use CG00005; a visited qualifying
65th hop or physical-work exhaustion uses CG05004; retained-memory exhaustion uses CG05020.
Selector execution (#1734) reuses these conditions for endpoint search, retained history states,
identity comparisons and selected output. Shortest quotas stop before longer paths; unresolved
ANY identity prefixes or exhaustive ALL WALK beyond 64 hops refuse with CG05004.
Nested explicit modes/selectors and unselected unbounded WALK use CK00001. Selected unbounded WALK and inline predicates execute within these search budgets (#1734). BEGIN [TRANSACTION] (#1725) shares START TRANSACTION's
transaction-state diagnostics; it allocates no new identity. These changes add no disk or wire format.

| Previous code | Code | Category |
|---|---|---|
| GQL0001 | CG00001 | Language/syntax |
| GQL0002 | CG00002 | Language/syntax, including a CALL body ending in WITH or having neither a write nor a final RETURN |
| GQL0003 | CG00003 | Language/syntax |
| GQL0004 | CG00004 | Language/syntax |
| GQL0005 | CG00005 | Language/syntax |
| GQL0006 | CG00006 | Language/syntax |
| GQL0007 | CG00007 | Language/syntax |
| GQL0008 | CG00008 | Language/syntax |
| GQL0009 | CG00009 | Language/syntax |
| GQL0010 | CG00010 | Language/syntax |
| New (#1734) | CG00011 | Language/syntax — SHORTEST selector requires a positive Int64 literal count |
| New (#1736, GQ-C1 fixes) | CG00012 | Language/syntax — list slice omits both bounds; rejected during planning |
| New (#1537, GQ-E1) | CG00013 | Language/syntax — EXISTS omits its nonempty braced pattern |
| New (#1736, GQ-C3) | CG00014 | Language — pattern comprehension requires a nonempty path and projection |
| New (#1737, GQ-Q1) | CG00015 | A composite operation is missing its query operand |
| New (#1737, GQ-Q1) | CG00016 | UNION and UNION ALL are mixed within one composite tree |
| COHDBG002 | CG01002 | Binding/names |
| COHDBG010 | CG01010 | Binding/names |
| COHDBG011 | CG01011 | Binding/names |
| COHDBG014 | CG01014 | Binding/names |
| COHDBG015 | CG01015 | Binding/names |
| New (#1734) | CG01016 | Binding/names — path search prefilter references a binding introduced by a peer path in the same MATCH, with or without an explicit selector |
| New (#1736, GQ-C1) | CG01017 | Binding/names — missing/empty comprehension iterator declaration in a hand-built AST |
| New (#1736, GQ-C2) | CG01018 | Binding/names — missing reduce/list-predicate declaration or identical accumulator and iterator names |
| New (#1537, GQ-E1) | CG01019 | Binding/names — outer binding has a proven incompatible correlated pattern kind |
| New (#1737, GQ-Q1) | CG01020 | Composite operand column names, order or count differ |
| New (#1738, GQ-D1) | CG01021 | Binding/names — named index or constraint to drop is absent |
| New (#1738, GQ-D2) | CG01022 | Binding/names — schema property references a variable other than its FOR declaration |
| New (#1249, #1738, GQ-D3) | CG01023 | Warning — statically named entity property is unknown database-wide in a read-only statement |
| New (#1807, GQ-N1) | CG01024 | Binding/names — a CALL result shadows an outer binding, including imported names and star expansion |
| New (#1807, GQ-N2) | CG01025 | Warning — OPTIONAL modifies a unit CALL, which already preserves each incoming row |
| COHDBG009 | CG02009 | Values/types |
| COHDBG013 | CG02013 | Values/types |
| New (#1736, GQ-C1) | CG02014 | Values/types — invalid list-operation source or numeric slice-bound kind/range |
| New (#1736, GQ-C2) | CG02015 | Values/types — reduce or list predicate source is neither list nor NULL |
| New (#1537, GQ-E1) | CG02016 | Values/types — runtime correlated argument has an incompatible entity kind |
| New (#1737, GQ-Q1) | CG02017 | Composite operand result shapes are incompatible |
| COHDBG003 | CG03003 | Schema/constraints, including inspecting, updating, matching or returning an entity deleted earlier in a statement with a writing CALL |
| New (#1735, GQ-M2) | CG03004 | Constraints — MERGE equality is null, non-finite or non-scalar |
| New (#1735, GQ-M2) | CG03005 | Constraints — bound MERGE node is null, absent or incompatible with its node pattern |
| New (#1735, GQ-M2 fixes) | CG03006 | Constraints — repeated or already-bound MERGE node has labels or properties |
| New (#1735, GQ-M2 fixes) | CG03007 | Constraints — MERGE relationship variable is already declared before the clause |
| New (#1738, GQ-D1) | CG03008 | Schema — database-wide index/constraint name is already used |
| New (#1738, GQ-D1) | CG03009 | Constraints — duplicate constraint kind or incompatible property type rule |
| New (#1738, GQ-D1; #1806, GQ-T1) | CG03010 | Constraints — existing data violates a new named constraint, a proposed graph type, or the requirements for closing the current type |
| New (#1806, GQ-T1) | CG03011 | Schema — graph-type declaration or ADD/ALTER/DROP element name is invalid, an edge references an absent node type, identifying and implied labels overlap, or a request closes an absent type |
| New (#1806, GQ-T1) | CG03012 | Constraints — a node write omits an implied label required by its node type |
| New (#1806, GQ-T2) | CG03013 | Constraints — a relationship or endpoint-label write violates its edge type's source/target node-type membership |
| New (#1806) | CG03014 | Constraints — a data write under a CLOSED graph type requires a new token, leaves a node without a matching node type, or leaves an undeclared label, relationship type or property on an element |
| COHDBG007 | CG04007 | Transactions/locking |
| COHDBG022 | CG04022 | Transactions/locking |
| COHDBG023 | CG04023 | Transactions/locking |
| New (#1735, GQ-M1) | CG04024 | Transactions/locking — retryable stale Snapshot MERGE pattern decision |
| New (#1738, GQ-D2) | CG04025 | Transactions — schema DDL inside an explicit transaction (Cohesion policy) |
| COHDBG001 | CG05001 | Execution/budgets |
| COHDBG004 | CG05004 | Execution/budgets — physical work or qualifying 65th hop, including selector search |
| COHDBG008 | CG05008 | Statement parsing, planning or execution needs more execution stack than the executing thread has left; the statement fails and the session stays open |
| COHDBG020 | CG05020 | Execution/budgets — retained statement memory, including selector history and output |
| New (#1536) | CG05022 | Execution — selected shortest-path record is absent while reconstruction's operation remains active |
| New (#1735, GQ-M1) | CG05023 | Execution — invalid bound MERGE pattern lock identity |
| New (#1736, GQ-C1) | CG05024 | Execution — aggregate inside a list comprehension predicate or projection |
| New (#1736, GQ-C2) | CG05025 | Execution — malformed reduce/list-predicate body or aggregate inside that body |
| New (#1736, GQ-C2) | CG05026 | Planning — reduce shape/type analysis exceeds 65,536 visited nodes or closure steps |
| New (#1537, GQ-E1) | CG05027 | Execution — malformed or missing correlated subplan or missing argument |
| New (#1736, GQ-C3) | CG05028 | Execution — malformed pattern comprehension, aggregate projection, or missing collection plan |
| New (#1737, GQ-Q1) | CG05029 | A composite query contains a modifying operand |
| New (#1737, GQ-Q1) | CG05030 | UNION duplicate-elimination state exceeds the statement memory budget |
| New (#1737, GQ-Q1 fixes) | CG05031 | Internal statement lookup unexpectedly lacks its key; original cause is retained |
| New (#1737, GQ-Q2) | CG05032 | EXCEPT or INTERSECT retained frames/rows/hash state exceeds the statement memory budget |
| New (#1807, GQ-N2) | CG05033 | A composite operand contains a writing CALL, or a CALL body combines a composite query with a write |
| COHDBG006 | CG06006 | Storage/durability |
| COHDBG012 | CG06012 | Storage/durability |
| COHDBG017 | CG06017 | Storage/durability |
| COHDBG018 | CG06018 | Storage/durability |
| New (#1738, GQ-D1; #1806, GQ-T1) | CG06019 | Format — the graph catalog record version differs from 6. Recreate the database. The engine has no legacy reader |
| COHDBG005 | CG07005 | Protocol/transport |
| COHDBG016 | CG07016 | Protocol/transport |
| COHDBG021 | CG08021 | Configuration |
| COHDBG019 | CG09019 | Lifecycle |

## Blob migration

| Previous code | Code | Category |
|---|---|---|
| COHDBB007 | CB02007 | Values/types |
| COHDBB001 | CB04001 | Transactions/locking |
| COHDBB002 | CB06002 | Storage/durability |
| COHDBB003 | CB06003 | Storage/durability |
| COHDBB004 | CB06004 | Storage/durability |
| COHDBB005 | CB06005 | Storage/durability |
| COHDBB006 | CB06006 | Storage/durability |

| Code | Condition | Client behavior |
|---|---|---|
| CB07001 | The Blob connection did not negotiate `blob.container-list` | `GetContainersAsync` raises `BlobClientException` with `ExecutionFailure` before sending the request. The connection remains usable. |

## KeyValuePair migration

| Previous code | Code | Category |
|---|---|---|
| COHKV001 | CV00001 | Language/syntax |
| COHKV003 | CV00003 | Language/syntax |
| COHKV004 | CV00004 | Language/syntax |
| COHKV005 | CV00005 | Language/syntax |
| COHKV006 | CV00006 | Language/syntax |
| COHKV007 | CV00007 | Language/syntax |
| COHKV008 | CV00008 | Language/syntax |
| COHKV009 | CV00009 | Language/syntax |
| COHKV010 | CV00010 | Language/syntax |
| COHKV011 | CV00011 | Language/syntax |
| COHKV016 | CV00016 | Language/syntax |
| COHKV018 | CV00018 | Language/syntax |
| COHKV017 | CV01017 | Binding/names |
| COHKV012 | CV02012 | Values/types |
| COHKV013 | CV02013 | Values/types |
| COHKV014 | CV02014 | Values/types |
| COHKV015 | CV02015 | Values/types |
| COHKV002 | CV03002 | Schema/constraints |
| COHKV019 | CV04019 | Transactions/locking |
| COHDBK001 | CV04101 | Transactions/locking |
| COHDBK002 | CV06102 | Storage/durability |
| COHDBK004 | CV06104 | Storage/durability |
| COHDBK005 | CV06105 | Storage/durability |
| COHDBK006 | CV06106 | Storage/durability |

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
| CK04009 | Partial undo or failed statement memory compensation is running or incomplete, or a statement/control/end prevents control admission; retry its target or an earlier marker, or roll back the transaction (#1726) | — |
| CK04010 | An open write stream prevents undo marker creation, release or rollback-to (#1726) | — |
| CK04011 | A transaction has reached the supported limit of 65,535 open write streams (#1726) | — |
| CK04012 | Savepoint control requires an explicit transaction with an owned kernel binding (#1726) | — |
| CK04013 | The named savepoint does not exist in the current transaction (#1726) | — |
| CK04014 | Journal checkpoint admission wait canceled by a statement deadline, or refused while retaining metadata/gates (#1283) | 57014 |
| CK06004 | Interrupted creation/drop left an orphan directory | — |
| CK06005 | Physical data or catalog file set is absent | — |
| CK06006 | Write admission paused for a pending journal checkpoint; persistent failures retain the offline window (#1283) | — |
| CK07003 | Session operations overlap | — |
| CK07004 | Session is closed | — |
| CK07005 | SQL export has invalid request parameters, response ordering, payload size or terminal counters | — |
| CS06059 | Persisted SQL catalog metadata is malformed | XX001 |
| CS06060 | SQL catalog metadata format/version is unsupported | 0A000 |
| CS06062 | Recorded text analyzer or version is unavailable | 0A000 |
| CS06061 | Sequence catalog definition, reservation or ownership is malformed | XX001 |
| CS07001 | A full COPY window waited 30 seconds without delivery progress | — |
| CS07002 | A COPY acknowledgment is malformed, decreases, exceeds the frames sent or arrives out of order | — |
| CD04102 | Catalog snapshot conflict | — |
| CD04103 | Expected document version differs | — |
| CD04104 | No explicit document transaction is open for COMMIT or ROLLBACK (#1725) | — |
| CD04105 | OQL collection/index DDL inside an explicit transaction (#1725) | — |
| CD05016 | Result byte/frame limit exceeded | — |
| CD05018 | Retained SELECT sources/groups, window partitions/keys/frames/replay inputs/results, compound equality/multiset/sort/output state, ordered candidate buckets, key-lookup caches, aggregate state/values, DML pending buffers including MERGE actions, RETURNING results or index-build workspace exceed the statement memory budget (#1632, #1727, #1729, #1753, #1755, #1804, #1805, #1808) | — |
| CD05019 | Serialized RETURNING value exceeds 256 levels, including the named projection wrapper (#1727) | — |
| CD05020 | Shared work budget exhausted in subqueries, expression sources, key joins, MERGE probes, set operations or windows (#1731, #1732, #1804, #1805) | — |
| CD05021 | Statement planning, EXPLAIN or evaluation needs more execution stack than the executing thread has left; the statement fails and the session stays open (#1803) | — |
| CD05022 | Retired and reserved. OQ-M1 used this code for a planned MERGE awaiting execution support (#1804). | — |
| CD05023 | Multiple MERGE INSERT actions select the same destination key (#1804) | — |
| CD05024 | Replaying frames for registered aggregates or volatile aggregate arguments visits more than 1,000,000 members across the statement (#1805) | — |
| CD07001 | Session belongs to another database | — |
| CD07002 | Text transaction control requires the negotiated transaction-status capability (#1725) | — |
| CD09001 | Collection handle is stale | — |
| CB01001 | Container is absent | — |
| CB01002 | Blob is absent | — |
| CB03001 | Container already exists | — |
| CB03002 | Blob exists while overwrite is disabled | — |
| CB04002 | Catalog snapshot conflict | — |
| CB09001 | Container handle is stale | — |
| CB09002 | Engine cannot start the requested server | — |
| CV05001 | Put execution produced no outcome row | — |
| CV05002 | Executor request kind is unsupported | — |
| CV06107 | Entry-space format is unsupported | — |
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

## Planar operations

`Database.Spatial` owns `SpatialException.Code`. Models can translate its
`SpatialErrorCode` independently. `IsValid` reports a `GeometryValidity`
reason for invalid topology without throwing.

Geometry and geography remain unsupported in model columns and parameters.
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
