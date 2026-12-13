using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>A parsed ARE. Only atoms constructed from scalar values reach the .NET emitter.</summary>
[System.Diagnostics.DebuggerDisplay("SQL regex {Shape}")]
[System.Diagnostics.DebuggerTypeProxy(typeof(SqlRegexNode.DebugView))]
internal sealed class SqlRegexNode
{
    internal enum Form { Set, Constraint, Group, Sequence, Choice, Repeat }
    internal Form Shape { get; init; }
    internal List<SqlRegexNode> Children { get; init; } = [];
    internal HashSet<int> Scalars { get; } = [];
    internal ulong Kinds { get; set; }
    internal bool Negated { get; set; }
    internal char Constraint { get; init; }
    internal bool Captures { get; init; }
    internal bool Lazy { get; init; }
    internal int Minimum { get; init; }
    internal int Maximum { get; init; }

    // Counts expanded transitions and assertion visits conservatively. A loop
    // can traverse an empty path only its required number of times: further
    // empty iterations cannot change the Boolean answer.
    internal (int Size, int Markers, int Product) Measure()
    {
        int size = Shape is Form.Set ? 4 : 1;
        int markers = Shape is Form.Constraint ? 1 : 0;
        int product = 1;
        foreach (var child in Children)
        {
            var inner = child.Measure();
            size = Math.Min(SqlRegexPattern.MaxAutomatonSize + 1, size + inner.Size);
            markers = Math.Min(SqlRegexPattern.MaxAutomatonSize + 1, markers + inner.Markers);
            product = Math.Max(product, inner.Product);
        }
        if (Shape is Form.Repeat)
        {
            int copies = Math.Max(1, Maximum < 0 ? Minimum + 1 : Maximum);
            size = (int)Math.Min(SqlRegexPattern.MaxAutomatonSize + 1L, (long)size * copies);
            markers = (int)Math.Min(SqlRegexPattern.MaxAutomatonSize + 1L, (long)markers * copies);
            product = (int)Math.Min(SqlRegexPattern.MaxProduct + 1L, (long)product * Math.Max(1, Maximum < 0 ? Minimum : Maximum));
        }
        return (size, markers, product);
    }

    // Width bounds how far a previous positional search could have examined beyond
    // its match. Nullability is measured in input scalars, before boundary encoding.
    internal (int Width, bool Nullable, bool HasAssertion) InspectPositions(bool markers)
    {
        switch (Shape)
        {
            case Form.Set: return (1, false, false);
            case Form.Constraint: return (0, true, true);
            case Form.Group: return Children[0].InspectPositions(markers);
            case Form.Repeat:
                var body = Children[0].InspectPositions(markers);
                // A real zero-width assertion cannot advance a repeated empty path.
                // Its encoded copy consumes a symbol and could select another iteration.
                if (markers && (Maximum < 0 || Maximum > 1) && body.Nullable && body.HasAssertion)
                { throw SqlRegexPattern.Invalid(); }
                int width = body.Width == 0 ? 0 : Maximum < 0 ? int.MaxValue :
                    (int)Math.Min(int.MaxValue, (long)body.Width * Maximum);
                return (width, Minimum == 0 || body.Nullable, body.HasAssertion);
            default:
                int result = 0;
                bool nullable = Shape == Form.Sequence;
                bool assertion = false;
                foreach (var child in Children)
                {
                    var part = child.InspectPositions(markers);
                    assertion |= part.HasAssertion;
                    if (Shape == Form.Choice)
                    {
                        result = Math.Max(result, part.Width);
                        nullable |= part.Nullable;
                    }
                    else
                    {
                        result = (int)Math.Min(int.MaxValue, (long)result + part.Width);
                        nullable &= part.Nullable;
                    }
                }
                return (result, nullable, assertion);
        }
    }

