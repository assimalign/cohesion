using System;
using System.Collections.Generic;
using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>Parses the admitted PostgreSQL advanced regular expression grammar.</summary>
[System.Diagnostics.DebuggerDisplay("SqlRegexParser")]
[System.Diagnostics.DebuggerTypeProxy(typeof(SqlRegexParser.DebugView))]
internal sealed class SqlRegexParser
{
    private readonly string _source;
    private readonly bool _skipAdmission;
    private readonly bool _jsonPath;
    private int _at;
    private int _nodes;
    private bool _ignoreCase;
    private bool _lineAnchors;
    private bool _excludeNewline;
    private bool _expanded;
    private bool _quoted;

    internal SqlRegexParser(string source, bool ignoreCase, bool skipAdmission, SqlRegexOptions options = default)
    {
        _source = source;
        _ignoreCase = ignoreCase;
        _skipAdmission = skipAdmission;
        _jsonPath = options.JsonPath;
        _expanded = options.Expanded;
        _quoted = options.Quoted;
        _lineAnchors = options.LineAnchors;
        _excludeNewline = options.ExcludeNewline;
    }

    internal bool RequiresMarkers { get; private set; }
    private bool End => _at == _source.Length;
    private char Current => End ? '\0' : _source[_at];

    internal SqlRegexNode Parse()
    {
        if (!_quoted && !Consume("***:")) { _quoted = Consume("***="); }
        if (!_quoted && _source.AsSpan(_at).StartsWith("(?", StringComparison.Ordinal) &&
            _at + 2 < _source.Length && char.IsAsciiLetter(_source[_at + 2]))
        {
            _at += 2;
            while (!End && Current != ')')
            {
                switch (_source[_at++])
                {
                    case 'c': _ignoreCase = false; break;
                    case 'i': _ignoreCase = true; break;
                    case 'm' or 'n': _lineAnchors = true; _excludeNewline = true; break;
                    case 'p': _lineAnchors = false; _excludeNewline = true; break;
                    case 'w': _lineAnchors = true; _excludeNewline = false; break;
                    case 's': _lineAnchors = false; _excludeNewline = false; break;
                    case 't': _expanded = false; break;
                    case 'x': _expanded = true; break;
                    case 'q': _quoted = true; break;
                    default: throw SqlRegexPattern.Invalid();
                }
            }
            Require(')');
        }
        if (_quoted)
        {
            var literals = new List<SqlRegexNode>();
            while (!End) { literals.Add(Literal(ReadRune())); }
            return Combine(SqlRegexNode.Form.Sequence, literals);
        }
        var tree = ParseChoice(0);
        if (!End) { throw SqlRegexPattern.Invalid(); }
        return tree;
    }

    private SqlRegexNode ParseChoice(int depth)
    {
        var alternatives = new List<SqlRegexNode>();
        do
        {
            var sequence = new List<SqlRegexNode>();
            SkipSpace();
            while (!End && Current is not ('|' or ')'))
            {
                sequence.Add(ParsePiece(depth));
                SkipSpace();
            }
            alternatives.Add(Combine(SqlRegexNode.Form.Sequence, sequence));
        } while (Take('|'));
        return Combine(SqlRegexNode.Form.Choice, alternatives);
    }

    private SqlRegexNode Combine(SqlRegexNode.Form form, List<SqlRegexNode> nodes)
        => nodes.Count == 1 ? nodes[0] : Track(new SqlRegexNode { Shape = form, Children = nodes });

