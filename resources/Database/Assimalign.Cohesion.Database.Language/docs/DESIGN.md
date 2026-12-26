# Assimalign.Cohesion.Database.Language — Design

The shared query-language substrate for database models. It owns model-neutral lexical tokens,
syntax-tree primitives, diagnostic production, and parser orchestration; SQL, OQL, GQL, and future model
languages own their vocabulary and grammar.

## Parse memory limit

`QueryParser` checks that `QueryParserOptions.ParseMemoryLimit` is positive. SQL, OQL and GQL
capture the value at construction and renew the allowance for each statement. The default is
64 MiB. The estimate covers the source copy, tree and working collections. SQL charges as its
grammar advances. OQL and GQL charge as they collect tokens, before building their trees.

The parsers share a byte counter and a UTF-16 string size estimate as source. Key-Value uses
the same counter with a fixed allowance for splitting and binding command words.

## Analyzer completion and statement diagnostics (#1267)

The synchronous parser waits on all analyzer tasks through a cancellation-aware blocking wait,
so incomplete analysis consumes no busy-spin CPU. The shared timeout cancels the analyzers and
ends the wait even if an analyzer ignores cancellation. Analyzers must not depend on the caller's
synchronization context. Faults and cancellation propagate to the parse caller rather than being
discarded. With no registered analyzers, Parse returns before creating an analyzer context,
CTS, timer or task list and ignores AnalyzerTimeout, including zero. After a timeout, a continuation
observes a late aggregate fault so it cannot become an unobserved task exception.
The non-virtual `QueryStatement.AddDiagnostic` rejects null. The mutable analyzer list and
non-virtual entry points are described by the #1264 audit below. `QueryAnalyzerContext` is a
sealed leaf constructed internally by the parser; its existing read-only `Statement` member and
analyzer behavior are unchanged. The parser owns analyzer orchestration; model grammar remains in protected cores.

## Statement diagnostics