    internal void Write(StringBuilder output, Dictionary<int, char> alphabet, bool markers, bool positions = false)
    {
        switch (Shape)
        {
            case Form.Set:
                WriteSet(output, alphabet, markers);
                break;
            case Form.Constraint:
                if (!markers) { output.Append(Constraint == 'A' ? @"\A" : @"\z"); break; }
                output.Append('[');
                for (int boundary = 0; boundary < SqlRegexCharacters.KindBase; boundary++)
                {
                    if (AllowsBoundary(boundary)) { AppendCode(output, boundary); }
                }
                output.Append(']');
                break;
            case Form.Group:
            case Form.Sequence:
            case Form.Choice:
            case Form.Repeat:
                output.Append(positions && Captures ? "(" : "(?:");
                for (int i = 0; i < Children.Count; i++)
                {
                    if (i > 0 && Shape is Form.Choice) { output.Append('|'); }
                    Children[i].Write(output, alphabet, markers, positions);
                }
                output.Append(')');
                if (Shape is Form.Repeat)
                {
                    output.Append('{').Append(Minimum.ToString(CultureInfo.InvariantCulture));
                    if (Maximum != Minimum)
                    {
                        output.Append(',');
                        if (Maximum >= 0) { output.Append(Maximum.ToString(CultureInfo.InvariantCulture)); }
                    }
                    output.Append('}');
                    if (positions && Lazy) { output.Append('?'); }
                }
                break;
        }
    }

    private bool AllowsBoundary(int boundary) => Constraint switch
    {
        'A' => (boundary & 1) != 0,
        'Z' => (boundary & 2) != 0,
        '^' => (boundary & 5) != 0,
        '$' => (boundary & 10) != 0,
        'm' => (boundary & 48) == 32,
        'M' => (boundary & 48) == 16,
        'y' => (boundary & 48) is 16 or 32,
        'Y' => (boundary & 48) is 0 or 48,
        _ => false
    };

    private void WriteSet(StringBuilder output, Dictionary<int, char> alphabet, bool markers)
    {
        const string anyLiteral = @"[\u0100-\uFFFF]";
        if (markers) { output.Append(@"[\u0000-\u003F]*"); }
        if (Negated || Scalars.Count == 0 || Kinds == 0)
        {
            AppendKinds(output, Negated ? SqlRegexCharacters.All ^ Kinds : Scalars.Count == 0 ? Kinds : SqlRegexCharacters.All);
            if (Scalars.Count == 0) { output.Append(anyLiteral); }
            else { AppendLiterals(output, alphabet); }
            return;
        }
        // The SQL bracket set is the union of its named predicates and literal
        // scalars. Its complement above is the intersection of both complements.
        output.Append("(?:");
        AppendKinds(output, Kinds);
        output.Append(anyLiteral).Append('|');
        AppendKinds(output, SqlRegexCharacters.All);
        AppendLiterals(output, alphabet);
        output.Append(')');
    }

    private static void AppendKinds(StringBuilder output, ulong kinds)
    {
        if (kinds == SqlRegexCharacters.All) { output.Append(@"[\u0040-\u007F]"); return; }
        if (kinds == 0) { output.Append(@"\u0080"); return; } // Never an emitted kind.
        output.Append('[');
        for (int index = 0; index < SqlRegexCharacters.Count; index++)
        {
            if ((kinds & (1UL << index)) != 0) { AppendCode(output, SqlRegexCharacters.KindBase + index); }
        }
        output.Append(']');
    }

    private void AppendLiterals(StringBuilder output, Dictionary<int, char> alphabet)
    {
        output.Append('[');
        if (Negated)
        {
            // Exclude every non-identity symbol so a search cannot start in the
            // middle of another encoded scalar or consume a boundary as data.
            output.Append(@"^\u0000-\u00FF");
        }
        foreach (int scalar in Scalars)
        {
            if (!alphabet.TryGetValue(scalar, out char code))
            {
                int next = SqlRegexCharacters.LiteralBase + 1 + alphabet.Count;
                if (next > char.MaxValue) { throw SqlRegexPattern.TooComplex(); }
                code = (char)next;
                alphabet.Add(scalar, code);
            }
            AppendCode(output, code);
        }
        output.Append(']');
    }

    private static void AppendCode(StringBuilder output, int code)
        => output.Append(@"\u").Append(code.ToString("X4", CultureInfo.InvariantCulture));

    private sealed class DebugView
    {
        public DebugView(SqlRegexNode value) { _ = value; }
    }
}
