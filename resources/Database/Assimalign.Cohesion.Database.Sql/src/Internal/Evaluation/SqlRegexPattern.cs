using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>An admitted SQL regular expression and its per-pattern Unicode scalar alphabet.</summary>
[System.Diagnostics.DebuggerDisplay("SqlRegexPattern")]
[System.Diagnostics.DebuggerTypeProxy(typeof(SqlRegexPattern.DebugView))]
internal sealed class SqlRegexPattern
{
    internal const int MaxLength = 1024;
    internal const int MaxNodes = 256;
    internal const int MaxDepth = 32;
    internal const int MaxBound = 255;
    internal const int MaxProduct = 255;
    internal const int MaxClassSize = 256;
    internal const int MaxAutomatonSize = 10000;
    private readonly Regex _regex;
    private readonly Dictionary<int, char> _alphabet;
    private readonly int _markers;

    private SqlRegexPattern(Regex regex, Dictionary<int, char> alphabet, int markers, int workSize, long bytes)
    {
        _regex = regex;
        _alphabet = alphabet;
        _markers = markers;
        WorkSize = workSize;
        EstimatedBytes = bytes;
    }

    internal long EstimatedBytes { get; }
    internal int WorkSize { get; }

    internal static SqlRegexPattern Compile(string pattern, bool ignoreCase, string? similarEscape,
        bool skipAdmissionForTest = false, Action<long>? reserveBeforeConstruction = null)
    {
        if (!skipAdmissionForTest && pattern.Length > MaxLength) { throw TooComplex(); }
        string source = similarEscape is null ? pattern : SqlSimilarPattern.Translate(pattern, similarEscape);
        var parser = new SqlRegexParser(source, ignoreCase, skipAdmissionForTest);
        var tree = parser.Parse();
        var (size, markers, product) = tree.Measure();
        if (!skipAdmissionForTest && (product > MaxProduct || size > MaxAutomatonSize)) { throw TooComplex(); }
        if (!parser.RequiresMarkers) { markers = 0; }
        var alphabet = new Dictionary<int, char>();
        var output = new StringBuilder();
        tree.Write(output, alphabet, markers != 0);
        int workSize = Math.Max(pattern.Length, Math.Max(size, markers + 2));
        long bytes = 1024L + 2L * output.Length + 64L * alphabet.Count + 256L * size;
        reserveBeforeConstruction?.Invoke(bytes);
        try
        {
            var regex = new Regex(output.ToString(), RegexOptions.NonBacktracking | RegexOptions.CultureInvariant,
                Regex.InfiniteMatchTimeout);
            return new SqlRegexPattern(regex, alphabet, markers, workSize, bytes);
        }
        catch (NotSupportedException exception)
        {
            // The runtime estimates the actual expanded NFA independently. Its
            // guard also applies when a host has configured a lower threshold.
            throw TooComplex(exception);
        }
    }

    internal long MatchBufferLength(int inputLength) => (2L + _markers) * inputLength + _markers;

    internal bool IsMatch(string subject)
    {
        // Each scalar occupies one kind symbol plus one literal identity. Word
        // and line assertions consume copies of the position's boundary symbol.
        // An atom skips remaining copies; repeated assertions see the same facts.
        int capacity = checked((int)MatchBufferLength(subject.Length));
        var buffer = capacity == 0 ? Array.Empty<char>() : new char[capacity];
        int at = 0, position = 0;
        bool previousWord = false, previousLf = false;
        for (int index = 0; index < subject.Length;)
        {
            if (!Rune.TryGetRuneAt(subject, index, out var rune))
            {
                // Use the same malformed-scalar error as binary LIKE.
                Collation.Binary.Normalize(subject);
            }
            index += rune.Utf16SequenceLength;
            var kind = SqlRegexCharacters.Classify(rune);
            bool word = SqlRegexCharacters.IsWord(kind);
            if (_markers != 0)
            {
                int boundary = (position == 0 ? 1 : 0) | (previousLf ? 4 : 0) | (rune.Value == '\n' ? 8 : 0) |
                    (previousWord ? 16 : 0) | (word ? 32 : 0);
                buffer.AsSpan(at, _markers).Fill((char)boundary);
                at += _markers;
            }
            buffer[at++] = (char)(SqlRegexCharacters.KindBase + (int)kind);
            buffer[at++] = _alphabet.GetValueOrDefault(rune.Value, (char)SqlRegexCharacters.LiteralBase);
            previousWord = word;
            previousLf = rune.Value == '\n';
            position++;
        }
        if (_markers != 0)
        {
            int boundary = (position == 0 ? 1 : 0) | 2 | (previousLf ? 4 : 0) | (previousWord ? 16 : 0);
            buffer.AsSpan(at, _markers).Fill((char)boundary);
            at += _markers;
        }
        return _regex.IsMatch(buffer.AsSpan(0, at));
    }

    internal static SqlPlanningException Invalid() => new("CS02085", ErrorMessages.RegexInvalid);
    internal static SqlPlanningException TooComplex(Exception? cause = null) =>
        new("CS02086", ErrorMessages.RegexTooComplex, innerException: cause);

    private sealed class DebugView
    {
        public DebugView(SqlRegexPattern value) { _ = value; }
    }
}