    private SqlRegexNode ParsePiece(int depth)
    {
        SqlRegexNode atom;
        if (Take('('))
        {
            if (!_skipAdmission && depth >= SqlRegexPattern.MaxDepth) { throw SqlRegexPattern.TooComplex(); }
            bool captures = !Take('?');
            if (!captures) { Require(':'); }
            var group = ParseChoice(depth + 1);
            Require(')');
            atom = Track(new SqlRegexNode { Shape = SqlRegexNode.Form.Group, Children = [group], Captures = captures });
        }
        else if (Take('[')) { atom = ParseBracket(); }
        else if (Take('\\')) { atom = ParseEscape(); }
        else if (Take('.'))
        {
            atom = Track(new SqlRegexNode { Shape = SqlRegexNode.Form.Set,
                Kinds = _excludeNewline ? SqlRegexCharacters.All ^ (1UL << (int)SqlRegexCharacters.Kind.LineFeed) : SqlRegexCharacters.All });
        }
        else if (Take('^')) { atom = Anchor(_lineAnchors ? '^' : 'A'); }
        else if (Take('$')) { atom = Anchor(_lineAnchors ? '$' : 'Z'); }
        else
        {
            if (Current is '*' or '+' or '?' || BeginsBound()) { throw SqlRegexPattern.Invalid(); }
            atom = Literal(ReadRune());
        }
        SkipSpace();
        int min, max;
        if (Take('*')) { min = 0; max = -1; }
        else if (Take('+')) { min = 1; max = -1; }
        else if (Take('?')) { min = 0; max = 1; }
        else if (BeginsBound())
        {
            _at++;
            SkipSpace();
            min = Bound();
            max = min;
            if (Take(','))
            {
                SkipSpace();
                max = Current == '}' ? -1 : Bound();
            }
            Require('}');
            if (max >= 0 && max < min) { throw SqlRegexPattern.Invalid(); }
        }
        else { return atom; }
        if (atom.Shape == SqlRegexNode.Form.Constraint) { throw SqlRegexPattern.Invalid(); }
        return Track(new SqlRegexNode
        {
            Shape = SqlRegexNode.Form.Repeat, Children = [atom], Minimum = min, Maximum = max, Lazy = Take('?')
        });
    }

    private bool BeginsBound()
    {
        if (Current != '{') { return false; }
        int original = _at++;
        SkipSpace();
        bool begins = char.IsAsciiDigit(Current);
        _at = original;
        return begins;
    }

    private int Bound()
    {
        if (!char.IsAsciiDigit(Current)) { throw SqlRegexPattern.Invalid(); }
        int number = 0;
        while (char.IsAsciiDigit(Current))
        {
            number = number * 10 + _source[_at++] - '0';
            if (number > SqlRegexPattern.MaxBound) { throw SqlRegexPattern.TooComplex(); }
            SkipSpace();
        }
        return number;
    }

    private SqlRegexNode Anchor(char constraint)
    {
        RequiresMarkers |= constraint is not ('A' or 'Z');
        return Track(new SqlRegexNode { Shape = SqlRegexNode.Form.Constraint, Constraint = constraint });
    }

    private SqlRegexNode ParseEscape()
    {
        if (Current is 'm' or 'M' or 'y' or 'Y' or 'A' or 'Z') { return Anchor(_source[_at++]); }
        if (TryClassEscape(out ulong kinds)) { return Track(new SqlRegexNode { Shape = SqlRegexNode.Form.Set, Kinds = kinds }); }
        return Literal(EscapedRune());
    }

    private bool TryClassEscape(out ulong kinds)
    {
        string? name = Current switch
        {
            'd' or 'D' => "digit", 's' or 'S' => "space", 'w' or 'W' => "word", _ => null
        };
        if (name is null) { kinds = 0; return false; }
        kinds = SqlRegexCharacters.FromName(name, _ignoreCase);
        if (char.IsAsciiLetterUpper(_source[_at++])) { kinds ^= SqlRegexCharacters.All; }
        return true;
    }

    private Rune EscapedRune()
    {
        var rune = ReadRune();
        return rune.Value switch
        {
            'a' => new Rune('\a'), 'b' => new Rune('\b'), 'B' => new Rune('\\'), 'e' => new Rune(27),
            'f' => new Rune('\f'), 'n' => new Rune('\n'), 'r' => new Rune('\r'), 't' => new Rune('\t'), 'v' => new Rune('\v'),
            _ when rune.IsAscii && char.IsAsciiLetterOrDigit((char)rune.Value) => throw SqlRegexPattern.Invalid(),
            _ => rune
        };
    }

