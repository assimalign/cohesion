using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

using Assimalign.Cohesion.Database.Language;

namespace Assimalign.Cohesion.Database.Sql.Internal;

internal sealed partial class SqlJsonPath
{
    internal static SqlJsonPath Parse(string text, Location? source = null, bool literal = false)
        => new Parser(text, source, literal).Parse();

    // Predicate syntax is separate from value syntax in PostgreSQL. A parenthesized
    // predicate can become a value through a subsequent accessor.
    private readonly record struct Parsed(Node Node, bool Parenthesized = false);
    private readonly record struct Token(TokenKind Kind, int Start, string? Text = null);

    private enum TokenKind
    {
        End, Name, String, Number, Variable, Root, Current, Dot, Recursive, Question,
        LeftParen, RightParen, LeftBracket, RightBracket, LeftBrace, RightBrace, Comma,
        Add, Subtract, Multiply, Divide, Modulo, Not, And, Or,
        Equal, NotEqual, Less, LessEqual, Greater, GreaterEqual,
    }

    private sealed class Parser
    {
        private const int Limit = 256;
        private readonly string _text;
        private readonly Location? _source;
        private readonly bool _literal;
        private Token _token;
        private int _position;
        private int _depth;
        private bool _inFilter;
        private bool _inSubscript;
        private bool _keyValue;

        internal Parser(string text, Location? source, bool literal)
        {
            _text = text;
            _source = source;
            _literal = literal;
        }

        internal SqlJsonPath Parse()
        {
            if (_text.Length > 65536) { throw Budget(); }
            Advance();
            bool strict = TakeWord("strict");
            if (!strict) { TakeWord("lax"); }
            var expression = ReadExpression().Node;
            Require(TokenKind.End);
            return new SqlJsonPath(expression, strict, _keyValue);
        }

        private Parsed ReadExpression(int minimum = 1)
        {
            if (++_depth > Limit) { throw Budget(); }
            try
            {
                var left = ReadPrefix();
                while (TryOperator(out var op, out int precedence) && precedence >= minimum)
                {
                    int at = _token.Start;
                    Advance();
                    if (op is Op.And or Op.Or)
                    {
                        RequirePredicate(left.Node, at);
                        var right = ReadExpression(precedence + 1).Node;
                        RequirePredicate(right, at);
                        left = new(Binary(op, left.Node, right));
                    }
                    else if (op == Op.IsUnknown)
                    {
                        if (!left.Parenthesized) { throw Invalid(at); }
                        RequirePredicate(left.Node, at);
                        RequireWord("unknown");
                        left = new(Unary(op, left.Node));
                    }
                    else
                    {
                        RequireValue(left.Node, at);
                        left = new(op switch
                        {
                            Op.StartsWith => ReadStartsWith(left.Node),
                            Op.LikeRegex => ReadRegex(left.Node),
                            _ => Binary(op, left.Node, ReadValue(precedence + 1)),
                        });
                    }
                }
                return left;
            }
            finally { _depth--; }
        }

