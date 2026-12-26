using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace Assimalign.Cohesion.Database.Documents.Internal;

/// <summary>
/// Finds equal values for GROUP BY, DISTINCT and the set operations. Two values are equal when the order of
/// all values gives them the same place: 1 and 1.0 are equal, NULL and MISSING are not.
/// </summary>
/// <remarks>
/// Text, numbers and names are hashed with the keyed hash of the runtime, so nobody can choose documents
/// whose values all have one hash.
/// </remarks>
[DebuggerDisplay("DocumentValueEquality")]
[DebuggerTypeProxy(typeof(DocumentValueEquality.DebugView))]
internal sealed class DocumentValueEquality : IEqualityComparer<object?>, IEqualityComparer<object?[]>, IEqualityComparer<JsonElement>
{
    private readonly Action? _comparing;
    private readonly CancellationToken _cancellationToken;

    /// <summary>
    /// Initializes a new instance of the <see cref="DocumentValueEquality"/> class.
    /// </summary>
    /// <param name="cancellationToken">The statement cancellation token.</param>
    /// <param name="comparing">Runs before each comparison of two values, or null.</param>
    public DocumentValueEquality(CancellationToken cancellationToken, Action? comparing = null)
    {
        _cancellationToken = cancellationToken;
        _comparing = comparing;
    }

    public new bool Equals(object? left, object? right)
    {
        _comparing?.Invoke();

        // Values that repeat are often written in the same way.
        return left is JsonElement leftJson && right is JsonElement rightJson &&
            JsonMarshal.GetRawUtf8Value(leftJson).SequenceEqual(JsonMarshal.GetRawUtf8Value(rightJson)) ||
            DocumentExpressionEvaluator.Compare(left, right, _cancellationToken) == 0;
    }

    public bool Equals(object?[]? left, object?[]? right)
    {
        if (left is null || right is null) { return ReferenceEquals(left, right); }
        if (left.Length != right.Length) { return false; }
        for (int index = 0; index < left.Length; index++)
        {
            if (!Equals(left[index], right[index])) { return false; }
        }
        return true;
    }

    public bool Equals(JsonElement left, JsonElement right) => Equals((object)left, right);

    public int GetHashCode(object? value) => Hash(value);

    public int GetHashCode(object?[] values)
    {
        if (values.Length == 1) { return Hash(values[0]); }
        var hash = new HashCode();
        foreach (object? value in values) { hash.Add(Hash(value)); }
        return hash.ToHashCode();
    }

    public int GetHashCode(JsonElement value) => Hash(value);

    private int Hash(object? value) => DocumentExpressionEvaluator.ReadValue(value) switch
    {
        null => -1,
        DocumentMissing => -2,
        true => -3,
        false => -4,
        string text => text.GetHashCode(),
        decimal number => HashNumber(number),
        JsonElement json => HashPart(json),
        _ => throw new DocumentPlanningException("CD02008", ErrorMessages.ExpressionEvaluatorKindFailure),
    };

    // An array, an object or a part of them. A text and a number in it are hashed as they are written,
    // because only parts of other arrays and objects can be equal to them.
    private int HashPart(JsonElement json)
    {
        _cancellationToken.ThrowIfCancellationRequested();
        switch (json.ValueKind)
        {
            case JsonValueKind.Array:
                var items = new HashCode();
                items.Add((int)json.ValueKind);
                foreach (var item in json.EnumerateArray()) { items.Add(HashPart(item)); }
                return items.ToHashCode();
            case JsonValueKind.Object:
                // The order of its members does not change an object.
                int members = (int)json.ValueKind;
                foreach (var member in json.EnumerateObject())
                {
                    var name = JsonMarshal.GetRawUtf8PropertyName(member);
                    members = unchecked(members + HashCode.Combine(
                        HashText(IsEscaped(name) ? Encoding.UTF8.GetBytes(member.Name) : name), HashPart(member.Value)));
                }
                return members;
            case JsonValueKind.String:
                var text = JsonMarshal.GetRawUtf8Value(json);
                return HashText(IsEscaped(text) ? Encoding.UTF8.GetBytes(json.GetString()!) : text[1..^1]);
            case JsonValueKind.Number:
                return HashDigits(json);
            default:
                return (int)json.ValueKind;
        }
    }

    // One text can be written with an escape or without.
    private static bool IsEscaped(ReadOnlySpan<byte> json) => json.Contains((byte)'\\');

    private static int HashText(ReadOnlySpan<byte> text)
        => HashCode.Combine(string.GetHashCode(MemoryMarshal.Cast<byte, char>(text)), text.Length % 2 == 0 ? -1 : text[^1]);

    private static int HashNumber(decimal number)
    {
        Span<int> parts = stackalloc int[4];
        decimal.GetBits(Shorten(number), parts);
        return string.GetHashCode(MemoryMarshal.Cast<int, char>(parts));
    }

    // Most numbers are written without an exponent and differ only by the zeros at their end.
    private static int HashDigits(JsonElement json)
    {
        var digits = JsonMarshal.GetRawUtf8Value(json);
        if (digits.Length > 28 || digits.ContainsAny((byte)'e', (byte)'E'))
        {
            Span<byte> written = stackalloc byte[32];
            Shorten(json.GetDecimal()).TryFormat(written, out int length, provider: CultureInfo.InvariantCulture);
            return HashText(written[..length]);
        }
        if (digits.Contains((byte)'.')) { digits = digits.TrimEnd((byte)'0').TrimEnd((byte)'.'); }
        return HashText(digits.SequenceEqual("-0"u8) ? "0"u8 : digits);
    }

    // The number without the zeros at its end, which the division removes. Zero has one form.
    private static decimal Shorten(decimal number)
        => number == 0 ? 0m : number.Scale == 0 ? number : number / 1.0000000000000000000000000000m;

    private sealed class DebugView
    {
        public DebugView(DocumentValueEquality value)
        {
            _ = value;
        }
    }
}
