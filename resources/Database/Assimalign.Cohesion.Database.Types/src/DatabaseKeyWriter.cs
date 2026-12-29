using System;
using System.Buffers.Binary;
using System.Text;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// Builds order-preserving, self-describing binary keys from typed scalar
/// components: comparing two encoded keys byte-wise (unsigned lexicographic) yields
/// the same result as comparing their components value-by-value.
/// </summary>
/// <remarks>
/// <para>
/// Every component starts with a tag byte — the component's <see cref="DatabaseType"/>
/// value — so keys are self-describing, nulls (<see cref="AppendNull"/>, tag 0) order
/// before every value, and components of different types order deterministically by
/// tag. Composite keys are built by appending components in significance order.
/// </para>
/// <para>
/// Encodings (all big-endian, chosen so byte order equals value order): integers are
/// sign-flipped; floating point uses the IEEE-754 total-order fold (negative zero
/// below zero, NaN canonicalized above positive infinity); decimals use normalized
/// scientific notation with complemented negatives; strings carry their
/// <see cref="Collation"/> identifier and its deterministic byte transform;
/// variable-length payloads are zero-escaped and terminated. <see cref="DatabaseType.Json"/>
/// and <see cref="DatabaseType.JsonBinary"/> are not orderable key components.
/// Date-time components carry their kind and date-time-offset components their
/// offset after the ordering ticks, so values that differ only there encode
/// differently; identity keys append the canonical form instead (see
/// <see cref="AppendDateTime"/> and <see cref="AppendDateTimeOffset"/>).
/// </para>
/// <para>
/// The writer is reusable: <see cref="Reset"/> clears it without releasing the buffer.
/// </para>
/// </remarks>
[global::System.Diagnostics.DebuggerDisplay("DatabaseKeyWriter")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Types.DatabaseKeyWriter.DebugView))]
public sealed class DatabaseKeyWriter
{
    private byte[] _buffer;
    private int _length;

    /// <summary>
    /// Initializes a new writer with the default initial capacity.
    /// </summary>
    public DatabaseKeyWriter()
        : this(64)
    {
    }

    /// <summary>
    /// Initializes a new writer with the given initial capacity.
    /// </summary>
    /// <param name="capacity">Initial buffer capacity in bytes.</param>
    public DatabaseKeyWriter(int capacity)
    {
        _buffer = new byte[Math.Max(capacity, 16)];
    }

    /// <summary>
    /// Gets the encoded key bytes written so far.
    /// </summary>
    public ReadOnlySpan<byte> WrittenSpan => _buffer.AsSpan(0, _length);

    /// <summary>
    /// Gets the number of bytes written.
    /// </summary>
    public int Length => _length;

    /// <summary>
    /// Copies the encoded key to a new array.
    /// </summary>
    /// <returns>The encoded key bytes.</returns>
    public byte[] ToArray() => WrittenSpan.ToArray();

    /// <summary>
    /// Clears the writer for reuse without releasing the buffer.
    /// </summary>
    public void Reset() => _length = 0;

    /// <summary>
    /// Appends a null component. Nulls order before every value of every type.
    /// </summary>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendNull()
    {
        WriteByte((byte)DatabaseType.Null);
        return this;
    }

    /// <summary>
    /// Appends a boolean component (false before true).
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendBoolean(bool value)
    {
        WriteByte((byte)DatabaseType.Boolean);
        WriteByte(value ? (byte)1 : (byte)0);
        return this;
    }

    /// <summary>
    /// Appends an 8-bit signed integer component.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendInt8(sbyte value)
    {
        WriteByte((byte)DatabaseType.Int8);
        WriteByte((byte)(value ^ sbyte.MinValue));
        return this;
    }

