#requires -Version 7.0
<#
.SYNOPSIS
Captures the IX-T2 full-text oracle from a running PostgreSQL 17.11 container.
.DESCRIPTION
Run with pwsh ./scripts/resources/Database/Generate-TextQueryOracle.ps1 [-Container text-oracle]
[-OutputDirectory path]. -ListOnly builds and checks all inputs without invoking Podman or writing files.
Capture uses one psql session to check the server and one read-only transaction per fixture.
Use the same PostgreSQL image, UTF8 database and initialization locale for both captures.
The version probe prints the database locale metadata. Capture prints each finished file's SHA-256.
No container is created, started or stopped.

The default directory is resources/Database/Assimalign.Cohesion.Database.Types.Text/tests/TestObjects.
Each UTF-8 TSV has a header, one physical LF-terminated line per input, and no BOM. In every field,
backslash, tab, LF and CR are encoded as \\, \t, \n and \r. The whole field \N means SQL NULL.
An empty field is the empty string. Decode the null marker first, then escapes left to right.
Rows follow the input declaration order. For queries and departures the key is (case_id, function,
config). The other files use case_id. All values in the result and diagnostic columns come from psql.

QueryPostgres17.tsv: case_id, function, config, input, result, sqlstate, message.
QueryDeparturePostgres17.tsv: same columns. Captures the PostgreSQL side for tokenizer and folding
comparisons, including agreement controls. The operator reader receives a quoted operand.
QueryLimitPostgres17.tsv: case_id, function, config, input_sql, result_rle, sqlstate, message_rle.
input_sql is the exact PostgreSQL expression yielding the input text. Empty config denotes a literal
tsquery cast. After TSV decoding, undo RLE in the two named fields: ~~ is one tilde, and ~N:c is N
copies of the ASCII character c (decimal N, at least 32). All other characters are literal. This
preserves the full canonical value and the full error message, including input quoted by the server.
QueryMatchPostgres17.tsv: case_id, vector, query, canonical_vector, canonical_query, matched,
sqlstate, message. Both inputs are literals cast directly, without analysis.
QueryRankPostgres17.tsv: case_id, vector, query, weights, normalization, rank, rank_bits,
rank_sqlstate, rank_message, rank_cd, rank_cd_bits, rank_cd_sqlstate, rank_cd_message.
NULL weights selects the overload with default weights. Each rank has its own outcome. Text uses
PostgreSQL real output with extra_float_digits=3. Bits are eight network-order hexadecimal digits.
On success sqlstate and message are NULL. On error the affected result fields are NULL, sqlstate
is the five-character server code and message is MESSAGE_TEXT. Notices are suppressed.
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()][string] $Container = 'text-oracle',
    [string] $OutputDirectory = (Join-Path $PSScriptRoot '../../../resources/Database/Assimalign.Cohesion.Database.Types.Text/tests/TestObjects'),
    [switch] $ListOnly
)
$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false, $true)