        private Parsed ReadPrefix()
        {
            var token = _token;
            if (Take(TokenKind.Add)) { return new(Unary(Op.Plus, ReadValue(6))); }
            if (Take(TokenKind.Subtract)) { return new(Unary(Op.Minus, ReadValue(6))); }
            if (Take(TokenKind.Not))
            {
                Node operand;
                if (Take(TokenKind.LeftParen))
                {
                    operand = ReadExpression().Node;
                    RequirePredicate(operand, token.Start);
                    Require(TokenKind.RightParen);
                }
                else if (TakeWord("exists")) { operand = ReadExists(); }
                else { throw Invalid(_token.Start); }
                return new(Unary(Op.Not, operand));
            }
            if (TakeWord("exists")) { return new(ReadExists()); }
            if (Take(TokenKind.LeftParen))
            {
                var inner = ReadExpression().Node;
                Require(TokenKind.RightParen);
                return ReadAccessors(new Parsed(inner, Parenthesized: true));
            }

            Advance();
            var primary = token.Kind switch
            {
                TokenKind.Root => Node.Root,
                TokenKind.Current when _inFilter => Node.Current,
                TokenKind.Name when IsWord(token, "last") && _inSubscript => Node.Last,
                TokenKind.Name when token.Text == "true" => Node.True,
                TokenKind.Name when token.Text == "false" => Node.False,
                TokenKind.Name when token.Text == "null" => Node.Null,
                TokenKind.Variable => new Node(Op.Variable, name: token.Text),
                TokenKind.String => new Node(Op.Literal, literal: StringItem(token.Text!)),
                TokenKind.Number => new Node(Op.Literal, literal: ParseNumber(token)),
                _ => throw Invalid(token.Start),
            };
            return ReadAccessors(new Parsed(primary));
        }

        private Parsed ReadAccessors(Parsed value)
        {
            List<Step>? steps = null;
            while (_token.Kind is TokenKind.Dot or TokenKind.LeftBracket or TokenKind.Question)
            {
                steps ??= new();
                if (steps.Count == Limit) { throw Budget(); }
                if (Take(TokenKind.Dot))
                {
                    int at = _token.Start;
                    if (Take(TokenKind.Multiply)) { steps.Add(new Step(StepKind.AnyMember)); }
                    else if (Take(TokenKind.Recursive)) { steps.Add(ReadDescent()); }
                    else if (_token.Kind is TokenKind.Name or TokenKind.String)
                    {
                        bool method = _token.Kind == TokenKind.Name;
                        string name = _token.Text!;
                        Advance();
                        steps.Add(method && Take(TokenKind.LeftParen)
                            ? ReadMethod(name, at)
                            : new Step(StepKind.Member, Name: name));
                    }
                    else { throw Invalid(at); }
                }
                else if (Take(TokenKind.LeftBracket))
                {
                    if (Take(TokenKind.Multiply)) { steps.Add(new Step(StepKind.AnyIndex)); }
                    else { steps.Add(new Step(StepKind.Subscript, Indices: ReadSubscripts())); }
                    Require(TokenKind.RightBracket);
                }
                else
                {
                    Advance();
                    Require(TokenKind.LeftParen);
                    bool saved = _inFilter;
                    _inFilter = true;
                    var predicate = ReadExpression().Node;
                    _inFilter = saved;
                    RequirePredicate(predicate, _token.Start);
                    Require(TokenKind.RightParen);
                    steps.Add(new Step(StepKind.Filter, Predicate: predicate));
                }
            }
            if (steps is null) { return value; }
            var primary = value.Node;
            if (primary.Steps is { } earlier)
            {
                steps.InsertRange(0, earlier);
                primary = primary.Left!;
            }
            int depth = primary.Depth + steps.Count;
            for (int index = 0; index < steps.Count; index++)
            {
                var step = steps[index];
                if (step.Predicate is { } predicate) { depth = Math.Max(depth, index + 1 + predicate.Depth); }
                if (step.Indices is not { } ranges) { continue; }
                foreach (var range in ranges)
                { depth = Math.Max(depth, index + 1 + Math.Max(range.From.Depth, range.To?.Depth ?? 0)); }
            }
            return new(new Node(Op.Access, left: primary, steps: steps.ToArray(), depth: depth));
        }

        private Step ReadDescent()
        {
            if (!Take(TokenKind.LeftBrace)) { return new(StepKind.Descend, Lower: 0, Upper: uint.MaxValue); }
            uint lower = ReadLevel();
            uint upper = TakeWord("to") ? ReadLevel() : lower;
            Require(TokenKind.RightBrace);
            return new(StepKind.Descend, Lower: lower, Upper: upper);
        }