Almost every statement has no diagnostic, and every request parses one, so a statement holds one
reference for them and makes no collection (#2272). `AddDiagnostic` puts each report in front of
the chain with a compare-and-swap, so analyzers report at once without a lock. A report never
changes, so a reader walks the chain it read while others add to it.

`Diagnostics` orders the chain by severity, then by source end, when somebody reads it, and keeps
that list on the newest report. A later report starts a new list. The list that was read stays as
it is and refuses an edit. `FirstError` answers what every engine asks before it runs a
statement, whether there is an error and which one comes first, and walks the chain without a
list.

## Parser and analyzer type-shape audit (#1264)

QueryParser remains an abstract base: SQL, OQL and GQL supply real grammar variants in
other shipped assemblies, so its constructor stays protected. Parse is non-virtual and
owns lexer construction, the chosen serialization policy and analyzer orchestration.
CreateLexer is private because profiles already determine lexing and leaves receive the
configured lexer. Protected abstract ParseCore also receives the borrowed source span.
Each model retains and stamps its root source text inside ParseCore, before analyzers run;
SQL now matches OQL and GQL, including empty and diagnostic-only statements. No completion
hook is needed on the public base.

`QueryExpression` stores the optional source location and text behind non-virtual getters.
Construction fixes the location. If the constructor receives null text, the parser can supply
it once through the protected `SetText` method. Any non-null text, including an empty string,
counts as the assignment. A second assignment throws `InvalidOperationException`.

Serialization is a constructor policy, defaulting to false to retain SQL and application
parser behavior. OQL and GQL opt in, moving their existing gate into the base and keeping
analysis inside that gate. The no-analyzer path still creates no analyzer context, CTS,
timer or task list. Null options now fail at construction through a framework guard.

QueryAnalyzer remains an abstract inverted seam implemented by applications. Its explicit
protected constructor permits those external leaves. Non-virtual AnalyzeAsync rejects a
null context before checking cancellation, then returns AnalyzeCoreAsync's task unchanged;
it adds no async wrapper or allocation. Pre-canceled calls never enter the protected
abstract core. Parser-owned dispatch calls the core through an internal member: every
registered analyzer starts even if a synchronous predecessor runs past the timer. The timeout
applies to the wait for their tasks; an analyzer that finishes past the timer does not fail
the parse when all tasks have completed. A zero timeout still checks cancellation before
dispatch. Asynchronous failures and late-fault observation remain in QueryParser. If a later
analyzer throws during startup, dispatch cancels earlier analyzers and observes their tasks,
then rethrows the original startup exception. A cancellation callback exception cannot
replace that failure.

QueryParserOptions stays a concrete, unsealed configuration base because the shipped
sealed SqlQueryParserOptions derives from it to add the SQL expression nesting limit.
It has no virtual members. The mutable analyzer registration list, five-second default
timeout and live configuration behavior remain unchanged; freezing or replacing that
surface is a separate API decision. No reflection, interface, diagnostic identity or
language grammar changes are needed.

## Left-arrow configuration (#1647)

`QueryLanguageProfile.RecognizeLeftArrow` projects into `TokenLexerOptions` and defaults to
false. SQL and OQL therefore tokenize `a<-1` as `a`, `<`, `-`, `1`; GQL explicitly enables the
option for incoming and left-or-right relationship patterns. This is configuration, not a
language-name check in the lexer. The right-arrow token is unchanged. PostgreSQL's local
`src/backend/parser/scan.l:861-932` stops operators at comment starts and splits trailing signs
from SQL operators. Accordingly `a<--1` in SQL/OQL contains `<` followed by comment `--1`,
leaving a missing comparison operand; it is not double negation. Shared token/offset tests and
each language's left-arrow conformance corpus pin these rules without a new diagnostic.

## Delimited identifiers (#1235)

The shared lexer consumes `"a""b"` as one QuotedIdentifier token, retaining the raw text and
source offsets. A doubled double quote is part of the identifier, and a lone quote closes it;
each model parser rejects an unterminated token, including one ending in an escaped quote.
SQL, OQL and GQL unescape the token to `a"b` at their identifier boundary. Their single-quoted
string handling remains separate. PostgreSQL behavior was consulted without copying code:
`C:/Source/repos/postgres/postgres/src/backend/parser/scan.l:794-799` consumes `xddouble`
inside a delimited identifier and appends one double quote.

`Diagnostic`, `DiagnosticSeverity` and `DiagnosticLocation` live in `Database.Types`
(owner, 2026-10-16; #1577), with their names and members unchanged. Language references
Types; model-neutral execution results can expose diagnostics without depending on Language.

## Parameter contract (#1102)

The lexer returns `@@` as a single punctuation token of kind `Parameter`
so SQL can recognize a match even in `v@@q`. Immediately after `<`, the first
`@` stands alone in `<@@q`. This leaves a complete `@q` parameter after
SQL inverse containment. A single `@q` always stays together in `v<@q`.

SQL, OQL and GQL share this contract. Sigils are presentation: `$name` and `@name`
refer to the same bare name. `@name` is a Cohesion extension in every language,
including GQL; it is not an ISO GQL or openCypher spelling.

1. A name is an identifier (a letter or `_`, then letters, digits or `_`) or ASCII digits
   only. `$`, `@`, `$1a` and `@1a` are syntax errors at the complete parameter span.
2. `$n` binds the key spelled by its digits, not an offset into a positional list.
   `$01` binds `01`, distinct from `1`. The request carries only a name-keyed map.
3. Matching is ordinal and case-sensitive. Each execution copies the caller's map
   once by enumeration into an ordinal dictionary; its comparer has no effect.
4. Caller keys may have one leading `$` or `@`, which is stripped. Two keys that
   normalize to the same bare name fail the request, even if unused. Other unused
   keys are ignored. A supplied null is bound; a missing key is unbound.
5. Every referenced parameter must be bound before any data row is read or written,
   including expressions over empty inputs and Boolean branches that would be skipped.
6. The ISO dynamic `?` and host `:name` forms are rejected in operand position with
   one syntax diagnostic naming `$name`, `@name` and `$1`. Its span is the `?` or
   the adjacent `:` plus name. A trailing stray `?` keeps the generic character error.
   GQL label/property-map colons and SQL `::` retain their existing meaning/diagnostics.
7. AST shapes stay unchanged: SQL keeps the sigil; OQL stores the bare name.
   Bindings normalize both. SQL grouping compares parameter names without a sigil.

| Language | Accepted parameter forms | Current implementation |
| --- | --- | --- |
| SQL | `$name`, `@name`, `$_x`, `$1`, `@1` | Parsing and execution under this contract |
| OQL | `$name`, `@name`, `$_x`, `$1`, `@1` | Parsing and execution under this contract |
| GQL | `$name`, `@name`, `$_x`, `$1`, `@1` | Parsing and scalar binding in property maps, WHERE and RETURN (#1138, #1141) |

SQL uses `CS00003`, OQL `CD00002` and GQL `CG00002` for unsupported forms.
`QueryDiagnostics.UnsupportedParameterForm` owns their shared message. SQL unbound
parameters carry `CS01020`, normalized-key collisions `CS01023`; OQL uses
`CD01005` and `CD01009` respectively, through `DatabaseException.Diagnostics`. GQL uses `CG05001` for unbound references and
`CG01014` for collisions; unsupported scalar values use `CG03003`.
The wire protocol is unchanged. PostgreSQL's scanner separately recognizes `$` plus
ASCII digits (`decdigit`, `src/backend/parser/scan.l:377`, `:398`) and rejects numeric-name
junk (`:415-420`, `:969-983`, local reference clone); Cohesion extends that grammar to named sigils and
uses the request map's exact digit spelling rather than PostgreSQL's positional array.

D15 remains open. The implemented default is the stateless, link-compiled internal
`ParameterBindings` source in `Database.Execution/shared/`, consumed explicitly by SQL,
Documents, Graph and their language parsers. It
adds no public bind API or visibility grant, and Execution still references only Types.

## Design intent

Each model declares one `QueryLanguageProfile`. The profile is the complete boundary between the
shared parser machinery and a model language: it supplies the lexer's keyword and function tables,
names the language used in diagnostics, and lists the clauses that model's parser accepts. A parser
therefore cannot silently inherit a flat, database-wide grammar.

## Why-this-not-that decisions

- **Language-specific clause names, not a shared enum.** SQL `JOIN`, OQL `FLATTEN`, and GQL `MATCH`
  are different vocabularies. Model packages publish constants for their own clause names, while
  the shared profile compares strings using the same case policy as its lexical tables.
- **One parser declaration, not parallel options.** `QueryParser.Profile` replaces the former
  lexer-options member. Lexer construction projects that profile through `ToLexerOptions()`, so
  lexical behavior and parser capabilities cannot be configured independently by accident.
- **One lookup per name, not a walk over the word lists.** A profile puts its keywords and function
  names into one dictionary when it is constructed, and `ToLexerOptions()` passes the profile on to
  the lexer, which asks it once for each unquoted name. A name in both lists is a keyword. The lexer
  used to compare a name with one word after the other, up to 261 of them in SQL. The SQL parser
  reads a statement about three times, so this was more than 80 % of the time a `SELECT` of eight
  columns took to parse. The dictionary is a plain one: a `FrozenDictionary` answered no faster for
  these words and took milliseconds longer to build at the start of a program. Options without a
  profile, and options whose words or case policy were changed after `ToLexerOptions()`, have only
  their lists, and the lexer compares the name with each word. `TokenLexerWordTests` pins that both
  ways give the same tokens.
- **Defensive profile snapshots.** Constructor arrays are copied and clauses are exposed through a
  read-only view. Registration code can safely reuse its source arrays without mutating a running
  parser's grammar surface.
- **One unsupported-clause diagnostic.** `QueryDiagnostics.UnsupportedClause` emits stable code
  `CK00001` and a shared message naming the rejected clause and model language. Conformance
  corpora can distinguish an intentionally unsupported capability from malformed syntax.
- **Parser-level gating.** Model parsers call `RequireClause` at the recognized clause boundary.
  The helper records the shared diagnostic and returns whether parsing may continue; the shared
  package does not attempt to understand any model's grammar.

## Keyword disposition and stray characters (#1101)

Every word a language recognizes has one of two dispositions: it parses inside a supported
clause, or it is rejected with exactly one `CK00001` at its own span whose message names the
construct. It is never bound as a name. A character no language uses is rejected with that
language's syntax code. The rules, shared by SQL, OQL and GQL:

- **One recognized-unsupported table per language.** Each language package keeps one static
  table, `SqlUnsupportedVocabulary`, `OqlUnsupportedVocabulary` or `GqlUnsupportedVocabulary`.
  Each entry pairs a spelling with the construct its diagnostic names and the position where
  the parser treats it as that construct. The tables are internal arrays in each package's
  `Internal` namespace (`src/Internal/`). Each language's test project reaches them through
  `InternalsVisibleTo`, and nothing else does. Later items extend the tables: shared-diagnostics
  adds function names, and oql-sqlpp-basis adds the ODMG words.
- **Recognized-but-unsupported words stay positional.** A word such as OQL `FETCH` or `MERGE`, or
  GQL `TRAIL` or `NODETACH`, is not added to the profile's keyword list. The lexer keeps it an
  identifier, so a field or variable of that name still parses. The table's position rule decides
  where the word starts a construct instead. Examples: the start of the statement, the token
  after an operand, or the token before a path pattern.
- **`CK00001` is for recognized constructs.** That covers a clause, a statement, a multi-word
  prefix such as GQL `ALL SHORTEST`, a quantified predicate, a label-expression operator, or an
  operator such as SQL `~~`. A statement whose first word is unsupported is one construct; the
  scan reports that word and nothing after it. A construct owns its modifiers and its operand:
  GQL `ALL TRAIL PATHS` and OQL `UNION ALL` are one construct each, and SQL skips the text of
  `WITHIN GROUP (...)` or a direct `LATERAL (...)` source in joined DML once it is reported.
  The skipped text adds no second diagnostic.
- **Each table has a corpus.** `SqlKeywordDispositionTests`, `OqlKeywordDispositionTests` and
  `GqlKeywordDispositionTests` enumerate the profile's keywords plus the table. They fail unless
  every word has a positive case inside a supported clause, or a case with exactly one
  `CK00001` naming its construct. For a table entry, that diagnostic must also name the
  construct the table records, so the table's construct cannot drift from the parser's message.
  A self-test proves that a word added without a case fails. So an item that adds a keyword or a
  table entry adds its corpus case in the same change.
- **Pins, and who flips them.** These stay `CK00001`, with no T1 item lifting them: GQL path
  modes, GQL shortest-path prefixes, GQL `MERGE`, GQL `NODETACH DELETE`, and OQL `MERGE`. #1101
  owns the OQL `MERGE` pin, so oql-upsert does not re-pin it. Each of these items depends on #1101
  and flips its own pins, corpus cases included, in its own change: oql-limit-offset (OQL `LIMIT`
  and `OFFSET`), oql-upsert (`UPSERT`), oql-arrays (`UNNEST` and quantified predicates, flipped by #1136), and
  gql-label-direction (label-expression operators and `IS`). gql-label-direction (#1139) has
  flipped its pins and added one: the GQL tilde edge, `UNDIRECTED EDGE`, stays `CK00001` until
  the graph engine stores undirected relationships.
- **An unclassified character is `TokenType.Unrecognized`.** Characters outside the lexer's
  fixed token classes stay raw tokens, never identifiers: `?`, `#`, `^`, `§`, a backtick,
  or a zero-width space. SQL interprets raw `#` as XOR and `^` as exponentiation. OQL and GQL retain their character refusals. A surrogate pair is one token.
  Only ASCII digits make a numeric
  literal, so a Unicode decimal digit outside a name, such as Arabic-Indic `٣` or fullwidth `１`,
  is `Unrecognized` too; `char.IsDigit` used to lex it as an integer that the engines could not
  convert. Inside a name such a digit stays part of the identifier. `Unrecognized` is appended
  after `Eof`, so every existing member keeps its value. Outside a recognized construct,
  each parser reports the character with its own
  syntax code at the character's span: `CS00003`, `CD00002` or `CG00002`. The message is
  `Unexpected character '<c>'`, or `U+<hex>` for an invisible or supplementary character. The
  statement then binds nothing. OQL and GQL stop before syntax parsing for these characters,
  except `?`: they defer its rejection until syntax parsing can distinguish an operand from a
  trailing stray character. Operand `?` gets `QueryDiagnostics.UnsupportedParameterForm`'s
  shared supported-form message; a trailing stray `?` gets the generic character message.
  SQL parses on so that it can still report its other errors, replacing the generic message
  for an operand `?`, then keeps only the command type. A stray character before the statement,
  such as an unstripped byte order mark, does not become its command, so it is the only error,
  as in OQL and GQL.
- **`--` stays a line comment in every language.** It is SQL's comment and ISO/IEC 39075's
  `<simple comment>`, so there is no per-language lexer switch. A Cypher arrow written with `--`
  directly after a GQL node's `)` or edge's `]` reads as a comment; the GQL parser reports it as
  `CG00008` (#1139) without any lexer change. Where the comment ends is the next section's rule.

## Line terminators and line comments (#1150)

One set of line terminators serves every language: line feed (LF, U+000A), carriage return
(CR, U+000D), next line (NEL, U+0085), line separator (LS, U+2028) and paragraph separator
(PS, U+2029). `TokenLexer.IsLineTerminator(char)` is that set. The lexer and
`TokenLexer.CountLineBreaks` read it from the same static field, and code outside the lexer that
needs the same boundary calls `IsLineTerminator` instead of keeping its own list.

- **A `--` comment ends before the first terminator.** The terminator is not part of the
  `Comment` token; it is skipped as whitespace, so CR LF needs no special case and the next line
  lexes as code. A comment with no terminator after it runs to the end of the input, as before.
  The comment used to end only at LF, so the text after a lone CR, NEL, LS or PS was comment
  text: `DELETE FROM t -- note<CR>WHERE id = 1` parsed as an unfiltered `DELETE` and removed
  every row, and #1068's trailing-token rule could not see it, because the swallowed text was
  part of the comment token rather than left over after the statement. PostgreSQL ends a `--`
  comment at CR or LF, and ISO/IEC 39075's `<simple comment>` grammar ends it at either; NEL, LS
  and PS complete the set C# uses for its own line terminators.
- **Vertical tab and form feed are not terminators.** U+000B and U+000C are whitespace between
  tokens but stay inside a comment, as in PostgreSQL and C#.
- **Strings, quoted identifiers and block comments are unaffected.** A literal or a `/* */`
  comment may span lines, so a terminator inside it ends nothing, and `--` inside a literal starts
  no comment. The escape spelling `\r` or `\n`, written as two characters, is text everywhere.
- **`//` is not a comment in any language.** The lexer reads `/` as the division operator, so
  `//` is two `Slash` tokens and each parser rejects it (GQL with `CG00002`). ISO/IEC 39075 also
  spells a `<simple comment>` with `//`; an item that adds that form needs a per-language lexer
  switch, because `//` must stay an error in SQL and OQL, and it ends the comment through the same
  scan and terminator set as `--`.
- **One line-numbering rule.** `TokenLexer.CountLineBreaks(ReadOnlySpan<char>)` counts each
  terminator as one line break, except that CR immediately followed by LF is one break together.
  OQL and GQL count diagnostic and expression lines with it, so a diagnostic on the token after
  `-- note<CR>` reports the next line, the same line the lexer started. SQL diagnostics locate by
  offset (`Sql.Language/docs/DESIGN.md`, "Positions are offsets"). A tool that maps those offsets
  to lines must break lines by the same rule, and a tool that cuts a script into statements must
  lex it with `TokenLexer` rather than scan for comments itself. Otherwise its lines disagree with
  the engines' diagnostics, or it cuts inside text an engine reads as a comment.
- **Consistency with #1101 and gql-label-direction (#1139).** Every terminator is whitespace to
  `char.IsWhiteSpace`, so outside a comment it separates tokens and is never `Unrecognized`; the
  stray-character rule is unchanged. The rule moves where a comment ends, never where it starts,
  so `CG00008` (#1139), keyed on a `--` comment beginning exactly where a node's `)` or an edge's
  `]` ends, holds whichever terminator ends the comment. Between #1150 and #1139,
  `(a)-->(b)` followed by any line terminator read as `(a)` plus a comment, so
  `MATCH (a:Person)-->(b:Person)<CR>DETACH DELETE a` deleted every Person; it now fails with
  `CG00008`, pinned at every terminator (`Graph.Language/docs/DESIGN.md`, "Label expressions and
  edge directions").
- **Tests.** `TokenLexerLineCommentTests` pins each terminator, CR LF, a comment at the end of
  the input, terminator escapes in literals and comments, and terminators inside string literals,
  quoted identifiers and block comments. Each language pins the boundary in its parser
  (`SqlLineCommentTests`, `OqlLineCommentTests`, `GqlLineCommentTests`), and
  `SqlStatementCompletenessTests` appends a comment plus leftover text at every terminator to
  every statement form. The SQL engine (`SqlLineCommentExecutionTests`, both session seams) and the
  wire (`SqlLineCommentWireTests`, `SqlDatabaseServer` and `Sql.Client`) show that `DELETE` and
  `UPDATE` with a `WHERE` after a comment change exactly one row.

## Non-goals

- No shared clause enum or universal grammar.
- No parser implementation for a particular database model.
- No reflection-based discovery or runtime registration of language profiles.

## Diagnostics carrier and executable functions (#1103)

Every `DatabaseException` carries at least one diagnostic. Each diagnostic must have a
nonblank code from the [error registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md).
`Diagnostics` is a read-only snapshot, ordered stably by start offset with unlocated entries
last. The diagnostic, severity and location types live in `Database.Types`.

SQL, OQL and GQL text factories, including `GraphPathsQueryRequest.FromGql`, retain their
first-error Message and carry every diagnostic on `DatabaseParseException`. A session rejects
the same parsed typed statement with the identical exception contract; no error AST executes.
The documented SQL/GQL parser-out-of-stack translations remain engine complexity failures.
Planner rejections carry stable codes and AST offsets where available; codes are separate from
the in-process message. The wire carries the same codes in structured diagnostic fields.

`QueryLanguageProfile.Functions` is the executable built-in set. Recognized non-executing
functions live in each language's unsupported vocabulary and report CK00001 at parse time.
The single function guard in each engine's execution-conformance suite requires live evidence
for every declared name and rejects evidence for undeclared names. OQL's
[temporary exemptions were removed by #1126](../../Assimalign.Cohesion.Database.Documents.Language/docs/DESIGN.md#function-declaration-and-diagnostic-delivery-1103).

## AOT posture

Profiles use copied arrays, a comparer-backed set, and direct construction. Lexer projection and
diagnostic creation require no reflection, dynamic code generation, or dependency-injection stack.
The recognized-unsupported tables are static arrays scanned by ordinary loops. The line-terminator
set is one static `SearchValues<char>` built from a literal, which needs no reflection or runtime
code generation.

## Error and construction conventions (#1470)

Exception messages and format templates are generated from `src/Properties/ErrorMessages.resx`;
format arguments use the current culture. Cancellation and abort templates used during normal
cleanup are cached before reuse. Error identities remain separate from message text where a
structured diagnostic carrier exists. Standard .NET guards retain their argument names and exception types.


## Debugger inspection (#1470)

Eligible concrete source types use private nested debugger views of reviewed public/protected
state; existing inherited display/proxy pairs are reused. See the shared
[debugger convention](../../Assimalign.Cohesion.Database/docs/CONVENTIONS.md#debugger-inspection).
Borrowed token spans and lazy statement diagnostics are omitted. The lexer view retains no ref-like instance; profile views expose already stored vocabulary metadata without enumeration.
Runtime APIs, methods, allocation budgets, persistent formats and wire behavior are unchanged.
