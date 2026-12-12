# Database.Types.Text design (#1626)

## Ownership and scope

Text is a concrete-first child root with sealed public leaves and a single shipped
dependency, Types. The area root references Text; no inverse edge exists. Text owns
its vocabulary and exception. Storage, model, hosting, language and plugin
registration dependencies are absent.

The dependency graph preserves independent consumption:

```mermaid
flowchart LR
    Root["Database root"] --> Text["Database.Types.Text"]
    Text --> Types["Database.Types"]
```

The fixed pipeline tokenizes, optionally removes canonical accents, folds case,
and for English removes stop words and applies Porter2. `simple` is the default.
Both analyzers preserve accents by default and assign weight D. Text parses and
renders queries, matches a vector and computes document-local ranks.
Database.Indexing stores postings and physical ranking counters. It evaluates queries over those postings
and ranks the matches, while BM25 and sorted bulk builds remain future work.
Custom analyzers and other languages are outside this project's scope.
`FoldAccents` removes every combining mark (`Mn`, `Mc`
and `Me`), including vowel signs: `काम` and `कम` both fold to `कम`.

## Determinism and analyzer identity

Words start with Unicode 17.0 `Lu`, `Ll`, `Lt`, `Lm`, `Lo`, `Nl` or `Nd`. Scalars
in `Mn`, `Mc`, `Me` or `Cf` continue an open word but never start one. Other
scalars separate words, including apostrophes. Adjacent letters and digits form
one token. There is no normalization before tokenization; marks remain in raw
tokens. Rune decoding refuses unpaired surrogates with `InvalidUnicode`.

Production tables come from checksum-pinned Unicode 17.0 `UnicodeData.txt`, the
same source and SHA-256 used by Types. Regenerate them with
`scripts/resources/Database/Generate-TextTokenizerData.ps1`. The generated header
cites Unicode License v3 in `docs/UNICODE_LICENSE.txt`; following Types' precedent,
that notice is currently not packed. Classification uses no runtime category tables.

Folding delegates to `Collation.CaseInsensitive.Normalize` or
`Collation.CaseAccentInsensitive.Normalize` (Types `src/Collation.cs:113-149`).
There is no culture-sensitive casing, runtime normalization, ICU or OS call.
Already-folded ASCII is an identity fast path; other casing uses Types. Exhaustive
ASCII tests run under en-US, tr-TR and el-GR. Lexemes sort by scalar order,
equivalent to UTF-8 byte order, including supplementary scalars.

Descriptors are plain values: exact case-sensitive name, any `int` version and
`FoldAccents` (default false). `Create(name, foldAccents)` selects the current
version (**1**); `Create(name, version, foldAccents)` represents every persisted
version, including zero and negatives. Resolution through `TextAnalyzer.Create`
refuses unknown names with `UnknownAnalyzer` and any unavailable version with
`AnalyzerVersionMismatch`, both as `TextException`. The caller owns persistence,
refusal and rebuilding; resolution never silently upgrades an identity.

Version 1 fingerprints are fixed rows in the tests. Future released-version rows
must remain unchanged; changed output requires a new version. Hashed inputs include
both oracle corpora, all 127 stop words, digit-bearing tokens, a 1,001-byte word and
mark-bearing words. Exact-set tests compare REL_17_11's `english.stop`. Exhaustive
hashes cover the classification bitmap (0 separator, 1 word start, 2 continuation)
and both Types normalization operations for every scalar in either token class.
Normalization hashes append the little-endian scalar, normalized UTF-8 and a zero
delimiter. These detect changes beyond the finite analysis corpus.

| Name | Version | Accent folding | SHA-256 |
|---|---|---|---|
| simple | 1 | false | `8E0247D1FB80D6A41C16D101E9635B28F271A8D86AC04C16E7960F2A8F0B55EE` |
| simple | 1 | true | `6675A595CA9070755EFA038E377AA403CFDE3D86C68AAADF4C10D8D7DCA89032` |
| english | 1 | false | `54F24E9CDC99B0EA4C9CD90D6AB739C8B50F18A52406B5DC23A229712C7CDE56` |
| english | 1 | true | `784A63ADA9E4E920DF74F682B62C75410FCF2F98279693D8344D33CAE5A44D7E` |
| Token classes | 1 | — | `CB1B5F63C7050E70BDC89FFE829288DC26E04E072C544B4FE46F4797633A0752` |
| CaseInsensitive normalization | 1 | false | `91C1D1E7FBCFB85B4A0359784B5FCDB5DF8ACB69C6D081206AF730F3E26A0095` |
| CaseAccentInsensitive normalization | 1 | true | `D9902F64D2C576C055F9408BD7152F7C9CBDE07B291910DF4E267EAD3DE60252` |

Pull requests run these expectations on Linux; Windows and macOS run on main or
manual all-OS workflows. Runtime hash codes serve only in-process value equality.

## Porter2 and the PostgreSQL oracle

The in-house C# stemmer follows PostgreSQL **REL_17_11**'s Snowball 2.2.0 generated
`src/backend/snowball/libstemmer/stem_UTF_8_english.c`: exception/suffix tables at
38–330, prelude/regions at 359–455, steps 1a–1c at 483–642, later steps at 644–867,
and orchestration at 976–1070. No stemming package or third-party vocabulary is used.

`Porter2Stemmer` uses a token-sized mutable span (stack workspace below 256 UTF-16
units, otherwise a bounded array) and immutable suffix tables. Regions are fixed
before mutation; matching chooses the longest suffix before checking its region
or preceding letter. ASCII y marking is restored afterward; non-ASCII traversal
counts scalars. Per-call flags count successful step hits without shared state.

English checks stop words before stemming without rechecking the stem. Tokens
containing any ASCII `0`–`9`, or exceeding **1,000 raw UTF-8 bytes** before folding,
bypass both operations and retain their folded form. Non-ASCII `Nd` digits do
not trigger that bypass. These follow PostgreSQL's `numword`/`int`/`uint` routing
to `simple` and `dict_snowball.c:288-292`. An empty stem keeps the input, following
`dict_snowball.c:323`. The possessive step is independently tested because the
public tokenizer separates apostrophes.

`EnglishPostgres17.tsv` contains 60,379 distinct observed dictionary pairs from
PostgreSQL **17.11**, using `postgres:17.11`. Inputs combine pinned repository
English documentation, suffix variants spread across the sorted vocabulary,
exceptions, apostrophes, all stop words and supplementary/non-ASCII cases. `{}`
marks empty dictionary results. Every implemented step has successful hit counts.
`scripts/resources/Database/Generate-TextStemmerOracle.ps1` fixes console encoding,
checks the server version, and regenerates this fixture plus the PostgreSQL
columns in `ParserPostgres17.tsv` and terminal-weight observations in
`VectorPostgres17.tsv`. Tests assert PostgreSQL agreement rows directly and
separately assert documented departure outputs. Ordinary tests need no server.
The generator's pinned vocabulary revision makes capture reproducible.

Its sibling `scripts/resources/Database/Generate-TextQueryOracle.ps1` checks
the same server pin and captures query, limit, match and rank observations in
read-only transactions. It accepts an existing Podman container name and defaults
to `text-oracle`. Both generators leave container management to the caller.