        private uint ReadLevel()
        {
            if (TakeWord("last")) { return uint.MaxValue; }
            int at = _token.Start;
            long value = ReadInteger();
            if (value > int.MaxValue) { throw Failure("CS02084", ErrorMessages.JsonPathLevelRange, at); }
            return (uint)value;
        }

        private Step ReadMethod(string name, int at)
        {
            if (name.AsSpan().ContainsAnyInRange('\u0080', '\uffff')) { throw Invalid(at); }
            Method method = name.ToLowerInvariant() switch
            {
                "type" => Method.Type,
                "size" => Method.Size,
                "double" => Method.Double,
                "ceiling" => Method.Ceiling,
                "floor" => Method.Floor,
                "abs" => Method.Abs,
                "keyvalue" => Method.KeyValue,
                "bigint" => Method.Bigint,
                "boolean" => Method.Boolean,
                "decimal" => Method.Decimal,
                "integer" => Method.Integer,
                "number" => Method.Number,
                "string" => Method.String,
                "datetime" => Method.DateTime,
                "date" => Method.Date,
                "time" => Method.Time,
                "time_tz" => Method.TimeTz,
                "timestamp" => Method.Timestamp,
                "timestamp_tz" => Method.TimestampTz,
                _ => throw Invalid(at),
            };
            long? precision = null;
            long scale = 0;
            if (_token.Kind != TokenKind.RightParen)
            {
                switch (method)
                {
                    case Method.Decimal:
                        precision = ReadSignedInteger();
                        if (Take(TokenKind.Comma)) { scale = ReadSignedInteger(); }
                        break;
                    case Method.Time or Method.TimeTz or Method.Timestamp or Method.TimestampTz:
                        precision = ReadInteger();
                        break;
                    case Method.DateTime:
                        Require(TokenKind.String);
                        Require(TokenKind.RightParen);
                        throw Failure("CS02081", ErrorMessages.JsonPathDateTimeTemplate, at);
                }
            }
            Require(TokenKind.RightParen);
            _keyValue |= method == Method.KeyValue;
            return new(StepKind.Method, Method: method, Precision: precision, Scale: scale);
        }

        private long ReadSignedInteger()
        {
            bool negative = Take(TokenKind.Subtract);
            if (!negative) { Take(TokenKind.Add); }
            long value = ReadInteger();
            return negative ? -value : value;
        }

        private long ReadInteger()
        {
            var token = _token;
            Require(TokenKind.Number);
            var spelling = token.Text.AsSpan();
            if (spelling.Length >= 2 && spelling[0] == '0' && spelling[1] is 'x' or 'X' or 'o' or 'O' or 'b' or 'B')
            {
                return ParseNumber(token).TryGetInt64(out long number) ? number : long.MaxValue;
            }
            if (spelling.ContainsAny('.', 'e', 'E')) { throw Invalid(token.Start); }
            return long.TryParse(token.Text!.Replace("_", "", StringComparison.Ordinal), CultureInfo.InvariantCulture, out long value)
                ? value : long.MaxValue;
        }

        private Subscript[] ReadSubscripts()
        {
            bool saved = _inSubscript;
            _inSubscript = true;
            var ranges = new List<Subscript>();
            do
            {
                var from = ReadValue();
                var to = TakeWord("to") ? ReadValue() : null;
                ranges.Add(new Subscript(from, to));
            } while (Take(TokenKind.Comma));
            _inSubscript = saved;
            return ranges.ToArray();
        }

        private Node ReadExists()
        {
            Require(TokenKind.LeftParen);
            var node = ReadValue();
            Require(TokenKind.RightParen);
            return Unary(Op.Exists, node);
        }

        private Node ReadStartsWith(Node left)
        {
            RequireWord("with");
            var token = _token;
            if (Take(TokenKind.String)) { return Binary(Op.StartsWith, left, new Node(Op.Literal, literal: StringItem(token.Text!))); }
            if (Take(TokenKind.Variable)) { return Binary(Op.StartsWith, left, new Node(Op.Variable, name: token.Text)); }
            throw Invalid(token.Start);
        }

