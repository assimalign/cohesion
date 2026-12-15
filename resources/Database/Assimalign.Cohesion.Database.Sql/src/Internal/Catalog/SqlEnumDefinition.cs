using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json.Serialization;

using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Internal;

// Kind 11 stores the declaration in key order. IDs are local to the type and
// never carry ordering semantics. The short field names keep the tuple small.
internal sealed record SqlEnumLabel(
    [property: JsonPropertyName("i")] int Id,
    [property: JsonPropertyName("t")] string Text,
    [property: JsonPropertyName("k")] ReadOnlyMemory<byte> Key);

internal sealed record SqlEnumValue(string TypeName, SqlEnumLabel Label)
{
    public override string ToString() => Label.Text;
}

[DebuggerDisplay("{Name,nq}")]
[DebuggerTypeProxy(typeof(DebugView))]
internal sealed class SqlEnumDefinition
{
    internal const int MaxKeyLength = 32;
    private readonly Dictionary<int, SqlEnumValue> _byId = new();
    private readonly Dictionary<string, SqlEnumValue> _byText = new(StringComparer.Ordinal);

    public SqlEnumDefinition(string name, IReadOnlyList<SqlEnumLabel> labels)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(labels);
        Name = name;
        Labels = Array.AsReadOnly(labels.ToArray());
        ReadOnlySpan<byte> previous = default;
        foreach (var label in Labels)
        {
            if (label is null || label.Id <= 0 || label.Text is null || !IsValid(label.Text) ||
                label.Key.Length is 0 or > MaxKeyLength || label.Key.Span[^1] == 0 ||
                previous.SequenceCompareTo(label.Key.Span) >= 0)
            {
                throw new ArgumentException(ErrorMessages.EnumCatalogInvalid);
            }
            previous = label.Key.Span;
            var value = new SqlEnumValue(name, label);
            _byId.Add(label.Id, value);
            _byText.Add(label.Text, value);
        }
    }

    public string Name { get; }
    public IReadOnlyList<SqlEnumLabel> Labels { get; }

    // REL_16_6 pg_enum.c EnumValuesCreate checks bytes, not characters.
    private static bool IsValid(string text) => !text.Contains('\0') && Encoding.UTF8.GetByteCount(text) <= 63;

    internal static SqlEnumDefinition Create(string name, IReadOnlyList<string> labels)
    {
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (string text in labels.Order(StringComparer.Ordinal))
        {
            Validate(text);
            if (!ids.TryAdd(text, ids.Count + 1)) { throw Duplicate(text); }
        }

        // Bisect in declaration order so a large initial list stays shallow.
        var stored = new SqlEnumLabel[labels.Count];
        Fill(0, stored.Length, default, default);
        return new SqlEnumDefinition(name, stored);

        void Fill(int start, int end, ReadOnlySpan<byte> lower, ReadOnlySpan<byte> upper)
        {
            if (start == end) { return; }
            int middle = start + (end - start) / 2;
            byte[] key = Between(lower, upper);
            string text = labels[middle];
            stored[middle] = new SqlEnumLabel(ids[text], text, key);
            Fill(start, middle, lower, key);
            Fill(middle + 1, end, key, upper);
        }
    }

    private static void Validate(string text)
    {
        if (!IsValid(text)) { throw new SqlCatalogException("CS02110", ErrorMessages.EnumLabelInvalid); }
    }

    private static SqlCatalogException Duplicate(string text)
        => new("CS03050", string.Format(CultureInfo.CurrentCulture, ErrorMessages.EnumLabelDuplicate, text));

    private int Position(string text)
    {
        for (int i = 0; i < Labels.Count; i++)
        {
            if (Labels[i].Text == text) { return i; }
        }
        throw new SqlCatalogException("CS02112", string.Format(CultureInfo.CurrentCulture, ErrorMessages.EnumLabelMissing, Name, text));
    }

    // REL_16_6 pg_enum.c checks duplicates before resolving the neighbor.
    internal SqlEnumDefinition Add(string text, bool ifNotExists, string? neighbor, bool after)
    {
        Validate(text);
        if (_byText.ContainsKey(text))
        {
            if (ifNotExists) { return this; }
            throw Duplicate(text);
        }
        int position = neighbor is null ? Labels.Count : Position(neighbor) + (after ? 1 : 0);
        byte[] key = Between(position == 0 ? default : Labels[position - 1].Key.Span,
            position == Labels.Count ? default : Labels[position].Key.Span);
        int id = Labels.Count == 0 ? 1 : checked(_byId.Keys.Max() + 1);
        var labels = Labels.ToList();
        labels.Insert(position, new SqlEnumLabel(id, text, key));
        return new SqlEnumDefinition(Name, labels);
    }

    internal SqlEnumDefinition Rename(string oldLabel, string text)
    {
        Validate(text);
        int position = Position(oldLabel);
        if (_byText.ContainsKey(text)) { throw Duplicate(text); }
        var labels = Labels.ToArray();
        labels[position] = labels[position] with { Text = text };
        return new SqlEnumDefinition(Name, labels);
    }

    // Base-256 fractions have no trailing zero. Missing digits on the left
    // are zero. Once the prefix is strictly below the upper bound it is free
    // to grow, even when the lower key is a prefix of the upper key.
    internal static byte[] Between(ReadOnlySpan<byte> lower, ReadOnlySpan<byte> upper)
    {
        Span<byte> result = stackalloc byte[MaxKeyLength];
        bool open = upper.IsEmpty;
        for (int i = 0; i < result.Length; i++)
        {
            int low = i < lower.Length ? lower[i] : 0;
            int high = open ? 256 : upper[i];
            if (high - low > 1)
            {
                result[i] = (byte)((low + high) / 2);
                return result[..(i + 1)].ToArray();
            }
            result[i] = (byte)low;
            open |= low < high;
        }
        throw new SqlCatalogException("CS02111", ErrorMessages.EnumOrderLimit);
    }

    internal SqlEnumValue ReadKey(ReadOnlySpan<byte> key)
    {
        int low = 0, high = Labels.Count;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            var label = Labels[middle];
            int order = key.SequenceCompareTo(label.Key.Span);
            if (order == 0) { return Read(label.Id); }
            if (order < 0) { high = middle; }
            else { low = middle + 1; }
        }
        throw new DatabaseTypeException(ErrorMessages.EnumCatalogInvalid);
    }

    internal SqlEnumValue Read(int id) => _byId.TryGetValue(id, out var value)
        ? value : throw new DatabaseTypeException(ErrorMessages.EnumCatalogInvalid);

    internal SqlEnumValue? Find(string text) => _byText.GetValueOrDefault(text);

    private sealed class DebugView
    {
        private readonly SqlEnumDefinition _type;
        public DebugView(SqlEnumDefinition type) => _type = type;
        public string Name => _type.Name;
        public IReadOnlyList<SqlEnumLabel> Labels => _type.Labels;
    }
}