The 127 stop words equal REL_17_11
`src/backend/snowball/stopwords/english.stop:1-127`. Source headers cite and retain
Snowball v2.2.0's BSD-3 notice, stored verbatim in `docs/SNOWBALL_LICENSE.txt`.
It ships at `licenses/Database.Types.Text/SNOWBALL_LICENSE.txt` in Text's package,
both App.Database framework packs, and the `Assimalign.Cohesion.Sdk.Database` package
that bundles the Text assembly under `Tasks/`. See [Snowball v2.2.0 COPYING](https://raw.githubusercontent.com/snowballstem/snowball/v2.2.0/COPYING).

## Tokenizer comparison with PostgreSQL 17.11

PostgreSQL has specialized URL, mail, file, host, number, markup and hyphen token
classes. Text uses letter/digit runs with mark continuations. The fixture pins
both analyzers; this table shows simple output and relevant English exceptions.

| Input | PostgreSQL simple | Text simple |
|---|---|---|
| `The QUICK brown foxes jumped 42 times` | `'42':6 'brown':3 'foxes':4 'jumped':5 'quick':2 'the':1 'times':7` | Same |
| `https://example.com/a?q=1` | `'/a?q=1':3 'example.com':2 'example.com/a?q=1':1` | `'1':6 'a':4 'com':3 'example':2 'https':1 'q':5` |
| `User.Name@example.com` | `'user.name@example.com':1` | `'com':4 'example':3 'name':2 'user':1` |
| `www.example.com` | `'www.example.com':1` | `'com':3 'example':2 'www':1` |
| `/usr/local/bin` | `'/usr/local/bin':1` | `'bin':3 'local':2 'usr':1` |
| `state-of-the-art` | `'art':5 'of':3 'state':2 'state-of-the-art':1 'the':4` | `'art':4 'of':2 'state':1 'the':3` |
| `-12 +3 4.50 1e3` | `'+3':2 '-12':1 '1e3':4 '4.50':3` | `'12':1 '1e3':5 '3':2 '4':3 '50':4` |
| `can't dog's O'Reilly` | `'can':1 'dog':3 'o':5 'reilly':6 's':4 't':2` | Same |
| `<title>Blue</title> &amp; red` | `'blue':1 'red':2` | `'amp':4 'blue':2 'red':5 'title':1,3` |
| `中文 日本語 한국어 Привет κόσμος مرحبا` | `'κόσμος':5 'привет':4 'مرحبا':6 '中文':1 '日本語':2 '한국어':3` | Same except final sigma folds to `'κόσμοσ':5` |
| `café naïve İSTANBUL Σ ς ẞ 𐐀` | `'café':1 'istanbul':3 'naïve':2 'ß':6 'ς':5 'σ':4 '𐐨':7` | `'café':1 'naïve':2 'ß':6 'İstanbul':3 'σ':4,5 '𐐨':7` |
| `abc123 ١٢٣ １２３` | `'abc123':1 '١٢٣':2 '１２３':3` | Same |
| `hello_world foo/bar foo.bar` | `'foo.bar':4 'foo/bar':3 'hello':1 'world':2` | `'bar':4,6 'foo':3,5 'hello':1 'world':2` |

Types uses Unicode default simple case folding. Its departures from simple
lowercasing include every CaseFolding C or S mapping whose target differs from
UnicodeData's simple lowercase mapping: U+00B5, U+017F, U+0345, U+03C2,
U+03D0–03D1, U+03D5–03D6, U+03F0–03F1, U+03F5, U+13F8–13FD,
U+1C80–1C88, U+1E9B, U+1FBE, U+1FD3, U+1FE3, U+AB70–ABBF and U+FB05.
Cherokee folds to uppercase, so uppercase U+13A0–13F5 also differs from
lowercasing. Dotted capital I (U+0130) has no C/S mapping and remains dotted
unless accents are removed. Capital sharp S lowers to ß in both engines and
is not a departure. No OS-specific PostgreSQL locale rules enter Text's contract.

Additional observed pins apply to both analyzers unless noted:

| Input | PostgreSQL 17.11 | Text |
|---|---|---|
| `covid19s 4wheeling mp3players` | `'4wheeling':2 'covid19s':1 'mp3players':3` | Same |
| `abc١٢٣s`, English | `'abc١٢٣':1` | Same |
| 999 `a` then `s`, English | 999 `a` at position 1 | Same |
| 1,000 `a` then `s`, English | All 1,001 bytes at position 1 | Same |
| `ȾȾ` + 2,041 `a` + `s z`, English | `'z':2` after notice | Same, silently |
| Thai `สวัสดี` | `'สวัสดี':1` | Same |
| Hindi `हिन्दी` | `'हिन्दी':1` | Same |
| Arabic `كَتَبَ` | `'كَتَبَ':1` | Same |
| Hebrew `שָׁלוֹם` | `'שָׁלוֹם':1` | Same |
| NFD `naïve`, simple / English | `'naïve':1` / `'naïv':1`, still NFD | Same |
| `二〇二四年` | `'二〇二四年':1` | Same |
| `123̈ z` | `'123̈':1 'z':2` | Same |
| `123̈abc` | `'123̈abc':1` | Same |
| Leading non-alphabetic mark U+0308 + `a`, simple / English | `'a':1` / `{}` | Same |
| `a` + U+200D + `b`, or `a` + U+20DD + `z` | One marked lexeme at position 1 | Same |
| `ſo`, English | `'ſo':1` | `{}`: folding produces stop word `so` |
| `ſo`, simple | `'ſo':1` | `'so':1` |
| `5µm` | `'5µm':1` | `'5μm':1` |
| Cherokee `ᎠᎡᎢ` | `'ꭰꭱꭲ':1` | `'ᎠᎡᎢ':1` |
| Leading alphabetic mark `◌ि` (U+25CC U+093F) | `'ि':1` | `{}`: a mark cannot start a Text token |
| Leading alphabetic mark `िa`, simple / English | `'िa':1` / `'िa':1` | `'a':1` / `{}` |
| Non-alphabetic spacing mark `a` + U+1D165 + `b`, simple / English | `'a':1 'b':2` / `'b':2` | `'a𝅥b':1` in both analyzers |
| Unicode 17 U+323B0 | `{}` | `'𲎰':1`, using pinned Unicode 17 classification |

With `FoldAccents`, NFC and NFD spellings give identical lexemes and positions
for tokens below both raw-byte cutoffs in both spellings. Raw UTF-8 length controls
the 1,000-byte stemming cutoff and the 2,047-byte parser cutoff, as in PostgreSQL.
For simple analysis, 1,000 NFC `é` followed by ` z` gives 1,000 `e` at position 1
and `z` at position 2; NFD skips the 3,000-byte word and leaves `z` at position 1.
For English, 400 NFC `é` followed by `ing` is 803 bytes and stems to 400 `e`;
NFD is 1,203 bytes and keeps `ing` after folding. The raw-byte rules take precedence
over canonical-spelling agreement at these boundaries.
`FoldAccents` also decomposes Hangul syllables into conjoining jamo: `한국어` becomes
`한국어` (24 bytes rather than 9). Korean lexemes roughly triple in size;
the **2,047-byte** value limit applies to the folded form.

## Query value

`TextQuery.Create(root)` snapshots an expression by retaining its immutable
`TextQueryNode` root. The two node factories create a case-preserving operand or
an operator with already-validated children. The empty expression is a singleton.
Operand masks select any combination of D, C, B and A. Zero means unrestricted.
A prefix can occur with any mask. The ordered children expose both the eligible
and scoring-only subexpressions to a future index scorer.

Nodes cache height, total operand bytes and the last operand's size. Combining
children checks the maximum operand start in constant time, including when
callers reuse a subtree. Nesting is bounded at 4,096 operator levels. A contiguous
associative run of `&` or `|` counts as one level because PostgreSQL prints it as
a flat expression regardless of its original grouping. The reader also bounds
the open parentheses and pending negations in the input.

Rendering walks an explicit stack. It doubles literal quotes and backslashes,
writes prefix before weights in A/B/C/D order, and preserves the grouping of
right-nested phrases. Equality compares the same ordered stream of operands,
operators and necessary parentheses, distinguishing reordered children and
different restrictions. Hashing uses the same stream. For *N* node occurrences,
*B* operand characters and physical tree depth *D*, each traversal takes
O(N + B) work and O(D) auxiliary space. Formatting additionally retains the
output characters. Construction, equality, matching and ranking require no
recursive descent through the user-supplied tree.

## PostgreSQL query readers

| Entry point | PostgreSQL counterpart | Contract |
|---|---|---|
| `TextQuery.Parse(analyzer, text)` | `to_tsquery` | Reads single-quoted or bare operands, parentheses, `!`, `&`, `\|` and `<->` or `<N>`. A backslash escapes the following character. Single quotes may be doubled inside a quoted operand. A colon introduces the prefix asterisk and zero or more A/B/C/D weights. |
| `ParsePlain(analyzer, text)` | `plainto_tsquery` | Analyzes the whole input and joins surviving terms in input order with `&`. Repeated lexemes produce separate operands. |
| `ParsePhrase(analyzer, text)` | `phraseto_tsquery` | Analyzes the whole input and requires surviving terms at their original relative distances. |
| `ParseWeb(analyzer, text)` | `websearch_to_tsquery` | Double quotes group text as a phrase, a leading minus excludes its operand, adjacent operands require both and a standalone infix `or` accepts either. Unmatched quotes consume through the end of input. Punctuation produces no syntax error. Size and nesting limits still apply. |
| `ParseLiteral(text)` | `text::tsquery` | Reads PostgreSQL operator syntax directly, preserving operand spelling, separators and case. Uses the same syntax and size limits as the operator reader. |
| `ParseCanonical(text)` | Value rendering | Also accepts the signed distance produced by stop-word cleanup and the optional-clause operator emitted for Lucene values. |

Operator precedence, highest first, is `!`, `<N>`, `&`, `|`. Unary negation associates right.
Binary operators associate left. The analyzed operator reader and the websearch reader
join positions within a single input operand using phrase operators. Weights and prefix
apply to every analyzed lexeme from that operand. The analyzer exposes each surviving
occurrence in token order before vector sorting, merging and position-count truncation.
All three words in `fox fox dog` remain in the query even when position saturation puts
them at the same position. A single position with several words requires them all
with `&`. The built-in analyzers emit one dictionary variant per word.
[REL_17_11 query reader](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/tsquery.c#L103-L504) · [Lexeme grouping by position and variant](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/tsearch/to_tsany.c#L478-L689)

An operand with no surviving term disappears. A binary operator with one remaining
operand collapses to that operand. If a phrase loses an edge, its distance propagates
toward the next surviving phrase. A negation passes its child's edge distances upward.
A surviving boolean node consumes its child gap corrections. An all-stop query becomes
empty. Inside one analyzed operand, leading and trailing stop words have no effect.
Intervening stop words count toward the distance. For example, with English,
`(cat <2> the) <3> (and <4> fox)` produces `'cat' <9> 'fox'`.
[PostgreSQL stop-word cleanup](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/tsquery_cleanup.c#L206-L341)

### Captured query limits

`QueryLimitPostgres17.tsv` contains the exact input recipes, the full canonical
output or SQLSTATE and message. In the following rows, byte counts are UTF-8 and
each preceding operand contributes one terminating byte to the start offset.

| Input boundary | PostgreSQL 17.11 | Text |
|---|---|---|
| Literal operand of 2,046 / 2,047 bytes, including multibyte input | Accepted / `54000` | Accepted / `QueryTooLarge` |
| Raw 2,047-byte word in an analyzed query | Word skipped | Same, using the analyzer's raw-word cutoff |
| U+023E followed by 2,044 ASCII x, operator input | Raw 2,046 bytes fold to 2,047 and raise `54000` | `QueryTooLarge` after folding |
| Last operand begins at offset 1,048,573 or 1,048,574 | Accepted, including the 2,046-byte final operand at 1,048,574 | Accepted |
| Last operand begins at offset 1,048,575 | `54000` | `QueryTooLarge` |
| Input distance 0 / 16,383 / 16,384 / 16,385 | First three accepted, last raises `22023` | First three accepted, last raises `InvalidQueryDistance` |
| English `fox <N> the <M> dog` for (8192, 8192), (16384, 1), (16384, 16383), (16384, 16384) | Distances 16,384, 16,385, 32,767 and −32,768 after cleanup | Same signed 16-bit results |
| 33 or 128 consecutive `!`, or 33 leading websearch minuses | `XX000` with message `tsquery stack too small` | Preserves all negations |
| 200,000 / 250,000 consecutive `!`, or 200,000 leading websearch minuses | `XX000` | `QueryTooDeep` |
| 200,000 / 250,000 nested parentheses | `54001` | `QueryTooDeep` |
| Left- and right-grouped AND chains with 2,048 operators | Accepted | Accepted |
| A plain or phrase query with 254, 255, 256 or 257 copies of `fox` | Every occurrence retained | Same |

PostgreSQL's query text reader checks the **starting offset** of each operand
before appending it. A final operand can therefore extend the area past 1 MiB.
The input distance limit also applies before cleanup. The canonical reader accepts
the full signed width of the resulting value. Iterative parsing and bottom-up
cleanup use an explicit stack. The input bound is 4,096 pending negations or
parentheses. This gives a predictable refusal on deeply nested input independently
of the runtime stack. PostgreSQL's input reader has a separate 32-entry pending
operator stack in addition to its recursive stack-depth check.
[Operand limits and operator stack](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/tsquery.c#L523-L654)

### Query oracle and inherited departures

Five read-only capture transactions produced 1,736 query rows, 384 tokenizer
comparison rows, 257 query limit rows, 912 match rows and 3,615 ranking rows.
The official PostgreSQL 17.11 Debian image used UTF8 with the C locale provider
and `en_US.utf8` for collation and ctype. The three x86-64 captures used PowerShell
7.5.4 on Linux, including one capture against a fresh container. PowerShell 7.7.0
on Windows ARM64 drove Podman 5.8 for a fourth capture against the ARM64 image.
All five files matched byte for byte across these four runs, including rank bits.
These observations cover those two clients and the official Debian builds.
Windows PowerShell 5.1 and other server builds have no capture evidence.
Both servers reported `PostgreSQL 17.11 (Debian 17.11-1.pgdg13+2)`, compiled by
`gcc (Debian 14.2.0-19) 14.2.0, 64-bit`, for `x86_64-pc-linux-gnu` and
`aarch64-unknown-linux-gnu` respectively. The ARM64 image ID reported by Podman
was `sha256:f998bd5067cabb2b023800c6fbf04f24bd22fbb7f8430cfd8c8503a6c3834777`.
Rank, match and tokenizer comparison rows were also spot-checked with independent
statements on the x86-64 server.

The project inherits the vector tokenizer's letter/digit runs, mark-continuation
rules, Unicode 17 classification and Types simple case folding described above.
Their effect appears in 272 comparison rows and ten signed/decimal-number rows
from the query-entry fixture. The following table includes the web reader's
punctuation, implicit conjunction and leading-minus handling.

The following rows differ from their captured PostgreSQL result. Each range `q{U+…}z` expands to one `q` + scalar + `z` operand for each scalar in the inclusive range, in order. The indicated operator joins the operands. An empty result renders as the empty string. `O`, `P`, `F`, and `W` denote `to_tsquery`, `plainto_tsquery`, `phraseto_tsquery`, and `websearch_to_tsquery`. The `negative-distance` and `nondecimal-distance` cases occur in the main query fixture. All other rows occur in the tokenizer departure fixture.

| Case | Analyzer and readers | PostgreSQL 17.11 | Text |
|---|---|---|---|
| url | simple O/F | `'example.com/a?q=1' <-> 'example.com' <-> '/a?q=1'` | `'https' <-> 'example' <-> 'com' <-> 'a' <-> 'q' <-> '1'` |
| url | simple P | `'example.com/a?q=1' & 'example.com' & '/a?q=1'` | `'https' & 'example' & 'com' & 'a' & 'q' & '1'` |
| url | simple W | `'https' & '/example.com/a' <-> 'q' <-> '1'` | `'https' & 'example' <-> 'com' <-> 'a' <-> 'q' <-> '1'` |
| url | english O/F | `'example.com/a?q=1' <-> 'example.com' <-> '/a?q=1'` | `'https' <-> 'exampl' <-> 'com' <2> 'q' <-> '1'` |
| url | english P | `'example.com/a?q=1' & 'example.com' & '/a?q=1'` | `'https' & 'exampl' & 'com' & 'q' & '1'` |
| url | english W | `'https' & '/example.com/a' <-> 'q' <-> '1'` | `'https' & 'exampl' <-> 'com' <2> 'q' <-> '1'` |
| email | simple O/F/W | `'user.name@example.com'` | `'user' <-> 'name' <-> 'example' <-> 'com'` |
| email | simple P | `'user.name@example.com'` | `'user' & 'name' & 'example' & 'com'` |
| email | english O/F/W | `'user.name@example.com'` | `'user' <-> 'name' <-> 'exampl' <-> 'com'` |
| email | english P | `'user.name@example.com'` | `'user' & 'name' & 'exampl' & 'com'` |
| host | simple O/F/W | `'www.example.com'` | `'www' <-> 'example' <-> 'com'` |
| host | simple P | `'www.example.com'` | `'www' & 'example' & 'com'` |
| host | english O/F/W | `'www.example.com'` | `'www' <-> 'exampl' <-> 'com'` |
| host | english P | `'www.example.com'` | `'www' & 'exampl' & 'com'` |
| path | both O/F/W | `'/usr/local/bin'` | `'usr' <-> 'local' <-> 'bin'` |
| path | both P | `'/usr/local/bin'` | `'usr' & 'local' & 'bin'` |
| hyphen | simple O/F/W | `'state-of-the-art' <-> 'state' <-> 'of' <-> 'the' <-> 'art'` | `'state' <-> 'of' <-> 'the' <-> 'art'` |
| hyphen | simple P | `'state-of-the-art' & 'state' & 'of' & 'the' & 'art'` | `'state' & 'of' & 'the' & 'art'` |
| hyphen | english O/F/W | `'state-of-the-art' <-> 'state' <3> 'art'` | `'state' <3> 'art'` |
| hyphen | english P | `'state-of-the-art' & 'state' & 'art'` | `'state' & 'art'` |
| numbers | both O/F | `'-12' <-> '+3' <-> '4.50' <-> '1e3'` | `'12' <-> '3' <-> '4' <-> '50' <-> '1e3'` |
| numbers | both P | `'-12' & '+3' & '4.50' & '1e3'` | `'12' & '3' & '4' & '50' & '1e3'` |
| numbers | both W | `!'12' & '+3' & '4.50' & '1e3'` | `!'12' & '3' & '4' <-> '50' & '1e3'` |
| xml | simple O/F | `'blue' <-> 'red'` | `'title' <-> 'blue' <-> 'title' <-> 'amp' <-> 'red'` |
| xml | simple P | `'blue' & 'red'` | `'title' & 'blue' & 'title' & 'amp' & 'red'` |
| xml | simple W | `'title' <-> 'blue' & '/title' & 'amp' & 'red'` | `'title' <-> 'blue' & 'title' & 'amp' & 'red'` |
| xml | english O/F | `'blue' <-> 'red'` | `'titl' <-> 'blue' <-> 'titl' <-> 'amp' <-> 'red'` |
| xml | english P | `'blue' & 'red'` | `'titl' & 'blue' & 'titl' & 'amp' & 'red'` |
| xml | english W | `'titl' <-> 'blue' & '/title' & 'amp' & 'red'` | `'titl' <-> 'blue' & 'titl' & 'amp' & 'red'` |
| separators | both O/F | `'hello' <-> 'world' <-> 'foo/bar' <-> 'foo.bar'` | `'hello' <-> 'world' <-> 'foo' <-> 'bar' <-> 'foo' <-> 'bar'` |
| separators | both P | `'hello' & 'world' & 'foo/bar' & 'foo.bar'` | `'hello' & 'world' & 'foo' & 'bar' & 'foo' & 'bar'` |
| separators | both W | `'hello' <-> 'world' & 'foo/bar' & 'foo.bar'` | `'hello' <-> 'world' & 'foo' <-> 'bar' & 'foo' <-> 'bar'` |
| multilingual | both O/F | `'中文' <-> '日本語' <-> '한국어' <-> 'привет' <-> 'κόσμος' <-> 'مرحبا'` | `'中文' <-> '日本語' <-> '한국어' <-> 'привет' <-> 'κόσμοσ' <-> 'مرحبا'` |
| multilingual | both P/W | `'中文' & '日本語' & '한국어' & 'привет' & 'κόσμος' & 'مرحبا'` | `'中文' & '日本語' & '한국어' & 'привет' & 'κόσμοσ' & 'مرحبا'` |
| marks-and-folding | simple O/F | `'café' <-> 'naïve' <-> 'istanbul' <-> 'σ' <-> 'ς' <-> 'ß' <-> '𐐨'` | `'café' <-> 'naïve' <-> 'İstanbul' <-> 'σ' <-> 'σ' <-> 'ß' <-> '𐐨'` |
| marks-and-folding | simple P/W | `'café' & 'naïve' & 'istanbul' & 'σ' & 'ς' & 'ß' & '𐐨'` | `'café' & 'naïve' & 'İstanbul' & 'σ' & 'σ' & 'ß' & '𐐨'` |
| marks-and-folding | english O/F | `'café' <-> 'naïv' <-> 'istanbul' <-> 'σ' <-> 'ς' <-> 'ß' <-> '𐐨'` | `'café' <-> 'naïv' <-> 'İstanbul' <-> 'σ' <-> 'σ' <-> 'ß' <-> '𐐨'` |
| marks-and-folding | english P/W | `'café' & 'naïv' & 'istanbul' & 'σ' & 'ς' & 'ß' & '𐐨'` | `'café' & 'naïv' & 'İstanbul' & 'σ' & 'σ' & 'ß' & '𐐨'` |
| long-s-stop | simple O/P/F/W | `'ſo'` | `'so'` |
| long-s-stop | english O/P/F/W | `'ſo'` | `(empty)` |
| micro | both O/P/F/W | `'5µm'` | `'5μm'` |
| cherokee | both O/P/F/W | `'ꭰꭱꭲ'` | `'ᎠᎡᎢ'` |
| leading-alphabetic-mark | both O/P/F/W | `'ि'` | `(empty)` |
| leading-mark-word | simple O/P/F/W | `'िa'` | `'a'` |
| leading-mark-word | english O/P/F/W | `'िa'` | `(empty)` |
| spacing-mark | simple O/F/W | `'a' <-> 'b'` | `'a𝅥b'` |
| spacing-mark | simple P | `'a' & 'b'` | `'a𝅥b'` |
| spacing-mark | english O/P/F/W | `'b'` | `'a𝅥b'` |
| unicode17 | both O/P/F/W | `(empty)` | `'𲎰'` |
| fold-00B5 | both O/P/F/W | `'qµz'` | `'qμz'` |
| fold-017F | both O/P/F/W | `'qſz'` | `'qsz'` |
| fold-0345 | both O/P/F/W | `'qͅz'` | `'qιz'` |
| fold-03C2 | both O/P/F/W | `'qςz'` | `'qσz'` |
| fold-03D0 | both O/F | `'qϐz' <-> 'qϑz'` | `'qβz' <-> 'qθz'` |
| fold-03D0 | both P/W | `'qϐz' & 'qϑz'` | `'qβz' & 'qθz'` |
| fold-03D5 | both O/F | `'qϕz' <-> 'qϖz'` | `'qφz' <-> 'qπz'` |
| fold-03D5 | both P/W | `'qϕz' & 'qϖz'` | `'qφz' & 'qπz'` |
| fold-03F0 | both O/F | `'qϰz' <-> 'qϱz'` | `'qκz' <-> 'qρz'` |
| fold-03F0 | both P/W | `'qϰz' & 'qϱz'` | `'qκz' & 'qρz'` |
| fold-03F5 | both O/P/F/W | `'qϵz'` | `'qεz'` |
| fold-13A0 | both O/F | `'qꭰz' <-> 'qꭱz' <-> 'qꭲz' <-> 'qꭳz' <-> 'qꭴz' <-> 'qꭵz' <-> 'qꭶz' <-> 'qꭷz' <-> 'qꭸz' <-> 'qꭹz' <-> 'qꭺz' <-> 'qꭻz' <-> 'qꭼz' <-> 'qꭽz' <-> 'qꭾz' <-> 'qꭿz' <-> 'qꮀz' <-> 'qꮁz' <-> 'qꮂz' <-> 'qꮃz' <-> 'qꮄz' <-> 'qꮅz' <-> 'qꮆz' <-> 'qꮇz' <-> 'qꮈz' <-> 'qꮉz' <-> 'qꮊz' <-> 'qꮋz' <-> 'qꮌz' <-> 'qꮍz' <-> 'qꮎz' <-> 'qꮏz' <-> 'qꮐz' <-> 'qꮑz' <-> 'qꮒz' <-> 'qꮓz' <-> 'qꮔz' <-> 'qꮕz' <-> 'qꮖz' <-> 'qꮗz' <-> 'qꮘz' <-> 'qꮙz' <-> 'qꮚz' <-> 'qꮛz' <-> 'qꮜz' <-> 'qꮝz' <-> 'qꮞz' <-> 'qꮟz' <-> 'qꮠz' <-> 'qꮡz' <-> 'qꮢz' <-> 'qꮣz' <-> 'qꮤz' <-> 'qꮥz' <-> 'qꮦz' <-> 'qꮧz' <-> 'qꮨz' <-> 'qꮩz' <-> 'qꮪz' <-> 'qꮫz' <-> 'qꮬz' <-> 'qꮭz' <-> 'qꮮz' <-> 'qꮯz' <-> 'qꮰz' <-> 'qꮱz' <-> 'qꮲz' <-> 'qꮳz' <-> 'qꮴz' <-> 'qꮵz' <-> 'qꮶz' <-> 'qꮷz' <-> 'qꮸz' <-> 'qꮹz' <-> 'qꮺz' <-> 'qꮻz' <-> 'qꮼz' <-> 'qꮽz' <-> 'qꮾz' <-> 'qꮿz' <-> 'qᏸz' <-> 'qᏹz' <-> 'qᏺz' <-> 'qᏻz' <-> 'qᏼz' <-> 'qᏽz'` | `'q{U+13A0…U+13F5}z' joined by <->` |
| fold-13A0 | both P/W | `'qꭰz' & 'qꭱz' & 'qꭲz' & 'qꭳz' & 'qꭴz' & 'qꭵz' & 'qꭶz' & 'qꭷz' & 'qꭸz' & 'qꭹz' & 'qꭺz' & 'qꭻz' & 'qꭼz' & 'qꭽz' & 'qꭾz' & 'qꭿz' & 'qꮀz' & 'qꮁz' & 'qꮂz' & 'qꮃz' & 'qꮄz' & 'qꮅz' & 'qꮆz' & 'qꮇz' & 'qꮈz' & 'qꮉz' & 'qꮊz' & 'qꮋz' & 'qꮌz' & 'qꮍz' & 'qꮎz' & 'qꮏz' & 'qꮐz' & 'qꮑz' & 'qꮒz' & 'qꮓz' & 'qꮔz' & 'qꮕz' & 'qꮖz' & 'qꮗz' & 'qꮘz' & 'qꮙz' & 'qꮚz' & 'qꮛz' & 'qꮜz' & 'qꮝz' & 'qꮞz' & 'qꮟz' & 'qꮠz' & 'qꮡz' & 'qꮢz' & 'qꮣz' & 'qꮤz' & 'qꮥz' & 'qꮦz' & 'qꮧz' & 'qꮨz' & 'qꮩz' & 'qꮪz' & 'qꮫz' & 'qꮬz' & 'qꮭz' & 'qꮮz' & 'qꮯz' & 'qꮰz' & 'qꮱz' & 'qꮲz' & 'qꮳz' & 'qꮴz' & 'qꮵz' & 'qꮶz' & 'qꮷz' & 'qꮸz' & 'qꮹz' & 'qꮺz' & 'qꮻz' & 'qꮼz' & 'qꮽz' & 'qꮾz' & 'qꮿz' & 'qᏸz' & 'qᏹz' & 'qᏺz' & 'qᏻz' & 'qᏼz' & 'qᏽz'` | `'q{U+13A0…U+13F5}z' joined by &` |
| fold-13F8 | both O/F | `'qᏸz' <-> 'qᏹz' <-> 'qᏺz' <-> 'qᏻz' <-> 'qᏼz' <-> 'qᏽz'` | `'qᏰz' <-> 'qᏱz' <-> 'qᏲz' <-> 'qᏳz' <-> 'qᏴz' <-> 'qᏵz'` |
| fold-13F8 | both P/W | `'qᏸz' & 'qᏹz' & 'qᏺz' & 'qᏻz' & 'qᏼz' & 'qᏽz'` | `'qᏰz' & 'qᏱz' & 'qᏲz' & 'qᏳz' & 'qᏴz' & 'qᏵz'` |
| fold-1C80 | both O/F | `'qᲀz' <-> 'qᲁz' <-> 'qᲂz' <-> 'qᲃz' <-> 'qᲄz' <-> 'qᲅz' <-> 'qᲆz' <-> 'qᲇz' <-> 'qᲈz'` | `'qвz' <-> 'qдz' <-> 'qоz' <-> 'qсz' <-> 'qтz' <-> 'qтz' <-> 'qъz' <-> 'qѣz' <-> 'qꙋz'` |
| fold-1C80 | both P/W | `'qᲀz' & 'qᲁz' & 'qᲂz' & 'qᲃz' & 'qᲄz' & 'qᲅz' & 'qᲆz' & 'qᲇz' & 'qᲈz'` | `'qвz' & 'qдz' & 'qоz' & 'qсz' & 'qтz' & 'qтz' & 'qъz' & 'qѣz' & 'qꙋz'` |
| fold-1E9B | both O/P/F/W | `'qẛz'` | `'qṡz'` |
| fold-1FBE | both O/P/F/W | `'qιz'` | `'qιz'` |
| fold-1FD3 | both O/P/F/W | `'qΐz'` | `'qΐz'` |
| fold-1FE3 | both O/P/F/W | `'qΰz'` | `'qΰz'` |
| fold-AB70 | both O/F | `'q{U+AB70…U+ABBF}z' joined by <->` | `'q{U+13A0…U+13EF}z' joined by <->` |
| fold-AB70 | both P/W | `'q{U+AB70…U+ABBF}z' joined by &` | `'q{U+13A0…U+13EF}z' joined by &` |
| fold-FB05 | both O/P/F/W | `'qﬅz'` | `'qﬆz'` |
| negative-distance | both P | `'fox' & '-2' & 'cat'` | `'fox' & '2' & 'cat'` |
| nondecimal-distance | both P | `'fox' & '1.5' & 'cat'` | `'fox' & '1' & '5' & 'cat'` |
| negative-distance | both F | `'fox' <-> '-2' <-> 'cat'` | `'fox' <-> '2' <-> 'cat'` |
| nondecimal-distance | both F | `'fox' <-> '1.5' <-> 'cat'` | `'fox' <-> '1' <-> '5' <-> 'cat'` |
| nondecimal-distance | both W | `'fox' & '1.5' & 'cat'` | `'fox' & '1' <-> '5' & 'cat'` |

## Value model and limits

Values snapshot their input, expose read-only collections, and implement
structural equality. Explicit lexemes are nonempty valid Unicode without nulls;
they may contain separators because explicit construction does not tokenize.
Repeated lexemes merge. Positions sort ascending and deduplicate, retaining the
highest weight; excess positions keep the earliest values. A default position is
invalid. D/C/B/A map to 0/1/2/3; all input positions must be positive.

The value limit is **2,047 UTF-8 bytes**, matching PostgreSQL's 11-bit lexeme
length field. PostgreSQL 17.11 has distinct input-path limits: its document parser
accepts raw words up to **2,046 bytes**, skipping at 2,047 without consuming a
position, and its tsvector text reader also rejects a 2,047-byte literal lexeme.
However, case folding can expand an accepted 2,046-byte raw word into a valid
**2,047-byte value**. Text preserves this distinction: the value factory admits
2,047 bytes and the analyzer applies the earlier raw-word cutoff. A normalized
word exceeding 2,047 bytes is skipped after consuming its input position.
PostgreSQL emits notices for skipped words; Text has no model diagnostics channel
and skips silently. Explicit invalid lexemes instead raise `InvalidLexeme`.

| Edge statement run against PostgreSQL 17.11 | Observed result and pinned Text behavior |
|---|---|
| `length((tsvector_to_array(to_tsvector('simple', repeat('x',2046))))[1])` | 2046; accepted |
| `to_tsvector('simple', repeat('x',2047) \|\| ' z')` | Notice; `'z':1`; skipped without a position |
| `(quote_literal(repeat('x',2047)))::tsvector` | Text reader errors at 2047, max 2046; Text models values, not this reader |
| `to_tsvector('simple', 'Ⱦ' \|\| repeat('x',2044))` (also English) | Raw 2046 bytes becomes a valid 2047-byte lexeme after folding; retained |
| `to_tsvector('simple', 'ȾȾ' \|\| repeat('x',2042) \|\| ' z')` (also English) | Raw 2046 bytes becomes 2048 after folding; skipped with notice, leaving `'z':2` |
| `'a:0'::tsvector` | Wrong position info; zero and default positions refused |
| Explicit `a:1,...,257` | 256 entries, last 256; explicit values cap at 256 |
| `to_tsvector('simple', repeat('a ',257))` | 255 entries, last 255; analyzer caps at 255 |
| `to_tsvector('english', repeat('the ',16383) \|\| ' fox fox')` | `'fox':16383`; stop-word gaps and clamping |
| 512 distinct stripped 2046-byte lexemes plus one 1023-byte lexeme | Payload 1048575; accepted; `pg_column_size` is 1050635 including directory/header |
| Same with a final 1024-byte lexeme | Error at payload 1048576; `VectorTooLarge` |

The 1 MiB limit applies to PostgreSQL's string/position area, **1,048,575 bytes**,
not the full datum including its directory. Each positioned lexeme aligns the
running payload to two bytes, then adds a two-byte count and two bytes per
position. An early lower-bound check refuses excessive input while accumulating;
the final sorted layout checks alignment exactly. No input can accumulate an
unbounded list per term: builders retain at most 256 positions (255 for analysis).

Every duplicate position retains the highest weight, including the 256th kept
position and position 16,383. This order-independent rule deliberately differs
from PostgreSQL's deterministic but unstable sort followed by early cutoff:

| Explicit input | PostgreSQL 17.11 | Text |
|---|---|---|
| `x:1,…,255 x:256B,256A` | `x:1,…,255,256B` | `x:1,…,255,256A` |
| `x:16383A,16383B,1,2,3,4,5` | `x:1,2,3,4,5,16383B` | `x:1,2,3,4,5,16383A` |
| `a:1A,2B,3C,4D,16382,16383,16384A,20000B` | `'a':1A,2B,3C,4,16382,16383` | `'a':1A,2B,3C,4,16382,16383A`; highest weight kept (departure) |

All three cases are pinned from the server. PostgreSQL's sort is deterministic across
OSes; the difference comes from unstable ordering and stopping before all terminal
duplicates have been examined.

Relevant PostgreSQL REL_17_11 sources: `src/include/tsearch/ts_type.h:43-93`
(fields/limits), `src/backend/utils/adt/tsvector.c:34-82` (position merging),
`:174-303` (reader/size checks), `src/backend/tsearch/to_tsany.c:80-150`
(analysis position cap), and `:165-227` (payload alignment/limit).

## Error model, bounds and AOT

Analysis and vector conditions are `UnknownAnalyzer`, `AnalyzerVersionMismatch`,
`InvalidUnicode`, `InvalidLexeme`, and `VectorTooLarge`. Query conditions are
`QuerySyntax`, `QueryTooLarge`, `QueryTooDeep`, `InvalidQueryDistance` and
`UnsupportedQueryConstruct`. Ranking reports `InvalidRankWeights`. All are
members of `TextErrorCode`, exposed through `TextException.Code`.
`TextException.Position` carries a zero-based UTF-16 offset for diagnostics
associated with a location in the caller's query string.
Future model consumers own their diagnostic translations; no model consumes Text
or translates its codes yet. The
[area registry](../../Assimalign.Cohesion.Database/docs/ERROR-CODES.md#text-analysis-conditions)
lists every enum member separately from model diagnostic identities. Messages come from
`Properties/ErrorMessages.resx`. Standard argument guards handle nulls,
nonpositive positions and invalid weight values; persisted versions are values
until resolution. No internal service or reflection seam is exported.

Token workspace is bounded by the raw-word cutoff, and builders retain at most
256 positions per term (255 during analysis); a lower-bound payload check refuses
excessive retained data before final alignment checks. Allocation caps use the
minimum of five rounds and configuration-specific per-case bounds at approximately
2.5 times measured allocations, with no elapsed-time assertions.

The NativeAOT guard exercises analysis, folding (including dotted I and Deseret),
descriptor refusal, explicit values, all five analyzed query readers, literal and
canonical reads, matching and both ranks. It uses SDK-default compiler/runtime
packs, promotes IL diagnostics to errors, and requires all twelve checks to pass.
Text is synchronous, owns no background process and raises no lifecycle events,
so it has no EventSource.

## Document matching

`query.Matches(vector)` implements PostgreSQL's document-local `@@`. A nonempty vector can
match an exact lexeme or any lexeme beginning with the operand's prefix. A weight mask
accepts any indicated position weight. A stripped lexeme satisfies a bare or weight-restricted
operand. The empty query always returns false. Ordinary Boolean evaluation short-circuits.

Inside a phrase, each operand supplies its matching endpoints and each subexpression
carries its width. A phrase shifts the left endpoints by the distance plus the right
subexpression's width. Positional `&` and `|` align their children to the wider child's
right edge. A positional `!` tracks excluded endpoints, allowing negation on either side
of a phrase without enumerating absent positions. Nested endpoint shifts use the same
14-bit position extraction as the server.

If an operand requests positions from a matching stripped lexeme, even one member of a
prefix expansion, its position is unknown. Negation inside the phrase preserves that
unknown. At the outermost phrase boundary the document operator converts unknown to false.
An enclosing Boolean negation then inverts the result. The following oracle rows use the
same stripped vector literal `a ab b`. [PostgreSQL 17.11 matching and phrase execution](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/tsvector_op.c#L1124-L1870).

| Query | PostgreSQL 17.11 and Text |
|---|---|
| `a:B` | true |
| `a <-> b` | false |
| `!a <-> b` | false |
| `!(a <-> b)` | true |

## Document ranking

`query.Rank(vector, weights, normalization)` implements `ts_rank`. It collects operand
spellings in PostgreSQL query-item order, sorts them and keeps one per spelling. The
sort's treatment of ties matters when the same spelling appears with and without a
prefix flag. An `&` or phrase root with two or more distinct spellings scores pairs of
occurrences by distance and weight. Other roots score frequency, emphasizing the strongest
occurrence. Stripped terms contribute a synthetic D-weight occurrence. Like the SQL
function, this score can be positive for a document that fails `@@`. Apply `Matches` when
the caller needs eligible documents. [PostgreSQL 17.11 frequency and distance ranks](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/tsrank.c#L39-L374).

`query.RankCoverDensity(vector, weights, normalization)` implements `ts_rank_cd`.
It collects matching weighted positions, omits stripped lexemes, and sorts the occurrences
by position, weight and lexeme. A forward scan finds the first matching end, a backward
scan finds the latest matching start, and the next scan begins one entry after that start.
Both directions call the same query evaluator as `Matches`, with a callback supplying the
positions accumulated since the beginning of the scan. Each cover contributes its harmonic
mean weight divided by one plus its count of intervening noise positions. When several
lexemes collapse onto a position, the server's fallback uses half the cover's index width.
The accumulator and inverse weights are double precision. Both functions return a
single-precision result. [PostgreSQL 17.11 cover search and scoring](https://github.com/postgres/postgres/blob/REL_17_11/src/backend/utils/adt/tsrank.c#L489-L898).

A Lucene optional child is a separate scoring group. Its required sibling controls matching.
When the optional group matches, both functions add its contribution before applying the
normalization flags. The child remains available to a future index scorer.

Each function has a default-weight overload and an overload taking `ReadOnlySpan<float>`.
The defaults in D, C, B, A order are `0.1f, 0.2f, 0.4f, 1f`. An explicit span must contain
at least four values. A negative value, negative infinity or NaN in the first four slots
selects that slot's default. Zero is valid. A short or empty span, or a selected weight
above one (including positive infinity), raises `InvalidRankWeights`. Later values are ignored.
Both overloads take optional `TextRankNormalization` flags with an underlying `int`.

| Normalization flag | Operation in flag order |
|---|---|
| `LogDocumentLength` (1) | Divide by log(document length + 1), base 2 for `Rank`, natural log for `RankCoverDensity` |
| `DocumentLength` (2) | Divide by document length, counting one for each stripped lexeme |
| `MeanHarmonicExtentDistance` (4) | For `RankCoverDensity`, divide by extent count divided by the sum of inverse distances between successive increasing extent centers, when that sum is positive |
| `UniqueWordCount` (8) | Divide by distinct document lexeme count |
| `LogUniqueWordCount` (16) | Divide by log₂(distinct document lexeme count + 1) |
| `RankPlusOne` (32) | Divide by the current score plus one |

`None` (0) applies no normalization. Unknown bits are ignored, including those in negative
flag words. `QueryRankPostgres17.tsv` records 3,608 successful scores and seven
weight-array refusals per function. The span overload reproduces four refusals.
The three SQL-only rows for a multidimensional array, a null element and an extra null element
remain in the fixture for the IX-Q2 adapter. The tests compare every score to the server's
single-precision bits with an absolute error ceiling of 0.000001 and report bit equality
separately. The fixture includes all 64 normalization combinations and a prefix whose
union reaches 16,383 positions.

| Release oracle result | Successful scores | Largest absolute difference | Bit-exact scores | Span refusals | SQL-only rows |
|---|---:|---:|---:|---:|---:|
| `Rank` / `ts_rank` | 3,608 | 0 | 3,608 | 4 | 3 |
| `RankCoverDensity` / `ts_rank_cd` | 3,608 | 0 | 3,608 | 4 | 3 |

## Lucene query-string subset

`TextQuery.ParseLucene(analyzer, text)` supports the clause syntax needed by future
document and graph searches. Couchbase assigns clauses to required, optional and
prohibited groups. Neo4j full-text indexes accept Lucene query strings and expose
relevance scores. The classic Lucene parser defines the Boolean spellings, grouping,
wildcard syntax and escapes on which this subset draws.
[Couchbase query-string syntax](https://docs.couchbase.com/server/current/search/search-request-params.html#query-string-query-syntax) · [Neo4j full-text queries](https://neo4j.com/docs/cypher-manual/current/indexes/semantic-indexes/full-text-indexes/) · [Lucene classic query parser](https://lucene.apache.org/core/10_4_0/queryparser/org/apache/lucene/queryparser/classic/package-summary.html)

Bare terms default to OR. The analyzer folds and splits each term. Multiple surviving
positions in one bare term form alternatives. Double quotes group text into a phrase
with distances that count internal stop words. A trailing `*` on a bare term marks
its last surviving lexeme as a prefix. A backslash quotes the next character, including
punctuation, whitespace or part of an operator word. Classic `\uXXXX` escapes denote
single UTF-16 code units and can be paired for a supplementary scalar. Escaped and
quoted text still passes through the supplied analyzer.

Each parenthesized group collects occurrences. `+` requires the next clause.
`-`, uppercase `NOT` and `!` prohibit it. Uppercase `OR` and `||` retain the
default disjunction. Uppercase `AND` and `&&` require the preceding surviving clause
and the next clause, preserving prohibitions. In `red OR blue AND green`, blue and
green are required and red is optional. In `red OR (blue AND green)`, either red or
the parenthesized conjunction qualifies. When a group contains only prohibited
clauses, its result is the empty query.

For `+red blue -black`, an `Optional` node keeps `red & !black` as its left
child and `blue` as its right child. Only the left child determines eligibility.
The right child earns additional rank when it matches. Both children stay in
`TextQuery.Root` for a future index scorer. `ParseCanonical` reads the `<?>`
operator that renders this node, whose score-only child has no PostgreSQL equivalent.

Field selectors, fuzzy terms, phrase proximity, boosts, ranges, comparisons,
regular expressions, `?` wildcards, leading or interior asterisks, repeated asterisks,
asterisks applied to quoted phrases and single `&` or `|` are refused with
`UnsupportedQueryConstruct`. The diagnostic names the construct and its zero-based
UTF-16 offset. Malformed clauses, unbalanced grouping, incomplete escapes and
misplaced conjunctions report `QuerySyntax`. Group parsing uses an explicit stack
and enforces the same 4,096-level bound as the query value.

## Parsing, matching and ranking cost

For *L* input characters and *N* emitted nodes, parsing takes O(L + N) work
plus the analyzer's token folding and stemming. Each operator is pushed and
reduced once. Each Lucene group retains its pending clause and up to three
partial expressions. The result retains O(N + B) space for nodes and *B*
operand characters. Additional live space is proportional to pending nesting
and the longest decoded token, plus the analyzer's per-token workspace.

Let *N* be the number of query nodes, *D* their depth and *V* the number of vector
lexemes. A visited operand costs O(log V + K) lexeme comparisons for a binary search
and *K* adjacent prefix candidates. Each comparison costs up to the lengths of the
compared terms. Weight filtering adds linear work in the positions inspected. When
a positional prefix spans multiple lexemes, sorting and deduplication take O(P log P)
for *P* matched positions. Each positional join scans its two child lists once. Matching
uses O(D + P + E) live workspace, where *E* is the total capacity of intermediate
endpoint lists live in the current joins. Vector and query values remain immutable.

`Rank` uses O(N) working storage and one operand sort. The sort is linear on ordered
input, O(N log N) on average, and O(N²) in the worst case of PostgreSQL's pivot selection.
For *T* distinct operand spellings, lookup adds O(T log V) comparisons plus comparisons
for matching lexemes. Frequency work is linear in the visited occurrences. Proximity
work is linear in the number of position pairs compared, potentially quadratic in
the number of occurrences. The length normalization flags additionally visit all *V* lexemes.

For `RankCoverDensity`, let *H* count the associations between query operand occurrences
and matching weighted vector positions. Building the cover input requires one lookup
per operand, a scan of positions in matching lexemes and an O(H log H) sort. A single
rank call allocates O(N + H) bytes in total. Before scanning, an iterative traversal
reserves a frame stack by depth and one cursor per positional binary operator
occurrence. Each cursor borrows its operand lists or reads the current endpoint of
a child cursor. It advances only when its parent requests the next endpoint. An
explicit stack drives these reads. Boolean-only queries require no cursors. Each
operand's scan buffer retains at most 16,383 distinct positions. Every forward
or backward step reuses this storage without allocation, adds the current
occurrence's operand associations and evaluates the query. The work depends on how
many steps the covers overlap, the matcher work at each step, and the sum of the
cover widths for scoring. Starting a scan resets O(N) counters. Simple one-term
covers visit each occurrence in each direction once. All tree and cover walks use
explicit stacks or loops.

## Query allocation bounds

The managed tests warm each operation, measure allocated bytes on the current
thread five times and retain the minimum. The figures below were measured on
Windows ARM64. The ceilings also hold on Linux x64.
The parser cases use 32 repeated expressions or text fragments.
The small execution cases use a weighted prefix inside a phrase and a second
alternative. The larger cases distribute 5,000 positions evenly among 20 query
terms. The assertions bound bytes allocated.

| Operation | Measured bytes | Test ceiling in bytes |
|---|---:|---:|
| Operator reader | 10,408 | 26,100 |
| Plain reader | 22,488 | 56,300 |
| Phrase reader | 22,488 | 56,300 |
| Web reader | 17,576 | 44,000 |
| Lucene reader | 28,392 | 71,000 |
| Match | 1,008 | 2,300 |
| Frequency rank | 352 | 880 |
| Cover-density rank | 6,640 | 16,600 |
| Cover-density rank, 20-term AND | 308,856 | 772,200 |
| Cover-density rank, 20-term OR | 308,856 | 772,200 |
| Cover-density rank, 20-term phrase | 311,152 | 777,900 |

Source headers on the adapted query, match, rank and sort code identify their
PostgreSQL REL_17_11 files. `docs/POSTGRESQL_LICENSE.txt` contains the upstream
`COPYRIGHT` text followed by the sort template's BSD notice. It ships at
`licenses/Database.Types.Text/POSTGRESQL_LICENSE.txt` in Text's package, both
App.Database framework packs and the `Assimalign.Cohesion.Sdk.Database` package.
[PostgreSQL REL_17_11 notice](https://github.com/postgres/postgres/blob/REL_17_11/COPYRIGHT) · [Operand sort origin and conditions](https://github.com/postgres/postgres/blob/REL_17_11/src/include/lib/sort_template.h#L64-L105)