        private Node ReadRegex(Node left)
        {
            var pattern = _token;
            Require(TokenKind.String);
            string flags = string.Empty;
            if (TakeWord("flag"))
            {
                var token = _token;
                Require(TokenKind.String);
                flags = token.Text!;
                foreach (char flag in flags)
                {
                    if (flag is not ('i' or 's' or 'm' or 'x' or 'q'))
                    { throw Failure("CS02089", string.Format(CultureInfo.CurrentCulture, ErrorMessages.RegexFlag, flag), token.Start); }
                }
                if (flags.Contains('x') && !flags.Contains('q'))
                { throw Failure("CS02089", ErrorMessages.JsonPathRegexExpanded, token.Start); }
            }
            var options = SqlRegexOptions.ForJsonPath(flags);
            try
            {
                var compiled = SqlJsonPathExecution.ActiveRegexCache is { } cache
                    ? cache.GetScalar(pattern.Text!, options, positions: false)
                    : SqlRegexPattern.Compile(pattern.Text!, options.IgnoreCase, null, scalarOptions: options);
                return new Node(Op.LikeRegex, left: left, regex: compiled, depth: left.Depth + 1);
            }
            catch (SqlPlanningException failure) { throw Failure(failure.Diagnostics[0].Code!, failure.Message, pattern.Start); }
        }

        private Node ReadValue(int precedence = 1)
        {
            int at = _token.Start;
            var value = ReadExpression(precedence).Node;
            RequireValue(value, at);
            return value;
        }

        private static Node Unary(Op op, Node value) => new(op, left: value, depth: value.Depth + 1);
        private static Node Binary(Op op, Node left, Node right) => new(op, left: left, right: right, depth: Math.Max(left.Depth, right.Depth) + 1);

        private void RequireValue(Node value, int at) { if (value.IsPredicate) { throw Invalid(at); } }
        private void RequirePredicate(Node value, int at) { if (!value.IsPredicate) { throw Invalid(at); } }

        private bool TryOperator(out Op op, out int precedence)
        {
            (op, precedence) = _token.Kind switch
            {
                TokenKind.Or => (Op.Or, 1),
                TokenKind.And => (Op.And, 2),
                TokenKind.Equal => (Op.Equal, 3),
                TokenKind.NotEqual => (Op.NotEqual, 3),
                TokenKind.Less => (Op.Less, 3),
                TokenKind.LessEqual => (Op.LessEqual, 3),
                TokenKind.Greater => (Op.Greater, 3),
                TokenKind.GreaterEqual => (Op.GreaterEqual, 3),
                TokenKind.Add => (Op.Add, 4),
                TokenKind.Subtract => (Op.Subtract, 4),
                TokenKind.Multiply => (Op.Multiply, 5),
                TokenKind.Divide => (Op.Divide, 5),
                TokenKind.Modulo => (Op.Modulo, 5),
                TokenKind.Name when IsWord(_token, "starts") => (Op.StartsWith, 3),
                TokenKind.Name when IsWord(_token, "like_regex") => (Op.LikeRegex, 3),
                TokenKind.Name when IsWord(_token, "is") => (Op.IsUnknown, 3),
                _ => (default, 0),
            };
            return precedence > 0;
        }

        private bool Take(TokenKind kind)
        {
            if (_token.Kind != kind) { return false; }
            Advance();
            return true;
        }

        private static bool IsWord(Token token, string word)
        {
            if (token.Kind != TokenKind.Name || token.Text is not { } text || text.Length != word.Length) { return false; }
            for (int index = 0; index < word.Length; index++)
            {
                char unit = text[index];
                if (unit != word[index] && (unit is < 'A' or > 'Z' || unit + 'a' - 'A' != word[index])) { return false; }
            }
            return true;
        }