function Add-QueryInputs {
    param($Queries, $Departures)

    $functions = 'to_tsquery', 'plainto_tsquery', 'phraseto_tsquery', 'websearch_to_tsquery'
    $configs = 'simple', 'english'
    $invariant = [Globalization.CultureInfo]::InvariantCulture
    $common = [ordered]@{
        'empty' = ''
        'space' = '    '
        'whitespace' = "`t`r`n "
        'one' = 'fox'
        'case-stems' = 'RUNNING'
        'surrounding-space' = '   RUNNERS   '
        'repeated' = 'fox fox fox'
        'interleaved' = 'cat fox cat fox'
        'stop-only' = 'the'
        'stop-chain' = 'the and a'
        'stop-initial' = 'the and fox'
        'stop-final' = 'fox the and'
        'stop-middle' = 'fox the and cat'
        'stop-edges-and-middle' = 'the red and the fox or the'
        'whitespace-mixed' = "fox`tcat`r`nown`nmouse"
        'literal-backslash' = 'fox\cat'
        'punctuation' = ',;?!'
        'punctuation-split' = 'fox, cat; owl'
        'quoted-phrase' = '"quick brown fox"'
        'double-operator' = 'fox && cat'
        'stray-close' = 'fox )'
        'unterminated-quote' = '"red fox'
        'negative' = '-fox'
        'latin-nfc' = 'café'
        'latin-nfd' = "nai$([char]0x0308)ve"
        'nonlatin' = '中文 日本語 Привет مرحبا'
        'supplementary' = '𐐀'
        'marks' = 'हिन्दी كَتَبَ שָׁלוֹם'
        'ascii-and-nonascii-digits' = 'abc123 ١٢٣ １２３'
        'digit-and-stemming' = 'covid19s 4wheeling mp3players abc١٢٣s'
    }
    $operators = [ordered]@{
        'not' = '!fox'
        'consecutive-not' = '!!!fox'
        'zero-distance' = 'fox <0> cat'
        'one-distance' = 'fox <1> cat'
        'two-distance' = 'fox <2> cat'
        'distance-leading-zeros' = 'fox<0002>cat'
        'parentheses' = '(((fox)))'
        'all-operators' = '!fox <-> cat & owl | rat'
        'not-group' = '!(fox | !cat)'
        'not-phrase-left' = '!fox <-> cat'
        'not-phrase-right' = 'fox <-> !cat'
        'not-whole-phrase' = '!(fox <-> cat)'
        'weighted-phrase' = 'fox:AB <2> cat:*DC'
        'quoted-word' = "'Fox'"
        'quoted-spaces' = "'the running and the jumping cat'"
        'quoted-vanishes' = "'the and'"
        'quoted-modifiers' = "'red and blue':*AD"
        'quoted-punctuation' = "'fox&cat|rat'"
        'quoted-quote-doubled' = "'dog''s bone' & fox"
        'quoted-quote-escaped' = "'dog\'s bone' & fox"
        'quoted-backslash' = "'red\\blue' & fox"
        'escaped-space' = 'red\ fox'
        'escaped-and' = 'cat\&dog'
        'escaped-parens' = 'red\(fox\)'
        'quoted-newline' = "'red`n`tfox'"
        'mixed-case-suffix' = 'fox:cBaD*'
        'repeated-suffix' = 'fox:**aaDD**'
        'empty-suffix' = 'fox:'
        'bad-suffix' = 'fox:AX'
        'space-in-suffix' = 'fox: A'
        'two-colons' = 'fox::A'
        'suffix-without-operand' = ':*A'
        'bare-and' = '&'
        'bare-or' = '|'
        'bare-not' = '!'
        'bare-phrase' = '<->'
        'double-or' = 'fox || cat'
        'double-phrase' = 'fox<-><->cat'
        'infix-not' = 'fox ! cat'
        'leading-or' = '| fox'
        'trailing-and' = 'fox &'
        'adjacent-operands' = 'fox cat'
        'adjacent-groups' = '(fox)(cat)'
        'empty-group' = '()'
        'unclosed-group' = '((fox)'
        'empty-quoted' = "''"
        'unclosed-operand' = "'red fox"
        'dangling-escape' = 'fox\'
        'incomplete-distance' = 'fox <2 cat'
        'quoted-distance' = "fox <'2'> cat"
        'negative-distance' = 'fox <-2> cat'
        'missing-distance' = 'fox <> cat'
        'nondecimal-distance' = 'fox <1.5> cat'
        'distance-with-spaces' = 'fox < 2 > cat'
        'integer-overflow' = 'fox <9999999999999999999999> cat'
        'stop-negation' = '!the'
        'stop-nested-negation' = '!(the | cat)'
        'stop-in-left-subtree' = '(cat <2> the) <3> fox'
        'stop-in-right-subtree' = 'cat <2> (the <3> fox)'
        'stop-between-groups' = '(cat <2> the) <3> (and <4> fox)'
        'stop-only-subtree' = 'cat <-> (the & and) <-> fox'
        'stop-under-negated-phrase' = 'cat <2> !(the <3> fox)'
        'stop-under-boolean-phrase' = '(cat <2> the) <3> (fox | rat)'
        'stop-vanishing-branch' = '(the & and) | (of <2> the)'
    }
    # All weight subsets, with and without prefix. The empty mask covers the unmodified operand.
    foreach ($mask in 0..15) {
        $letters = ''
        foreach ($bit in 0..3) {
            if (($mask -band (1 -shl $bit)) -ne 0) { $letters += 'ABCD'[$bit] }
        }
        foreach ($prefix in '', '*') {
            $suffix = $prefix + $letters
            $key = 'weights-' + $mask.ToString('D2', $invariant)
            if ($prefix) { $key += '-prefix' }
            $operators[$key] = if ($suffix) { 'fox:' + $suffix } else { 'fox' }
        }
    }
    # Compare default binding with explicit left and right grouping for every operator pair.
    $binary = [ordered]@{ 'and' = '&'; 'or' = '|'; 'phrase' = '<->'; 'distance' = '<3>' }
    foreach ($left in $binary.GetEnumerator()) {
        $first = $left.Value
        $operators["stop-left-$($left.Key)"] = "the $first fox"
        $operators["stop-right-$($left.Key)"] = "fox $first the"
        $operators["stop-both-$($left.Key)"] = "the $first and"
        foreach ($right in $binary.GetEnumerator()) {
            $second = $right.Value
            $pair = $left.Key + '-' + $right.Key
            $operators["bind-$pair"] = "fox $first cat $second rat"
            $operators["left-$pair"] = "(fox $first cat) $second rat"
            $operators["right-$pair"] = "fox $first (cat $second rat)"
        }
    }
    $web = [ordered]@{
        'or-lower' = 'fox or cat'
        'or-upper' = 'fox OR cat'
        'or-mixed' = 'fox oR cat'
        'or-alone' = 'OR'
        'or-at-start' = 'OR fox'
        'or-at-end' = 'fox OR'
        'or-doubled' = 'fox OR OR cat'
        'or-at-word-start' = 'fox orchard cat'
        'or-before-digit' = 'fox OR2 cat'
        'or-before-underscore' = 'fox OR_cat'
        'or-before-mark' = "fox OR$([char]0x0308)cat"
        'or-before-nonlatin' = 'fox OR猫'
        'or-before-punctuation' = 'fox OR, cat'
        'or-before-quote' = 'fox OR"brown cat"'
        'implicit-and-or' = 'fox owl OR cat rat'
        'excluded-phrase' = 'fox -"red cat" OR -owl'
        'only-minus' = '-'
        'trailing-minus' = 'fox -'
        'separate-minus' = '- fox - cat'
        'double-minus' = '--fox'
        'separated-negatives' = 'fox -cat -owl'
        'quoted-or-minus' = '"red OR -fox"'
        'quoted-gaps' = '"the red and the fox of"'
        'quoted-only-stops' = '"of the" OR "and the"'
        'quoted-with-extra-quote' = '"red fox""cat"'
        'unmatched-quote' = 'owl -"cat and fox'
        'empty-phrase' = 'fox "" cat'
        'ignored-operators' = '(!foo && bar) || | quux'
        'ignored-phrase-syntax' = 'cat <-> fox'
        'ignored-suffixes' = 'fox:AB* owl:*D'
        'stray-syntax' = '(( )) && ! | - "'
    }
    # Use identical spellings for all four readers, including syntax a reader treats as ordinary text.
    foreach ($config in $configs) {
        foreach ($name in $functions) {
            foreach ($group in $common, $operators, $web) {
                foreach ($case in $group.GetEnumerator()) {
                    $Queries.Add([string[]]@($case.Key, $name, $config, $case.Value))
                }
            }
        }
    }

    # The operator reader needs a single quoted operand so it passes the entire example to analysis.
    $examples = [ordered]@{
        'url' = 'https://example.com/a?q=1'
        'email' = 'User.Name@example.com'
        'host' = 'www.example.com'
        'path' = '/usr/local/bin'
        'hyphen' = 'state-of-the-art'
        'numbers' = '-12 +3 4.50 1e3'
        'xml' = '<title>Blue</title> &amp; red'
        'separators' = 'hello_world foo/bar foo.bar'
        'apostrophe' = "can't dog's O'Reilly"
        'multilingual' = '中文 日本語 한국어 Привет κόσμος مرحبا'
        'marks-and-folding' = "cafe$([char]0x0301) naïve İSTANBUL Σ ς ẞ 𐐀"
        'long-s-stop' = 'ſo'
        'micro' = '5µm'
        'cherokee' = 'ᎠᎡᎢ'
        'leading-alphabetic-mark' = '◌ि'
        'leading-mark-word' = 'िa'
        'spacing-mark' = 'a𝅥b'
        'unicode17' = '𲎰'
        'enclosing-mark' = 'a⃝z'
        'format-mark' = "a$([char]0x200D)b"
        'leading-nonalphabetic-mark' = "$([char]0x0308)a"
        'width-folding' = 'ＡＢＣ１２３'
        'hangul' = '한국어'
        'snowball-1000' = ('a' * 999) + 's'
        'snowball-1001' = ('a' * 1000) + 's'
        'fold-to-2047' = 'Ⱦ' + ('a' * 2044) + ' z'
        'fold-to-2048' = 'ȾȾ' + ('a' * 2042) + ' z'
        'nfc-stem-cutoff' = ('é' * 400) + 'ing'
        'nfd-stem-cutoff' = ("e$([char]0x0301)" * 400) + 'ing'
        'nfc-token-cutoff' = ('é' * 1000) + ' z'
        'nfd-token-cutoff' = ("e$([char]0x0301)" * 1000) + ' z'
    }
    # Exercise every simple-case-fold exception/range recorded in the Text DESIGN. Attach
    # scalars to letters so a combining mark is seen inside a token by both tokenizers.
    $foldRanges = @(
        (0x00B5..0x00B5), (0x017F..0x017F), (0x0345..0x0345), (0x03C2..0x03C2),
        (0x03D0..0x03D1), (0x03D5..0x03D6), (0x03F0..0x03F1), (0x03F5..0x03F5),
        (0x13A0..0x13F5), (0x13F8..0x13FD), (0x1C80..0x1C88), (0x1E9B..0x1E9B),
        (0x1FBE..0x1FBE), (0x1FD3..0x1FD3), (0x1FE3..0x1FE3), (0xAB70..0xABBF),
        (0xFB05..0xFB05)
    )
    foreach ($range in $foldRanges) {
        $words = foreach ($code in $range) { 'q' + [char]::ConvertFromUtf32($code) + 'z' }
        $examples['fold-' + $range[0].ToString('X4', $invariant)] = $words -join ' '
    }
    foreach ($case in $examples.GetEnumerator()) {
        foreach ($config in $configs) {
            foreach ($name in $functions) {
                $raw = $case.Value
                if ($name -ceq 'to_tsquery') {
                    $raw = "'" + $raw.Replace('\', '\\').Replace("'", "''") + "'"
                }
                $Departures.Add([string[]]@($case.Key, $name, $config, $raw))
            }
        }
    }
}

function Add-LimitInputs {
    param($Limits)

    $queryFunctions = @('tsquery', 'to_tsquery', 'plainto_tsquery', 'phraseto_tsquery', 'websearch_to_tsquery')
    $operatorFunctions = @('tsquery', 'to_tsquery')
    # Each compact SQL expression is also the exact, executable recipe stored in the TSV.
    $addCase = {
        param([string] $Name, [string] $Expression, [string[]] $Functions, [string[]] $Configs)
        foreach ($functionName in $Functions) {
            $configsForFunction = $Configs
            if ($functionName -ceq 'tsquery') { $configsForFunction = @('') }
            foreach ($config in $configsForFunction) {
                $id = if ($config) { "$Name/$functionName/$config" } else { "$Name/$functionName" }
                $Limits.Add([string[]]@($id, $functionName, $config, $Expression))
            }
        }
    }
    $both = @('simple', 'english')

    foreach ($bytes in '2045', '2046', '2047', '2048') {
        & $addCase "operand-ascii-$bytes" "repeat('x', $bytes)" $queryFunctions $both
    }
    & $addCase 'operand-utf8-2046' 'repeat(chr(233), 1023)' $queryFunctions $both
    & $addCase 'operand-utf8-2047' "repeat(chr(233), 1023) || 'x'" $queryFunctions $both
    # U+023E occupies two UTF-8 bytes. Case folding this scalar can grow the analyzed operand.
    & $addCase 'operand-before-fold-2046' "chr(574) || repeat('x', 2044)" $queryFunctions $both

    # All configurations preserve the lengths of these three runs of consonants.
    # 512 * (2046 + 1) = 1048064. The middle operand also takes one terminating byte.
    foreach ($edge in @(
        @{ Offset = '1048573'; Middle = '508'; Final = '1' },
        @{ Offset = '1048574'; Middle = '509'; Final = '1' },
        @{ Offset = '1048574'; Middle = '509'; Final = '2046' },
        @{ Offset = '1048575'; Middle = '510'; Final = '1' }
    )) {
        $expression = "repeat(repeat('x', 2046) || ' & ', 512) || repeat('b', $($edge.Middle)) || ' & ' || repeat('z', $($edge.Final))"
        & $addCase "operand-start-$($edge.Offset)-final-$($edge.Final)" $expression $queryFunctions $both
    }

    foreach ($distance in '0', '1', '16383', '16384', '16385', '99999999999999999999999') {
        & $addCase "distance-$distance" "'fox <$distance> dog'" $queryFunctions $both
    }
    # Distances on either side of the stop word add during cleanup, after parsing the two operators.
    foreach ($distances in @(
        @{ Left = '8192'; Right = '8192' },
        @{ Left = '16384'; Right = '1' },
        @{ Left = '16384'; Right = '16383' },
        @{ Left = '16384'; Right = '16384' }
    )) {
        $expression = "'fox <$($distances.Left)> the <$($distances.Right)> dog'"
        & $addCase "distance-sum-$($distances.Left)-$($distances.Right)" $expression $operatorFunctions $both
    }

    foreach ($depth in '32', '64', '128', '256', '200000', '250000') {
        & $addCase "nested-parentheses-$depth" "repeat('(', $depth) || 'fox' || repeat(')', $depth)" $operatorFunctions $both
    }
    foreach ($count in '31', '32', '33', '128', '200000', '250000') {
        & $addCase "consecutive-not-$count" "repeat('!', $count) || 'fox'" $operatorFunctions $both
    }
    foreach ($count in '31', '32', '33', '200000') {
        & $addCase "consecutive-minus-$count" "repeat('-', $count) || 'fox'" @('websearch_to_tsquery') $both
    }
    foreach ($count in '256', '2048') {
        & $addCase "left-chain-$count" "repeat('fox & ', $count) || 'dog'" $operatorFunctions $both
        & $addCase "right-chain-$count" "repeat('fox & (', $count) || 'dog' || repeat(')', $count)" $operatorFunctions $both
    }

    foreach ($count in '254', '255', '256', '257') {
        & $addCase "repeated-term-$count" "rtrim(repeat('fox ', $count))" @('plainto_tsquery', 'phraseto_tsquery') $both
    }
    # Leading English stop words drive the analyzer's position counter to its upper boundary,
    # with only three surviving lexical tokens. Quoting keeps them inside one analyzed operand.
    foreach ($count in '16380', '16381', '16382', '16383', '16384') {
        $body = "repeat('the ', $count) || 'fox fox dog'"
        & $addCase "position-saturation-$count" $body @('plainto_tsquery', 'phraseto_tsquery') @('english')
        & $addCase "position-saturation-$count" "chr(39) || $body || chr(39)" @('to_tsquery') @('english')
        & $addCase "position-saturation-$count" "chr(34) || $body || chr(34)" @('websearch_to_tsquery') @('english')
    }
}

function Add-VectorQueryInputs {
    param($Matches, $Ranks)

    $culture = [Globalization.CultureInfo]::InvariantCulture
    # A raw tsvector can hold 256 positions for one lexeme, and its largest
    # position is 16383. Exercise both on a vector with an adjacent end pair.
    $positionList = foreach ($index in 1..255) { $index.ToString($culture) }
    $capped = 'a:' + ($positionList -join ',') + ',16383A b:2B,254C,16382'
    $weighted = 'a:1D,3A,6B,9C,15A ab:1B,4C,6A abc:4A,10D b:2A,4D,7B,11C c:3B,6D,12A'
    $sparse = 'a:1,5B,30,200A,12000C ab:60B,15000 b:5A,31B,103,199,12002 c:7C,100,12003A'
    $mixed = 'a ab:2A,9 abc:5,12B b:3C,6B,10 c'

    $matchVectors = [ordered]@{
        empty = ''; first = 'a:1'; absent = 'x:3A'; adjacent = 'a:1 b:2 c:3'
        reversed = 'a:3 b:2 c:1'; gap = 'a:1 b:3 c:6'; same = 'a:7A b:7C c:7B'
        weighted = $weighted; sparse = $sparse; stripped = 'a ab b'; mixed = $mixed
        'prefix-stripped-last' = 'a:1A,4 ab:2C abc b:2,5'
        'without-exact-prefix' = 'ab:2C,5D abc:1A,5B abcd:1C b:2,3'
        edge = 'a:1,16382 b:16383A c:2'; capped = $capped
    }
    $matchQueries = [ordered]@{
        empty = ''; term = 'a'; missing = 'z'; prefix = 'a:*'; 'prefix-miss' = 'z:*'
        'prefix-weight' = 'a:*A'; 'prefix-weights' = 'a:*CD'; weight = 'a:B'
        not = '!a'; 'not-absent' = '!z'; 'double-not' = '!!a'
        and = 'a & b'; or = 'a | b'; 'and-not' = 'a & !b'; 'or-not' = 'a | !b'
        'distance-zero' = 'a <0> b'; adjacent = 'a <-> b'; 'distance-two' = 'a <2> b'
        'distance-max' = 'a <16384> b'; 'distance-feasible-edge' = 'a <16382> b'
        repeated = 'a <-> a'; 'repeated-same' = 'a <0> a'; 'repeated-gap' = 'a <2> a'
        'phrase-weight' = 'a:A <-> b:C'; 'phrase-prefix' = 'a:* <-> b'
        'phrase-prefix-weight' = 'a:*A <-> b'; 'prefix-both' = 'a:* <0> a:*BC'
        'outer-not' = '!(a <-> b)'; 'left-not' = '!a <-> b'; 'right-not' = 'a <-> !b'
        'both-not' = '!a <2> !b'; 'zero-both-not' = '!a <0> !b'; 'not-of-inner-not' = '!(!a <-> b)'
        'not-absent-at-edge' = '!z <16384> b'; 'negated-prefix' = '!(a:* <-> b)'
        'phrase-under-or' = '(a <-> b) | c'; 'phrase-under-and' = '(a <-> b) & c'
        'or-in-phrase' = '(a | b) <-> c'; 'and-in-phrase' = '(a & b) <-> c'
        'different-widths-or' = '(a | (b <-> c)) <2> a'
        'different-widths-and' = '(a & (b <-> c)) <2> a'
        'complement-in-or' = '(a | !b) <-> c'; 'complement-in-and' = '(a & !b) <-> c'
        'complements-in-or' = '(!a | !b) <-> c'; 'complements-in-and' = '(!a & !b) <-> c'
        'negated-inner-phrase' = '!(a <2> b) <-> c'; 'left-phrase' = '(a <-> b) <2> c'
        'right-phrase' = 'a <-> (b <2> c)'; 'right-and' = 'a & (b & c)'; 'right-or' = 'a | (b | c)'
        'prefix-or-unknown' = '(a:* | b) <-> c'; 'prefix-and-unknown' = '(a:* & b) <-> c'
    }
    foreach ($vector in $matchVectors.GetEnumerator()) {
        foreach ($query in $matchQueries.GetEnumerator()) {
            $Matches.Add([string[]]@("$($vector.Key)/$($query.Key)", $vector.Value, $query.Value))
        }
    }
    # Isolate each bit of every nonempty weight mask on exact and prefix lookups.
    $letters = 'ABCD'
    foreach ($mask in 1..15) {
        $suffix = ''
        for ($bit = 0; $bit -lt 4; $bit++) {
            if ($mask -band (1 -shl $bit)) { $suffix += $letters[$bit] }
        }
        foreach ($weight in $letters.ToCharArray()) {
            $Matches.Add([string[]]@("mask/$weight/$suffix/exact", "a:1$weight", "a:$suffix"))
            $Matches.Add([string[]]@("mask/$weight/$suffix/prefix", "ab:1$weight", "a:*$suffix"))
        }
    }
    $supplementary = [char]::ConvertFromUtf32(0x10428)
    $quotedTerms = [ordered]@{
        space = "'two words'"; quote = "'isn''t'"; backslash = "'one\\two'"
        tab = "'a`tb'"; newline = "'a`nb'"; 'null-marker' = "'\\N'"
        'carriage-return' = "'a`rb'"; supplementary = "'$supplementary'"
        operators = "'!:&|<->'"; colon = "'a:b'"
    }
    foreach ($term in $quotedTerms.GetEnumerator()) {
        $Matches.Add([string[]]@("explicit/$($term.Key)", ($term.Value + ':1A'), $term.Value))
    }
    foreach ($operator in '&', '|') {
        $name = if ($operator -eq '&') { 'and' } else { 'or' }
        $terms = foreach ($index in 1..64) { 'term' + $index.ToString($culture) }
        $Matches.Add([string[]]@("wide/$name", 'term1:1 term64:64', ($terms -join " $operator ")))
    }

    $rankVectors = [ordered]@{
        empty = ''; short = 'a:1 b:2'; weighted = $weighted; sparse = $sparse
        stripped = 'a ab b'; mixed = $mixed; capped = $capped
        overlap = 'a:1A,2B,3C,4D,5,7,10 ab:2A,3C,6,8 b:2B,3C,4D,6,9 c:1,5,6,10'
    }
    $rankQueries = [ordered]@{
        empty = ''; one = 'a'; and = 'a & b'; or = 'a | b'; phrase = 'a <-> b'
        distance = 'a <2> b'; prefix = 'a:*'; 'prefix-weight' = 'a:*AC'
        'not-only' = '!b'; 'and-not' = 'a & !b'; 'nested-cover' = '(a <-> b) | (c <2> a)'
        'overlapping-operands' = 'a:* & (a:A | ab)'; 'repeated' = 'a <2> a'
    }
    $weightSets = [ordered]@{
        default = $null; equal = '{1,1,1,1}'; fractional = '{0.013,0.237,0.641,0.923}'
        'zero-slot' = '{1,0.25,0,0.75}'
    }
    # Each non-combined flag and their union cross the entire grid. Below, a
    # document with overlapping covers crosses all 64 combinations of the bits.
    foreach ($vector in $rankVectors.GetEnumerator()) {
        foreach ($query in $rankQueries.GetEnumerator()) {
            foreach ($weights in $weightSets.GetEnumerator()) {
                foreach ($flags in 0, 1, 2, 4, 8, 16, 32, 63) {
                    $normalization = $flags.ToString($culture)
                    $id = "$($vector.Key)/$($query.Key)/$($weights.Key)/$normalization"
                    $Ranks.Add([object[]]@($id, $vector.Value, $query.Value, $weights.Value, $normalization))
                }
            }
        }
    }
    foreach ($flags in 0..63) {
        foreach ($weights in $weightSets.GetEnumerator()) {
            $normalization = $flags.ToString($culture)
            $id = "all-flags/$($weights.Key)/$normalization"
            $Ranks.Add([object[]]@($id, $rankVectors.overlap, 'a:* <-> (a | b)', $weights.Value, $normalization))
        }
    }
    $weightEdges = [ordered]@{
        short = '{0.5,0.5,0.5}'; empty = '{}'; multidimensional = '{{0.1,0.2},{0.4,1}}'
        null = '{0.1,0.2,NULL,1}'; 'extra-null' = '{0.1,0.2,0.4,1,NULL}'
        extra = '{0.1,0.2,0.4,1,42}'; 'above-one' = '{0.1,1.0001,0.4,1}'
        negative = '{-1,0.5,0.25,0.125}'; 'negative-infinity' = '{-Infinity,0.5,0.25,0.125}'
        infinity = '{Infinity,0.5,0.25,0.125}'; nan = '{NaN,0.5,0.25,0.125}'; zeros = '{0,0,0,0}'
        'nonstandard-lower-bound' = '[0:3]={0.1,0.2,0.4,1}'
    }
    foreach ($weights in $weightEdges.GetEnumerator()) {
        $Ranks.Add([object[]]@("weight-edge/$($weights.Key)", $weighted, 'a & b', $weights.Value, '0'))
    }
    foreach ($flags in '64', '65', '127', '-1', '-2147483648', '2147483647') {
        $Ranks.Add([object[]]@("normalization-edge/$flags", $weighted, 'a & b', $null, $flags))
    }
    # Keep the large prefix-position union out of the Cartesian grid. An
    # absent final conjunct makes the cover scan visit every input position.
    $terms = for ($start = 1; $start -le 16383; $start += 256) {
        $numbers = foreach ($position in $start..([Math]::Min($start + 255, 16383))) {
            $position.ToString($culture)
        }
        'pre' + $start.ToString('D5', $culture) + ':' + ($numbers -join ',')
    }
    $Ranks.Add([object[]]@('cover/position-buffer', ($terms -join ' '), 'pre:* & absent', $null, '0'))
    foreach ($query in 'a:A | a:D', 'a:D | a:A', 'a:* & a', 'a & a:*', 'a <0> ab', '!a <-> b',
        'a <-> !b', '!(a <-> b)', 'a <16384> b', 'a & (b | c)', '(a & b) | !c') {
        $Ranks.Add([object[]]@("cover/$query", $weighted, $query, $weightSets.fractional, '4'))
    }
}

function Invoke-OracleSql {
    param([string] $Sql)

    $start = [Diagnostics.ProcessStartInfo]::new()
    $start.FileName = 'podman'
    $start.UseShellExecute = $false
    $start.RedirectStandardInput = $true
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    $start.StandardInputEncoding = $utf8
    $start.StandardOutputEncoding = $utf8
    $start.StandardErrorEncoding = $utf8
    foreach ($argument in 'exec', '-i', '--env', 'PGCLIENTENCODING=UTF8', '--env', 'LC_ALL=C',
        '--', $Container, 'psql', '-X', '-qAt', '--no-password', '--pset=pager=off',
        '--set=ON_ERROR_STOP=1', '-U', 'postgres', '-d', 'postgres', '-f', '-') {
        $start.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $start
    try {
        [void]$process.Start()
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        # Write bytes directly. A native PowerShell pipeline can transcode or insert host newlines.
        $inputBytes = $utf8.GetBytes($Sql.Replace("`r`n", "`n") + "`n")
        $pipe = $process.StandardInput.BaseStream
        $writeError = $null
        try { $pipe.Write($inputBytes, 0, $inputBytes.Length) }
        catch [IO.IOException] { $writeError = $_ } # A psql startup error can close stdin before a batch is sent.
        finally { $pipe.Close() }
        $process.WaitForExit()
        $diagnostic = $stderr.GetAwaiter().GetResult()
        $result = $stdout.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) { throw "Podman/psql exited $($process.ExitCode). $diagnostic" }
        if ($writeError) { throw $writeError }
        return $result
    }
    finally { $process.Dispose() }
}

function New-CaptureSql {
    param($Fixture)

    # JSON carries SQL NULL and arbitrary input text. Base64 keeps the DO body, psql backslash
    # commands and the host's physical script line endings independent of those contents.
    $json = ConvertTo-Json -InputObject $Fixture.Rows -Depth 4 -Compress
    $payload = [Convert]::ToBase64String($utf8.GetBytes($json))
    $prepare = ''
    if ($Fixture.Kind -eq 'limits') {
        # Only the expressions constructed by Add-LimitInputs reach this statement.
        $prepare = "EXECUTE 'SELECT (' || (item->>3) || ')' INTO STRICT input_text;"
    }
    elseif ($Fixture.Kind -eq 'query') {
        $prepare = 'input_text := item->>3;'
    }
    if ($Fixture.Kind -in 'query', 'limits') {
        $observe = @'
        BEGIN
            IF item->>1 = 'tsquery' THEN
                query_value := input_text::tsquery;
            ELSE
                cfg := ('pg_catalog.' || (item->>2))::regconfig;
                CASE item->>1
                    WHEN 'to_tsquery' THEN query_value := to_tsquery(cfg, input_text);
                    WHEN 'plainto_tsquery' THEN query_value := plainto_tsquery(cfg, input_text);
                    WHEN 'phraseto_tsquery' THEN query_value := phraseto_tsquery(cfg, input_text);
                    WHEN 'websearch_to_tsquery' THEN query_value := websearch_to_tsquery(cfg, input_text);
                END CASE;
            END IF;
            observed := ARRAY[query_value::text, NULL, NULL];
        EXCEPTION WHEN OTHERS THEN
            observed := ARRAY[NULL, SQLSTATE, SQLERRM];
        END;
'@
    }
    elseif ($Fixture.Kind -eq 'match') {
        $observe = @'
        BEGIN
            vector_value := (item->>1)::tsvector;
            query_value := (item->>2)::tsquery;
            observed := ARRAY[vector_value::text, query_value::text, (vector_value @@ query_value)::text, NULL, NULL];
        EXCEPTION WHEN OTHERS THEN
            observed := ARRAY[NULL, NULL, NULL, SQLSTATE, SQLERRM];
        END;
'@
    }
    else {
        $observe = @'
        observed := ARRAY[]::text[];
        FOR variant IN 1..2 LOOP
            BEGIN
                vector_value := (item->>1)::tsvector;
                query_value := (item->>2)::tsquery;
                flags := (item->>4)::integer;
                IF item->>3 IS NULL THEN
                    score := CASE variant WHEN 1 THEN ts_rank(vector_value, query_value, flags)
                                          ELSE ts_rank_cd(vector_value, query_value, flags) END;
                ELSE
                    weights := (item->>3)::real[];
                    score := CASE variant WHEN 1 THEN ts_rank(weights, vector_value, query_value, flags)
                                          ELSE ts_rank_cd(weights, vector_value, query_value, flags) END;
                END IF;
                observed := observed || ARRAY[score::text, encode(float4send(score), 'hex'), NULL, NULL];
            EXCEPTION WHEN OTHERS THEN
                observed := observed || ARRAY[NULL, NULL, SQLSTATE, SQLERRM];
            END;
        END LOOP;
'@
    }
    # DO and its named cursor need no stored function, schema, table or catalog writes.
    $body = @'
DO LANGUAGE plpgsql $capture$
DECLARE
    item json;
    ordinal integer := 0;
    input_text text;
    cfg regconfig;
    query_value tsquery;
    vector_value tsvector;
    flags integer;
    weights real[];
    score real;
    observed text[];
    lines text[] := ARRAY[]::text[];
    output_cursor refcursor := 'ix_t2_rows';
BEGIN
    FOR item IN
        SELECT r.value FROM json_array_elements(convert_from(decode('__PAYLOAD__', 'base64'), 'UTF8')::json)
        WITH ORDINALITY AS r(value, seq) ORDER BY r.seq
    LOOP
        ordinal := ordinal + 1;
        __PREPARE__
        __OBSERVE__
        lines := array_append(lines, json_build_array(ordinal, observed)::text);
    END LOOP;
    OPEN output_cursor FOR
        SELECT r.line FROM unnest(lines) WITH ORDINALITY AS r(line, seq) ORDER BY r.seq;
END;
$capture$;
FETCH ALL FROM ix_t2_rows;
COMMIT;
'@
    return $sessionSql + "`n" + $body.Replace('__PREPARE__', $prepare).Replace('__OBSERVE__', $observe).Replace('__PAYLOAD__', $payload)
}

function ConvertTo-TsvField {
    param($Value)
    if ($null -eq $Value) { return '\N' }
    return $Value.Replace('\', '\\').Replace("`t", '\t').Replace("`n", '\n').Replace("`r", '\r')
}

function Compress-LimitField {
    param([string] $Value)
    return [regex]::Replace($Value, '~|([-A-Za-z0-9()!])\1{31,}', {
        param($run)
        if ($run.Value[0] -eq '~') { return '~~' }
        return '~' + $run.Length.ToString([Globalization.CultureInfo]::InvariantCulture) + ':' + $run.Value[0]
    })
}

function Write-ObservedRows {
    param($Fixture, [string] $Response, [IO.TextWriter] $Writer)
    $Writer.WriteLine(($Fixture.Header -join "`t"))
    $reader = [IO.StringReader]::new($Response)
    $successes = [ordered]@{}
    $count = 0
    while ($null -ne ($line = $reader.ReadLine())) {
        $record = [System.Text.Json.JsonDocument]::Parse($line)
        try {
            if ($record.RootElement.GetArrayLength() -ne 2) { throw "Invalid response envelope in $($Fixture.Name)." }
            $fields = $record.RootElement[1]
            if ($count -ge $Fixture.Rows.Count -or $record.RootElement[0].GetInt32() -ne $count + 1 -or
                $fields.GetArrayLength() -ne $Fixture.Header.Count - $Fixture.InputWidth) {
                throw "Unexpected row or column count at row $($count + 1) of $($Fixture.Name)."
            }
            $row = $Fixture.Rows[$count]
            $cells = [Collections.Generic.List[string]]::new()
            foreach ($value in $row) { $cells.Add((ConvertTo-TsvField $value)) }
            if ($Fixture.Kind -eq 'rank') { $operations = 'ts_rank', 'ts_rank_cd' }
            elseif ($Fixture.Kind -eq 'match') { $operations = '@@' }
            else { $operations = ($row[1] + ' ' + $row[2]).TrimEnd() }
            $outcome = 0
            foreach ($operation in $operations) {
                if (!$successes.Contains($operation)) { $successes[$operation] = 0 }
                if ($fields[$outcome].ValueKind -eq [System.Text.Json.JsonValueKind]::String) { $successes[$operation]++ }
                $outcome += 4 # Ranking returns four fields per function.
            }
            for ($i = 0; $i -lt $fields.GetArrayLength(); $i++) {
                $value = $fields[$i].GetString()
                if ($Fixture.Kind -eq 'limits' -and $null -ne $value -and $i -in 0, 2) {
                    $value = Compress-LimitField $value
                }
                $cells.Add((ConvertTo-TsvField $value))
            }
            $Writer.WriteLine(($cells -join "`t"))
            $count++
        }
        finally { $record.Dispose() }
    }
    if ($count -ne $Fixture.Rows.Count) { throw "Incomplete response for $($Fixture.Name): $count rows." }
    foreach ($operation in $successes.GetEnumerator()) {
        if ($operation.Value -eq 0 -or ($Fixture.Kind -eq 'rank' -and $operation.Value -lt 2000)) {
            throw "Insufficient successful observations for $($operation.Key) in $($Fixture.Name): $($operation.Value)."
        }
        Write-Verbose "$($Fixture.Name) $($operation.Key): $($operation.Value) successful observations."
    }
}

$queryInputs = [Collections.Generic.List[object]]::new()
$departures = [Collections.Generic.List[object]]::new()
$limits = [Collections.Generic.List[object]]::new()
$matchInputs = [Collections.Generic.List[object]]::new()
$rankInputs = [Collections.Generic.List[object]]::new()
Add-QueryInputs $queryInputs $departures
Add-LimitInputs $limits
Add-VectorQueryInputs $matchInputs $rankInputs
$queryColumns = 'case_id', 'function', 'config', 'input', 'result', 'sqlstate', 'message'
$fixtures = @(
    @{ Name = 'QueryPostgres17.tsv'; Kind = 'query'; Rows = $queryInputs; InputWidth = 4; Header = $queryColumns }
    @{ Name = 'QueryDeparturePostgres17.tsv'; Kind = 'query'; Rows = $departures; InputWidth = 4; Header = $queryColumns }
    @{ Name = 'QueryLimitPostgres17.tsv'; Kind = 'limits'; Rows = $limits; InputWidth = 4
       Header = 'case_id', 'function', 'config', 'input_sql', 'result_rle', 'sqlstate', 'message_rle' }
    @{ Name = 'QueryMatchPostgres17.tsv'; Kind = 'match'; Rows = $matchInputs; InputWidth = 3
       Header = 'case_id', 'vector', 'query', 'canonical_vector', 'canonical_query', 'matched', 'sqlstate', 'message' }
    @{ Name = 'QueryRankPostgres17.tsv'; Kind = 'rank'; Rows = $rankInputs; InputWidth = 5
       Header = 'case_id', 'vector', 'query', 'weights', 'normalization', 'rank', 'rank_bits', 'rank_sqlstate', 'rank_message',
           'rank_cd', 'rank_cd_bits', 'rank_cd_sqlstate', 'rank_cd_message' }
)
foreach ($fixture in $fixtures) {
    $keys = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($row in $fixture.Rows) {
        $key = if ($fixture.Kind -eq 'query') { $row[0..2] -join '/' } else { $row[0] }
        if ($row.Count -ne $fixture.InputWidth -or !$keys.Add($key)) { throw "Invalid or duplicate input $key in $($fixture.Name)." }
    }
    if ($ListOnly) { Write-Output "$($fixture.Name)  $($fixture.Rows.Count) input rows  1 capture round trip" }
}
if ($ListOnly) {
    Write-Output '5 fixture round trips + 1 shared version check = 6 per capture. ListOnly used 0.'
    return
}

$sessionSql = @'
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL client_encoding = 'UTF8';
SET LOCAL standard_conforming_strings = on;
SET LOCAL default_text_search_config = 'pg_catalog.simple';
SET LOCAL lc_messages = 'C';
SET LOCAL lc_numeric = 'C';
SET LOCAL extra_float_digits = 3;
SET LOCAL client_min_messages = error;
SET LOCAL max_stack_depth = '2MB';
SET LOCAL jit = off;
SET LOCAL statement_timeout = 0;
SET LOCAL transaction_timeout = 0;
SET LOCAL idle_in_transaction_session_timeout = 0;
'@
$probe = @'
BEGIN READ ONLY;
SET LOCAL search_path = pg_catalog;
SET LOCAL client_encoding = 'UTF8';
SET LOCAL lc_messages = 'C';
SHOW server_version;
SELECT current_setting('server_version_num') = '170011' AS pinned \gset
\if :pinned
SELECT json_build_object('version_num', current_setting('server_version_num'), 'build', version(), 'encoding', current_setting('server_encoding'),
    'provider', datlocprovider, 'ctype', datctype, 'collate', datcollate, 'locale', datlocale,
    'locale_version', pg_database_collation_actual_version(oid)) FROM pg_database WHERE datname = current_database();
\endif
COMMIT;
'@
$versionLines = [IO.StringReader]::new((Invoke-OracleSql $probe))
$version = $versionLines.ReadLine()
if (!$version -or !$version.StartsWith('17.11', [StringComparison]::Ordinal)) { throw "Expected PostgreSQL 17.11, got '$version'." }
$metadataLine = $versionLines.ReadLine()
$metadata = ConvertFrom-Json -InputObject $metadataLine
if ($metadata.version_num -cne '170011' -or $metadata.encoding -cne 'UTF8') { throw "Expected PostgreSQL 17.11 with UTF8 server encoding. $metadataLine" }
Write-Output "PostgreSQL $version  $metadataLine"

$destination = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)).FullName
$stage = [IO.Directory]::CreateDirectory((Join-Path $destination ('.ix-t2-' + [Guid]::NewGuid().ToString('N')))).FullName
try {
    foreach ($fixture in $fixtures) {
        $response = Invoke-OracleSql (New-CaptureSql $fixture)
        $stageFile = Join-Path $stage $fixture.Name
        $writer = [IO.StreamWriter]::new($stageFile, $false, $utf8)
        try {
            $writer.NewLine = "`n"
            Write-ObservedRows $fixture $response $writer
        }
        finally { $writer.Dispose() }
        $fixture.Hash = (Get-FileHash -LiteralPath $stageFile -Algorithm SHA256).Hash
    }
    foreach ($fixture in $fixtures) {
        [IO.File]::Move((Join-Path $stage $fixture.Name), (Join-Path $destination $fixture.Name), $true)
        Write-Output "Captured $($fixture.Rows.Count) rows in $($fixture.Name). SHA-256 $($fixture.Hash)"
    }
}
finally {
    foreach ($fixture in $fixtures) { [IO.File]::Delete((Join-Path $stage $fixture.Name)) }
    [IO.Directory]::Delete($stage)
}