    /// <summary>
    /// Appends a 16-bit signed integer component.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendInt16(short value)
    {
        WriteByte((byte)DatabaseType.Int16);
        Span<byte> scratch = stackalloc byte[sizeof(short)];
        BinaryPrimitives.WriteUInt16BigEndian(scratch, (ushort)(value ^ short.MinValue));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a 32-bit signed integer component.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendInt32(int value)
    {
        WriteByte((byte)DatabaseType.Int32);
        Span<byte> scratch = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteUInt32BigEndian(scratch, (uint)(value ^ int.MinValue));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a 64-bit signed integer component.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendInt64(long value)
    {
        WriteByte((byte)DatabaseType.Int64);
        Span<byte> scratch = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteUInt64BigEndian(scratch, (ulong)(value ^ long.MinValue));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a 32-bit floating point component (IEEE-754 total order).
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendFloat32(float value)
    {
        WriteByte((byte)DatabaseType.Float32);
        Span<byte> scratch = stackalloc byte[sizeof(uint)];
        BinaryPrimitives.WriteUInt32BigEndian(scratch, KeyComponentEncoding.FoldSingle(value));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a 64-bit floating point component (IEEE-754 total order).
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendFloat64(double value)
    {
        WriteByte((byte)DatabaseType.Float64);
        Span<byte> scratch = stackalloc byte[sizeof(ulong)];
        BinaryPrimitives.WriteUInt64BigEndian(scratch, KeyComponentEncoding.FoldDouble(value));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a decimal component. Equal numbers give equal bytes, so the scale is lost.
    /// <see cref="DatabaseValueCodec"/> keeps it.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendDecimal(decimal value)
    {
        WriteByte((byte)DatabaseType.Decimal);
        KeyComponentEncoding.WriteDecimal(this, value);
        return this;
    }

    /// <summary>
    /// Appends a string component under an explicit collation.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <param name="collation">The collation defining the component's order.</param>
    /// <returns>This writer.</returns>
    /// <remarks>
    /// Case- and accent-folded keys preserve the canonical comparison value, not
    /// original spelling. Collation-equal strings encode identically. The original
    /// value belongs in row storage; appending it here would break unique equality.
    /// </remarks>
    /// <exception cref="DatabaseTypeException">The string contains invalid UTF-16.</exception>
    public DatabaseKeyWriter AppendString(string value, Collation collation)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(collation);

        // Size and validate before changing the writer. Only U+0000 folds to a
        // zero byte. Leave room ahead of the payload to expand escapes in place.
        int length = collation.GetSortKeyLength(value, out bool ascii);
        int zeros = value.AsSpan().Count('\0');
        int end = checked(_length + 4 + length + zeros);
        EnsureCapacity(end - _length);
        var payload = _buffer.AsSpan(_length + 2 + zeros, length);
        collation.WriteSortKey(value, ascii, payload);
        _buffer[_length++] = (byte)DatabaseType.String;
        _buffer[_length++] = collation.Id;
        if (zeros != 0)
        {
            KeyComponentEncoding.WriteEscaped(this, payload);
        }
        else
        {
            _buffer[end - 2] = KeyComponentEncoding.Escape;
            _buffer[end - 1] = KeyComponentEncoding.Terminator;
            _length = end;
        }
        return this;
    }

    /// <summary>
    /// Appends a binary component (unsigned lexicographic byte order).
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendBinary(ReadOnlySpan<byte> value)
    {
        WriteByte((byte)DatabaseType.Binary);
        KeyComponentEncoding.WriteEscaped(this, value);
        return this;
    }

    /// <summary>
    /// Appends a date component.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendDate(DateOnly value)
    {
        WriteByte((byte)DatabaseType.Date);
        Span<byte> scratch = stackalloc byte[sizeof(int)];
        BinaryPrimitives.WriteUInt32BigEndian(scratch, (uint)(value.DayNumber ^ int.MinValue));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a time-of-day component.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendTime(TimeOnly value)
    {
        WriteByte((byte)DatabaseType.Time);
        Span<byte> scratch = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteUInt64BigEndian(scratch, (ulong)(value.Ticks ^ long.MinValue));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a date-time component ordered by ticks. The kind follows the ticks
    /// so it round-trips; it therefore breaks ticks ties, and two values that
    /// differ only in <see cref="DateTime.Kind"/> encode as different keys.
    /// </summary>
    /// <remarks>
    /// This is the value encoding. A key whose byte equality must match an
    /// equality that ignores the kind (SQL <c>TIMESTAMP</c>) appends the value's
    /// identity form, <c>DateTime.SpecifyKind(value, DateTimeKind.Unspecified)</c>;
    /// see the type system design's time-identity rule.
    /// </remarks>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendDateTime(DateTime value)
    {
        WriteByte((byte)DatabaseType.DateTime);
        Span<byte> scratch = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteUInt64BigEndian(scratch, (ulong)(value.Ticks ^ long.MinValue));
        WriteBytes(scratch);
        WriteByte((byte)value.Kind);
        return this;
    }

    /// <summary>
    /// Appends a date-time-offset component ordered by its UTC instant; the offset is
    /// preserved for round-tripping and breaks instant ties deterministically, so the
    /// same instant at two offsets encodes as two different keys.
    /// </summary>
    /// <remarks>
    /// This is the value encoding. A key whose byte equality must match instant
    /// equality (SQL <c>TIMESTAMP WITH TIME ZONE</c>) appends the value's identity
    /// form, <c>value.ToUniversalTime()</c> (offset zero); see the type system
    /// design's time-identity rule.
    /// </remarks>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendDateTimeOffset(DateTimeOffset value)
    {
        WriteByte((byte)DatabaseType.DateTimeOffset);
        Span<byte> scratch = stackalloc byte[sizeof(long) + sizeof(short)];
        BinaryPrimitives.WriteUInt64BigEndian(scratch, (ulong)(value.UtcTicks ^ long.MinValue));
        BinaryPrimitives.WriteUInt16BigEndian(scratch[sizeof(long)..], (ushort)((short)value.Offset.TotalMinutes ^ short.MinValue));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a duration component.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendTimeSpan(TimeSpan value)
    {
        WriteByte((byte)DatabaseType.TimeSpan);
        Span<byte> scratch = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteUInt64BigEndian(scratch, (ulong)(value.Ticks ^ long.MinValue));
        WriteBytes(scratch);
        return this;
    }

    /// <summary>
    /// Appends a GUID component ordered by its RFC 4122 big-endian byte sequence.
    /// </summary>
    /// <param name="value">The value to append.</param>
    /// <returns>This writer.</returns>
    public DatabaseKeyWriter AppendGuid(Guid value)
    {
        WriteByte((byte)DatabaseType.Guid);
        Span<byte> scratch = stackalloc byte[16];
        value.TryWriteBytes(scratch, bigEndian: true, out _);
        WriteBytes(scratch);
        return this;
    }

    /// <summary>Appends a vector in lexicographic coordinate order.</summary>
    /// <param name="value">The vector to encode.</param>
    /// <returns>This writer.</returns>
    /// <exception cref="ArgumentNullException">The vector is null.</exception>
    /// <exception cref="OverflowException">The resulting key length exceeds <see cref="int.MaxValue"/>.</exception>
    public DatabaseKeyWriter AppendVector(DatabaseVector value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int length = sizeof(uint) * (value.Dimension + 1);
        int end = checked(_length + 1 + length);
        EnsureCapacity(end - _length);
        _buffer[_length] = (byte)DatabaseType.Vector;
        VectorComponentEncoding.Write(_buffer.AsSpan(_length + 1, length), value.Components);
        _length = end;
        return this;
    }

    /// <summary>
    /// Appends a geometry component with its SRID.
    /// </summary>
    /// <param name="value">The planar value.</param>
    /// <returns>This writer.</returns>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public DatabaseKeyWriter AppendGeometry(DatabaseGeometry value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = value.ToWkb(true);
        WriteByte((byte)DatabaseType.Geometry);
        WriteBytes(bytes);
        return this;
    }

    /// <summary>
    /// Appends a geography component with its SRID.
    /// </summary>
    /// <param name="value">The geographic value.</param>
    /// <returns>This writer.</returns>
    /// <exception cref="ArgumentNullException">The value is null.</exception>
    /// <exception cref="DatabaseTypeException">A line or ring is structurally incomplete.</exception>
    public DatabaseKeyWriter AppendGeography(DatabaseGeography value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var bytes = value.ToWkb(true);
        WriteByte((byte)DatabaseType.Geography);
        WriteBytes(bytes);
        return this;
    }

    internal void WriteByte(byte value)
    {
        EnsureCapacity(1);
        _buffer[_length++] = value;
    }

    internal void WriteBytes(ReadOnlySpan<byte> values)
    {
        EnsureCapacity(values.Length);
        values.CopyTo(_buffer.AsSpan(_length));
        _length += values.Length;
    }

    private void EnsureCapacity(int additional)
    {
        if (_length + additional <= _buffer.Length)
        {
            return;
        }

        int newSize = Math.Max(_buffer.Length * 2, _length + additional);
        Array.Resize(ref _buffer, newSize);
    }

    private sealed class DebugView
    {
        private readonly global::Assimalign.Cohesion.Database.Types.DatabaseKeyWriter _target;

        public DebugView(global::Assimalign.Cohesion.Database.Types.DatabaseKeyWriter value)
        {
            _target = value;
        }

        public int Length => _target.Length;
    }
}