        private bool TakeWord(string word)
        {
            if (!IsWord(_token, word)) { return false; }
            Advance();
            return true;
        }

        private void Require(TokenKind kind) { if (!Take(kind)) { throw Invalid(_token.Start); } }
        private void RequireWord(string word) { if (!TakeWord(word)) { throw Invalid(_token.Start); } }

        private void Advance()
        {
            while (_position < _text.Length)
            {
                if (_text[_position] is ' ' or '\t' or '\r' or '\n' or '\f') { _position++; }
                else if (_text.AsSpan(_position).StartsWith("/*", StringComparison.Ordinal))
                {
                    int end = _text.IndexOf("*/", _position + 2, StringComparison.Ordinal);
                    if (end < 0) { throw Invalid(_position); }
                    _position = end + 2;
                }
                else { break; }
            }
            int start = _position;
            if (start == _text.Length) { _token = new Token(TokenKind.End, start); return; }
            char c = _text[_position++];
            TokenKind kind;
            switch (c)
            {
                case '$':
                    if (TakeChar('"')) { _token = new(TokenKind.Variable, start, ReadText(true, start)); return; }
                    if (_position < _text.Length && IsNameUnit(_text[_position]))
                    {
                        int first = _position++;
                        while (_position < _text.Length && IsNameUnit(_text[_position])) { _position++; }
                        string name = _text[first.._position];
                        ValidateText(name, first);
                        _token = new(TokenKind.Variable, start, name);
                        return;
                    }
                    kind = TokenKind.Root; break;
                case '"': _token = new(TokenKind.String, start, ReadText(true, start)); return;
                case '@': kind = TokenKind.Current; break;
                case '.':
                    if (NextIsDigit()) { _token = ReadNumber(start); return; }
                    kind = TokenKind.Dot; break;
                case '?': kind = TokenKind.Question; break;
                case '(': kind = TokenKind.LeftParen; break;
                case ')': kind = TokenKind.RightParen; break;
                case '[': kind = TokenKind.LeftBracket; break;
                case ']': kind = TokenKind.RightBracket; break;
                case '{': kind = TokenKind.LeftBrace; break;
                case '}': kind = TokenKind.RightBrace; break;
                case ',': kind = TokenKind.Comma; break;
                case '+': kind = TokenKind.Add; break;
                case '-': kind = TokenKind.Subtract; break;
                case '*': kind = TakeChar('*') ? TokenKind.Recursive : TokenKind.Multiply; break;
                case '/': kind = TokenKind.Divide; break;
                case '%': kind = TokenKind.Modulo; break;
                case '!': kind = TakeChar('=') ? TokenKind.NotEqual : TokenKind.Not; break;
                case '&' when TakeChar('&'): kind = TokenKind.And; break;
                case '|' when TakeChar('|'): kind = TokenKind.Or; break;
                case '=' when TakeChar('='): kind = TokenKind.Equal; break;
                case '<': kind = TakeChar('=') ? TokenKind.LessEqual : TakeChar('>') ? TokenKind.NotEqual : TokenKind.Less; break;
                case '>': kind = TakeChar('=') ? TokenKind.GreaterEqual : TokenKind.Greater; break;
                default:
                    if (char.IsAsciiDigit(c)) { _token = ReadNumber(start); return; }
                    if (c == '\\' || IsNameUnit(c))
                    {
                        _position = start;
                        _token = new(TokenKind.Name, start, ReadText(false, start));
                        return;
                    }
                    throw Invalid(start);
            }
            _token = new Token(kind, start);
        }