    private SqlRegexNode ParseBracket()
    {
        var set = Track(new SqlRegexNode { Shape = SqlRegexNode.Form.Set, Negated = Take('^') });
        int size = 0;
        bool afterRange = false;
        do
        {
            if (End) { throw SqlRegexPattern.Invalid(); }
            if (_jsonPath && _source.AsSpan(_at).StartsWith("-[", StringComparison.Ordinal)) { throw SqlRegexPattern.Invalid(); }
            bool startsWithDash = Current == '-';
            var first = BracketElement();
            if (startsWithDash && afterRange && Current != ']') { throw SqlRegexPattern.Invalid(); }
            afterRange = Current == '-' && _at + 1 < _source.Length && _source[_at + 1] != ']';
            if (afterRange)
            {
                _at++;
                if (_jsonPath && Current == '[') { throw SqlRegexPattern.Invalid(); }
                var last = BracketElement();
                if (first.Rune < 0 || last.Rune < first.Rune) { throw SqlRegexPattern.Invalid(); }
                size += last.Rune - first.Rune + 1;
                CheckClassSize(size);
                for (int value = first.Rune; value <= last.Rune; value++)
                {
                    if (Rune.IsValid(value)) { AddLiteral(set, new Rune(value), true); }
                }
            }
            else
            {
                CheckClassSize(++size);
                if (first.Rune >= 0) { AddLiteral(set, new Rune(first.Rune), false); }
                set.Kinds |= first.Kinds;
            }
        } while (!Take(']'));
        if (set.Negated && _excludeNewline) { set.Kinds |= 1UL << (int)SqlRegexCharacters.Kind.LineFeed; }
        return set;
    }

    private (int Rune, ulong Kinds) BracketElement()
    {
        if (Consume("[:"))
        {
            int begin = _at;
            while (char.IsAsciiLetter(Current)) { _at++; }
            string name = _source[begin.._at];
            if (!Consume(":]")) { throw SqlRegexPattern.Invalid(); }
            return (-1, SqlRegexCharacters.FromName(name, _ignoreCase));
        }
        if (Consume("[.") || Consume("[=")) { throw SqlRegexPattern.Invalid(); }
        if (!Take('\\')) { return (ReadRune().Value, 0); }
        return TryClassEscape(out ulong kinds) ? (-1, kinds) : (EscapedRune().Value, 0);
    }

    private void CheckClassSize(int size)
    {
        if (!_skipAdmission && size > SqlRegexPattern.MaxClassSize) { throw SqlRegexPattern.TooComplex(); }
    }

    private SqlRegexNode Literal(Rune rune)
    {
        var atom = Track(new SqlRegexNode { Shape = SqlRegexNode.Form.Set });
        AddLiteral(atom, rune, false);
        return atom;
    }

    private void AddLiteral(SqlRegexNode set, Rune rune, bool range)
    {
        // PostgreSQL regc_locale.c allcases takes the pattern scalar's lower and
        // upper mappings. It does not fold both the input and pattern to one key.
        if (!_ignoreCase || range) { set.Scalars.Add(rune.Value); }
        if (_ignoreCase)
        {
            set.Scalars.Add(rune.Value == 0x0130 ? 'i' : Rune.ToLowerInvariant(rune).Value);
            set.Scalars.Add(rune.Value == 0x0131 ? 'I' : Rune.ToUpperInvariant(rune).Value);
        }
    }

    private SqlRegexNode Track(SqlRegexNode node)
    {
        if (++_nodes > SqlRegexPattern.MaxNodes && !_skipAdmission) { throw SqlRegexPattern.TooComplex(); }
        return node;
    }

    private Rune ReadRune()
    {
        if (End || !Rune.TryGetRuneAt(_source, _at, out var rune)) { throw SqlRegexPattern.Invalid(); }
        _at += rune.Utf16SequenceLength;
        return rune;
    }

    private void SkipSpace()
    {
        if (!_expanded) { return; }
        while (!End)
        {
            if (Current == '#')
            {
                while (!End && Current != '\n') { _at++; }
            }
            else if (Rune.TryGetRuneAt(_source, _at, out var rune) && SqlRegexCharacters.IsSpace(SqlRegexCharacters.Classify(rune)))
            { _at += rune.Utf16SequenceLength; }
            else { break; }
        }
    }

    private bool Consume(string text)
    {
        if (!_source.AsSpan(_at).StartsWith(text, StringComparison.Ordinal)) { return false; }
        _at += text.Length;
        return true;
    }

    private bool Take(char expected)
    {
        if (End || Current != expected) { return false; }
        _at++;
        return true;
    }

    private void Require(char expected)
    {
        if (!Take(expected)) { throw SqlRegexPattern.Invalid(); }
    }

    private sealed class DebugView
    {
        public DebugView(SqlRegexParser value) { _ = value; }
    }
}
