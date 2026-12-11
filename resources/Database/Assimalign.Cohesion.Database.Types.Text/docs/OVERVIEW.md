# Database.Types.Text

`Assimalign.Cohesion.Database.Types.Text` owns full-text analysis, vector and
query values, matching and document-local ranking for Database (#1626). It depends
only on `Database.Types`. The Database root
aggregates it; Text never references that root, an engine, storage, or a language.

`TextAnalyzer.Simple` is the default: split Unicode letter/decimal-digit runs with marks continuing open words and
apply Types' pinned simple case fold. `TextAnalyzer.English` additionally removes
the 127 Snowball English stop words and applies an in-house C# Porter2 stemmer.
Both preserve accents by default. The following query uses the same accent-folding
English descriptor for the document and the phrase.

```csharp
var descriptor = TextAnalyzerDescriptor.Create("english", 1, foldAccents: true);
var analyzer = TextAnalyzer.Create(descriptor);
TextVector value = analyzer.Analyze("The café runners were running.");
TextQuery query = TextQuery.ParsePhrase(analyzer, "cafe runners");
bool matches = query.Matches(value);
float score = query.RankCoverDensity(value, TextRankNormalization.RankPlusOne);
```

Persist the descriptor's exact `Name`, `Version`, and `FoldAccents` beside any data
derived from it. Resolving an unavailable name or version raises `TextException`
with a model-independent code. The model must refuse or rebuild its index;
Text does not silently upgrade the descriptor.

`TextVector`, `TextLexeme`, and `TextPosition` provide immutable, structurally
comparable tsvector values with weighted positions and bounded payloads. Explicit
construction performs no analysis. Positions retain stop-word gaps and clamp at
16,383. `TextWeight.D` is the default. The [design](DESIGN.md) records PostgreSQL
17 oracle results, tokenizer departures, limits, version fingerprints, allocation
bounds, licensing and AOT behavior.

`TextQuery.Parse` reads PostgreSQL operator syntax. `ParsePlain`, `ParsePhrase`,
`ParseWeb` and `ParseLucene` read plain text, a phrase, websearch input and
Lucene query-string syntax respectively. Each applies the supplied analyzer.
`TextQueryNode.Create` supports
explicit construction, and `TextQuery.ParseCanonical` reads rendered results.
`Matches`, `Rank` and `RankCoverDensity` operate on a single vector in memory.
Both rank functions default to D, C, B and A weights of 0.1, 0.2, 0.4 and 1.
The overloads taking `ReadOnlySpan<float>` use the first four supplied weights
in that order. Negative values and NaN select the slot's default. Fewer than
four weights or a selected weight above one raises `InvalidRankWeights`.
Combine `TextRankNormalization` flags to apply several normalization factors.
Database.Indexing owns compressed posting storage and physical ranking counters.
Index-wide BM25 and SQL, OQL and GQL integration belong to #1626.

The ordinary test project runs without PostgreSQL or a local packed SDK. Its
checked-in oracle data was captured from PostgreSQL 17.11. The NativeAOT guard is
`samples/Assimalign.Cohesion.Database.Types.Text.AotSample`. Its twelve checks
cover analysis, folding, descriptor refusal, immutable values, each query reader,
matching and both ranks.