        private Token ReadNumber(int start)
        {
            char first = _text[start];
            int radix = first == '0' && _position < _text.Length ? _text[_position] switch
            {
                'x' or 'X' => 16, 'o' or 'O' => 8, 'b' or 'B' => 2, _ => 10,
            } : 10;
            if (radix != 10)
            {
                _position++;
                ReadDigits(radix, required: true);
            }
            else
            {
                if (first == '.') { ReadDigits(10, required: true); }
                else
                {
                    if (first != '0') { _position--; ReadDigits(10, required: true); }
                    if (TakeChar('.')) { ReadDigits(10, required: false); }
                }
                if (TakeChar('e') || TakeChar('E'))
                {
                    if (!TakeChar('+')) { TakeChar('-'); }
                    ReadDigits(10, required: true);
                }
            }
            if (_position < _text.Length && (IsNameUnit(_text[_position]) || _text[_position] == '\\'))
            { throw Invalid(_position); }
            return new Token(TokenKind.Number, start, _text[start.._position]);
        }

        private void ReadDigits(int radix, bool required)
        {
            if (_position == _text.Length || Digit(_text[_position]) >= radix)
            {
                if (required) { throw Invalid(_position); }
                return;
            }
            _position++;
            while (_position < _text.Length)
            {
                if (Digit(_text[_position]) < radix) { _position++; }
                else if (_text[_position] == '_' && _position + 1 < _text.Length && Digit(_text[_position + 1]) < radix) { _position += 2; }
                else { break; }
            }
        }

        private JsonElement ParseNumber(Token token)
        {
            string raw = token.Text!.Replace("_", "", StringComparison.Ordinal);
            int radix = raw.Length > 1 && raw[0] == '0' ? raw[1] switch
            {
                'x' or 'X' => 16, 'o' or 'O' => 8, 'b' or 'B' => 2, _ => 10,
            } : 10;
            if (radix != 10)
            {
                // Bases 2, 8 and 16 can be decoded directly into the magnitude.
                int width = radix == 16 ? 4 : radix == 8 ? 3 : 1;
                raw = SqlJsonPathNumber.BinaryMagnitude(raw.AsSpan(2), width).ToString(CultureInfo.InvariantCulture);
            }
            if (raw[0] == '.') { raw = "0" + raw; }
            int dot = raw.IndexOf('.');
            if (dot >= 0 && (dot == raw.Length - 1 || raw[dot + 1] is 'e' or 'E')) { raw = raw.Remove(dot, 1); }
            try
            {
                SqlJsonSerialization.CheckNumber(raw.AsSpan());
                return JsonElement.Parse(raw);
            }
            catch (SqlExecutionException failure) { throw Failure(failure.Diagnostics[0].Code!, failure.Message, token.Start); }
        }

        private string ReadText(bool quoted, int start)
        {
            int first = _position;
            StringBuilder? decoded = null;
            while (_position < _text.Length)
            {
                char c = _text[_position];
                if (quoted ? c == '"' : c != '\\' && !IsNameUnit(c))
                {
                    string value = decoded?.ToString() ?? _text[first.._position];
                    if (quoted) { _position++; }
                    return value;
                }
                _position++;
                if (c != '\\')
                {
                    if (c == '\0') { throw Invalid(_position - 1); }
                    if (char.IsSurrogate(c))
                    {
                        if (!Rune.TryGetRuneAt(_text, _position - 1, out var raw)) { throw Invalid(_position - 1); }
                        decoded?.Append(_text.AsSpan(_position - 1, raw.Utf16SequenceLength));
                        _position++;
                    }
                    else { decoded?.Append(c); }
                    continue;
                }

                int escape = _position - 1;
                decoded ??= new StringBuilder().Append(_text.AsSpan(first, escape - first));
                if (_position == _text.Length) { throw Invalid(escape); }
                char type = _text[_position++];
                if (type == 'u')
                {
                    int scalar = ReadUnicode();
                    if (scalar is >= 0xd800 and <= 0xdbff)
                    {
                        if (!TakeChar('\\') || !TakeChar('u')) { throw Invalid(escape); }
                        int low = ReadUnicode();
                        if (low is < 0xdc00 or > 0xdfff) { throw Invalid(escape); }
                        scalar = 0x10000 + ((scalar - 0xd800) << 10) + low - 0xdc00;
                    }
                    if (scalar == 0 || !Rune.TryCreate(scalar, out var rune)) { throw Invalid(escape); }
                    decoded.Append(rune.ToString());
                }
                else if (char.IsSurrogate(type))
                {
                    if (!Rune.TryGetRuneAt(_text, _position - 1, out var raw)) { throw Invalid(escape); }
                    decoded.Append(_text.AsSpan(_position - 1, raw.Utf16SequenceLength));
                    _position++;
                }
                else
                {
                    char value = type switch
                    {
                        'b' => '\b', 'f' => '\f', 'n' => '\n', 'r' => '\r', 't' => '\t', 'v' => '\v',
                        'x' => (char)ReadHex(2), _ => type,
                    };
                    if (value == '\0') { throw Invalid(escape); }
                    decoded.Append(value);
                }
            }
            if (quoted) { throw Invalid(start); }
            return decoded?.ToString() ?? _text[first.._position];
        }

        private int ReadUnicode()
        {
            if (!TakeChar('{')) { return ReadHex(4); }
            int start = _position;
            int value = 0;
            while (_position < _text.Length && Digit(_text[_position]) < 16 && _position - start < 6)
            { value = value * 16 + Digit(_text[_position++]); }
            if (_position == start || !TakeChar('}')) { throw Invalid(_position); }
            return value;
        }

        private int ReadHex(int count)
        {
            int value = 0;
            for (int index = 0; index < count; index++)
            {
                if (_position == _text.Length || Digit(_text[_position]) >= 16) { throw Invalid(_position); }
                value = value * 16 + Digit(_text[_position++]);
            }
            return value;
        }

        private void ValidateText(string value, int first)
        {
            for (int index = 0; index < value.Length;)
            {
                if (value[index] == '\0' || !Rune.TryGetRuneAt(value, index, out var scalar)) { throw Invalid(first + index); }
                index += scalar.Utf16SequenceLength;
            }
        }

        private bool NextIsDigit() => _position < _text.Length && char.IsAsciiDigit(_text[_position]);
        private bool TakeChar(char c)
        {
            if (_position == _text.Length || _text[_position] != c) { return false; }
            _position++;
            return true;
        }

        private static bool IsNameUnit(char c) => c is not ('?' or '%' or '$' or '.' or '[' or ']' or '{' or '}' or '(' or ')' or '|'
            or '&' or '!' or '=' or '<' or '>' or '@' or '#' or ',' or '*' or ':' or '-' or '+' or '/' or '\\' or '"'
            or ' ' or '\t' or '\n' or '\r' or '\f');

        private static int Digit(char c) => c switch
        {
            >= '0' and <= '9' => c - '0', >= 'A' and <= 'F' => c - 'A' + 10, >= 'a' and <= 'f' => c - 'a' + 10, _ => 16,
        };

        private SqlExecutionException Invalid(int offset) => Failure("CS02081", ErrorMessages.JsonPathInvalid, offset);

        private SqlExecutionException Failure(string code, string message, int offset)
        {
            string detail = string.Format(CultureInfo.CurrentCulture, ErrorMessages.JsonPathPosition, message, offset);
            if (_source is not null && !_literal) { return new SqlExecutionException(code, detail, location: _source); }
            int start = offset;
            int width = offset == _text.Length ? 0 : 1;
            if (_source is not null)
            {
                // Count from the closing quote so a typed SQL string prefix
                // and SQL's doubled single quotes both map to the source span.
                start += _source.End - _text.Length - 1;
                foreach (char character in _text.AsSpan(offset)) { if (character == '\'') { start--; } }
                if (width != 0 && _text[offset] == '\'') { width++; }
            }
            return new SqlExecutionException(code, detail, location: Location.Create(1, 1, start, start + width));
        }
    }
}
