using System;
using System.Buffers.Binary;
using System.Text;

using Assimalign.Cohesion.Database.Types.Internal;

namespace Assimalign.Cohesion.Database.Types;

/// <summary>
/// Decodes keys produced by <see cref="DatabaseKeyWriter"/> component by component.
/// Keys are self-describing: <see cref="PeekType"/> reveals the next component's
/// type before it is read.
/// </summary>
[global::System.Diagnostics.DebuggerDisplay("DatabaseKeyReader")]
[global::System.Diagnostics.DebuggerTypeProxy(typeof(global::Assimalign.Cohesion.Database.Types.DatabaseKeyReader.DebugView))]
public ref struct DatabaseKeyReader
{
    private const int maxOffsetMinutes = 14 * 60;

    private static readonly UTF8Encoding _strictUtf8 = new(false, true);

    private readonly ReadOnlySpan<byte> _source;
    private int _position;

    /// <summary>
    /// Initializes a reader over an encoded key.
    /// </summary>
    /// <param name="source">The encoded key bytes.</param>
    public DatabaseKeyReader(ReadOnlySpan<byte> source)
    {
        _source = source;
        _position = 0;
    }

    /// <summary>
    /// Gets a value indicating whether the reader has consumed every component.
    /// </summary>
    public readonly bool IsAtEnd => _position >= _source.Length;

    /// <summary>
    /// Consumes the next component without materializing its value. Components are
    /// self-delimiting, so a caller that does not need a component (the SQL engine's
    /// rows skip the component a dropped column left behind) walks past it without
    /// allocating its string or byte payload or parsing its digits. The component is
    /// checked as strictly as the typed read, including the tag, collation and UTF-8
    /// for a string, escape sequences, terminator and length. Only the typed read finds a decimal,
    /// date or time that is outside the range of its type.
    /// </summary>
    /// <exception cref="DatabaseTypeException">
    /// The reader is at the end of the key, or the component is malformed or truncated.
    /// </exception>
    public void Skip()
    {
        var type = PeekType();
        _position++;

        SkipPayload(type);
    }

    private void SkipPayload(DatabaseType type)
    {
        switch (type)
        {
            case DatabaseType.Null:
                break;
            case DatabaseType.Boolean:
            case DatabaseType.Int8:
                TakeSpan(1);
                break;
            case DatabaseType.Int16:
                TakeSpan(sizeof(short));
                break;
            case DatabaseType.Int32:
            case DatabaseType.Float32:
            case DatabaseType.Date:
                TakeSpan(sizeof(int));
                break;
            case DatabaseType.Int64:
            case DatabaseType.Float64:
            case DatabaseType.Time:
            case DatabaseType.TimeSpan:
                TakeSpan(sizeof(long));
                break;
            case DatabaseType.DateTime:
                TakeSpan(sizeof(long) + 1);
                break;
            case DatabaseType.DateTimeOffset:
                TakeSpan(sizeof(long) + sizeof(short));
                break;
            case DatabaseType.Guid:
                TakeSpan(16);
                break;
            case DatabaseType.Decimal:
                if (DecimalValueEncoding.IsNext(_source, _position)) { DecimalValueEncoding.Take(_source, ref _position); }
                else { KeyComponentEncoding.SkipDecimal(_source, ref _position); }
                break;
            case DatabaseType.String:
                Collation.FromId(Take());
                KeyComponentEncoding.SkipEscaped(_source, ref _position, validateUtf8: true);
                break;
            case DatabaseType.Binary:
                KeyComponentEncoding.SkipEscaped(_source, ref _position);
                break;
            case DatabaseType.Array:
                ReadArrayPayload(materialize: false);
                break;
            case DatabaseType.Geometry:
            case DatabaseType.Geography:
                GeometryBinary.Component(_source, ref _position, materialize: false, geography: type == DatabaseType.Geography);
                return;
            case DatabaseType.Vector:
                VectorComponentEncoding.TakeCoordinates(_source, ref _position);
                break;
            default:
                throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseKeyReaderSkipDatabaseType2, type));
        }
    }

    /// <summary>
    /// Returns the type of the next component without consuming it.
    /// </summary>
    /// <returns>The next component's type.</returns>
    /// <exception cref="DatabaseTypeException">The reader is at the end of the key.</exception>
    public readonly DatabaseType PeekType()
    {
        if (IsAtEnd)
        {
            throw new DatabaseTypeException(ErrorMessages.DatabaseKeyReaderPeekTypeDatabaseType);
        }

        return (DatabaseType)_source[_position];
    }

    /// <summary>
    /// Consumes a null component.
    /// </summary>
    /// <returns>Always <c>null</c>.</returns>
    public object? ReadNull()
    {
        Expect(DatabaseType.Null);
        return null;
    }

    /// <summary>
    /// Consumes a boolean component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public bool ReadBoolean()
    {
        Expect(DatabaseType.Boolean);
        return ReadBooleanPayload();
    }

    private bool ReadBooleanPayload()
    {
        return Take() != 0;
    }

    /// <summary>
    /// Consumes an 8-bit signed integer component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public sbyte ReadInt8()
    {
        Expect(DatabaseType.Int8);
        return ReadInt8Payload();
    }

    private sbyte ReadInt8Payload()
    {
        return (sbyte)((sbyte)Take() ^ sbyte.MinValue);
    }

    /// <summary>
    /// Consumes a 16-bit signed integer component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public short ReadInt16()
    {
        Expect(DatabaseType.Int16);
        return ReadInt16Payload();
    }

    private short ReadInt16Payload()
    {
        return (short)((short)BinaryPrimitives.ReadUInt16BigEndian(TakeSpan(sizeof(short))) ^ short.MinValue);
    }

    /// <summary>
    /// Consumes a 32-bit signed integer component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public int ReadInt32()
    {
        Expect(DatabaseType.Int32);
        return ReadInt32Payload();
    }

    private int ReadInt32Payload()
    {
        return (int)BinaryPrimitives.ReadUInt32BigEndian(TakeSpan(sizeof(int))) ^ int.MinValue;
    }

    /// <summary>
    /// Consumes a 64-bit signed integer component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public long ReadInt64()
    {
        Expect(DatabaseType.Int64);
        return ReadInt64Payload();
    }

    private long ReadInt64Payload()
    {
        return (long)BinaryPrimitives.ReadUInt64BigEndian(TakeSpan(sizeof(long))) ^ long.MinValue;
    }

    /// <summary>
    /// Consumes a 32-bit floating point component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public float ReadFloat32()
    {
        Expect(DatabaseType.Float32);
        return ReadFloat32Payload();
    }

    private float ReadFloat32Payload()
    {
        return KeyComponentEncoding.UnfoldSingle(BinaryPrimitives.ReadUInt32BigEndian(TakeSpan(sizeof(uint))));
    }

    /// <summary>
    /// Consumes a 64-bit floating point component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public double ReadFloat64()
    {
        Expect(DatabaseType.Float64);
        return ReadFloat64Payload();
    }

    private double ReadFloat64Payload()
    {
        return KeyComponentEncoding.UnfoldDouble(BinaryPrimitives.ReadUInt64BigEndian(TakeSpan(sizeof(ulong))));
    }

    /// <summary>
    /// Consumes a decimal component. One that <see cref="DatabaseValueCodec"/> wrote has its original scale. A key
    /// holds only the number, and the result has no zeros at the end.
    /// </summary>
    /// <returns>The decoded value.</returns>
    /// <exception cref="DatabaseTypeException">The next component is missing, malformed, of another type or outside the range of its type.</exception>
    public decimal ReadDecimal()
    {
        Expect(DatabaseType.Decimal);
        return ReadDecimalPayload();
    }

    private decimal ReadDecimalPayload()
    {
        return DecimalValueEncoding.IsNext(_source, _position) ? DecimalValueEncoding.Read(_source, ref _position)
            : KeyComponentEncoding.ReadDecimal(_source, ref _position);
    }

    /// <summary>
    /// Consumes a string component, returning its value and collation.
    /// </summary>
    /// <param name="collation">The collation the component was encoded under.</param>
    /// <returns>The canonical comparison value; folding collations do not preserve original spelling.</returns>
    /// <exception cref="DatabaseTypeException">The component is malformed or contains invalid UTF-8.</exception>
    public string ReadString(out Collation collation)
    {
        Expect(DatabaseType.String);
        return ReadStringPayload(out collation);
    }

    private string ReadStringPayload(out Collation collation)
    {
        collation = Collation.FromId(Take());
        var bytes = KeyComponentEncoding.ReadEscaped(_source, ref _position, out int zeros);
        if (zeros != 0) { bytes = KeyComponentEncoding.Unescape(bytes, zeros); }
        if (Ascii.IsValid(bytes))
        {
            return string.Create(bytes.Length, bytes, static (chars, input) => Ascii.ToUtf16(input, chars, out _));
        }
        try
        {
            return _strictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException exception)
        {
            throw new DatabaseTypeException(ErrorMessages.StringUtf8Invalid, exception);
        }
    }

    /// <summary>
    /// Consumes a binary component.
    /// </summary>
    /// <returns>The decoded bytes.</returns>
    public byte[] ReadBinary()
    {
        Expect(DatabaseType.Binary);
        return ReadBinaryPayload();
    }

    private byte[] ReadBinaryPayload()
    {
        var payload = KeyComponentEncoding.ReadEscaped(_source, ref _position, out int zeros);
        return KeyComponentEncoding.Unescape(payload, zeros);
    }

    /// <summary>
    /// Consumes a date component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    /// <exception cref="DatabaseTypeException">The next component is missing, malformed, of another type or outside the range of its type.</exception>
    public DateOnly ReadDate()
    {
        Expect(DatabaseType.Date);
        return ReadDatePayload();
    }

    private DateOnly ReadDatePayload()
    {
        int dayNumber = (int)BinaryPrimitives.ReadUInt32BigEndian(TakeSpan(sizeof(int))) ^ int.MinValue;
        if ((uint)dayNumber > (uint)DateOnly.MaxValue.DayNumber) { throw OutOfRange(DatabaseType.Date); }
        return DateOnly.FromDayNumber(dayNumber);
    }

    /// <summary>
    /// Consumes a time-of-day component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    /// <exception cref="DatabaseTypeException">The next component is missing, malformed, of another type or outside the range of its type.</exception>
    public TimeOnly ReadTime()
    {
        Expect(DatabaseType.Time);
        return ReadTimePayload();
    }

    private TimeOnly ReadTimePayload()
    {
        long ticks = (long)BinaryPrimitives.ReadUInt64BigEndian(TakeSpan(sizeof(long))) ^ long.MinValue;
        if ((ulong)ticks > (ulong)TimeOnly.MaxValue.Ticks) { throw OutOfRange(DatabaseType.Time); }
        return new TimeOnly(ticks);
    }

    /// <summary>
    /// Consumes a date-time component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    /// <exception cref="DatabaseTypeException">The next component is missing, malformed, of another type or outside the range of its type.</exception>
    public DateTime ReadDateTime()
    {
        Expect(DatabaseType.DateTime);
        return ReadDateTimePayload();
    }

    private DateTime ReadDateTimePayload()
    {
        long ticks = (long)BinaryPrimitives.ReadUInt64BigEndian(TakeSpan(sizeof(long))) ^ long.MinValue;
        var kind = (DateTimeKind)Take();
        if ((ulong)ticks > (ulong)DateTime.MaxValue.Ticks || kind > DateTimeKind.Local) { throw OutOfRange(DatabaseType.DateTime); }
        return new DateTime(ticks, kind);
    }

    /// <summary>
    /// Consumes a date-time-offset component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    /// <exception cref="DatabaseTypeException">The next component is missing, malformed, of another type or outside the range of its type.</exception>
    public DateTimeOffset ReadDateTimeOffset()
    {
        Expect(DatabaseType.DateTimeOffset);
        return ReadDateTimeOffsetPayload();
    }

    private DateTimeOffset ReadDateTimeOffsetPayload()
    {
        long utcTicks = (long)BinaryPrimitives.ReadUInt64BigEndian(TakeSpan(sizeof(long))) ^ long.MinValue;
        short offsetMinutes = (short)((short)BinaryPrimitives.ReadUInt16BigEndian(TakeSpan(sizeof(short))) ^ short.MinValue);
        long localTicks = unchecked(utcTicks + (offsetMinutes * TimeSpan.TicksPerMinute));
        if (offsetMinutes is < -maxOffsetMinutes or > maxOffsetMinutes
            || (ulong)utcTicks > (ulong)DateTime.MaxValue.Ticks
            || (ulong)localTicks > (ulong)DateTime.MaxValue.Ticks)
        {
            throw OutOfRange(DatabaseType.DateTimeOffset);
        }
        return new DateTimeOffset(localTicks, TimeSpan.FromMinutes(offsetMinutes));
    }

    /// <summary>
    /// Consumes a duration component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public TimeSpan ReadTimeSpan()
    {
        Expect(DatabaseType.TimeSpan);
        return ReadTimeSpanPayload();
    }

    private TimeSpan ReadTimeSpanPayload()
    {
        long ticks = (long)BinaryPrimitives.ReadUInt64BigEndian(TakeSpan(sizeof(long))) ^ long.MinValue;
        return new TimeSpan(ticks);
    }

    /// <summary>
    /// Consumes a GUID component.
    /// </summary>
    /// <returns>The decoded value.</returns>
    public Guid ReadGuid()
    {
        Expect(DatabaseType.Guid);
        return ReadGuidPayload();
    }

    private Guid ReadGuidPayload()
    {
        return new Guid(TakeSpan(16), bigEndian: true);
    }

    /// <summary>Consumes a vector component, validating its dimension, coordinates and terminator.</summary>
    /// <returns>The decoded vector, which owns its components.</returns>
    /// <exception cref="DatabaseTypeException">The next component is missing, malformed or of another type.</exception>
    public DatabaseVector ReadVector()
    {
        Expect(DatabaseType.Vector);
        return VectorComponentEncoding.Decode(VectorComponentEncoding.TakeCoordinates(_source, ref _position));
    }

    /// <summary>
    /// Reads a planar geometry component.
    /// </summary>
    /// <returns>The decoded geometry.</returns>
    /// <exception cref="DatabaseTypeException">Missing, malformed or mistyped component.</exception>
    public DatabaseGeometry ReadGeometry()
    {
        Expect(DatabaseType.Geometry);
        return GeometryBinary.Component(_source, ref _position, materialize: true, geography: false)!;
    }

    /// <summary>
    /// Reads a geographic component.
    /// </summary>
    /// <returns>The validated geography.</returns>
    /// <exception cref="DatabaseTypeException">Missing, malformed or mistyped component.</exception>
    public DatabaseGeography ReadGeography()
    {
        Expect(DatabaseType.Geography);
        return DatabaseGeography.Create(GeometryBinary.Component(_source, ref _position, materialize: true, geography: false)!);
    }

    internal Array ReadArray()
    {
        Expect(DatabaseType.Array);
        return ReadArrayPayload(materialize: true)!;
    }

    private Array? ReadArrayPayload(bool materialize)
    {
        try
        {
            var element = (DatabaseType)Take();
            if (element is < DatabaseType.Boolean or > DatabaseType.Character)
            {
                throw new DatabaseTypeException(ErrorMessages.ArrayElementInvalid);
            }
            int count = BinaryPrimitives.ReadInt32BigEndian(TakeSpan(sizeof(int)));
            if ((uint)count > ArrayElements.MaximumCount) { throw new DatabaseTypeException(ErrorMessages.ArrayCount); }
            var map = TakeSpan((count + 7) / 8);
            if (count % 8 != 0 && map[^1] >> (count % 8) != 0)
            {
                throw new DatabaseTypeException(ErrorMessages.ArrayCellMalformed);
            }

            // Prove the complete run fits before allocating the result. This
            // also bounds all-null arrays by the actual bitmap on the wire.
            var payload = element switch
            {
                DatabaseType.Character or DatabaseType.Json => DatabaseType.String,
                DatabaseType.JsonBinary => DatabaseType.Binary,
                _ => element,
            };
            int start = _position;
            for (int i = 0; i < count; i++)
            {
                if (ArrayComponentEncoding.IsNull(map, i)) { continue; }
                if (payload == DatabaseType.String && PeekType() != (DatabaseType)Collation.Binary.Id ||
                    payload == DatabaseType.Boolean && (byte)PeekType() > 1)
                {
                    throw new DatabaseTypeException(ErrorMessages.ArrayCellMalformed);
                }
                SkipPayload(payload);
            }
            if (!materialize) { return null; }

            _position = start;
            var result = ArrayElements.Create(element, count);
            for (int i = 0; i < count; i++)
            {
                if (ArrayComponentEncoding.IsNull(map, i)) { continue; }
                result[i] = payload switch
                {
                    DatabaseType.Boolean => ReadBooleanPayload(),
                    DatabaseType.Int8 => ReadInt8Payload(),
                    DatabaseType.Int16 => ReadInt16Payload(),
                    DatabaseType.Int32 => ReadInt32Payload(),
                    DatabaseType.Int64 => ReadInt64Payload(),
                    DatabaseType.Float32 => ReadFloat32Payload(),
                    DatabaseType.Float64 => ReadFloat64Payload(),
                    DatabaseType.Decimal => ReadDecimalPayload(),
                    DatabaseType.String => ReadStringPayload(out _),
                    DatabaseType.Binary => ReadBinaryPayload(),
                    DatabaseType.Date => ReadDatePayload(),
                    DatabaseType.Time => ReadTimePayload(),
                    DatabaseType.DateTime => ReadDateTimePayload(),
                    DatabaseType.DateTimeOffset => ReadDateTimeOffsetPayload(),
                    DatabaseType.TimeSpan => ReadTimeSpanPayload(),
                    DatabaseType.Guid => ReadGuidPayload(),
                    _ => throw new DatabaseTypeException(ErrorMessages.ArrayElementInvalid),
                };
            }
            return (Array)result;
        }
        catch (Exception exception) when (exception is ArgumentException or OverflowException or FormatException)
        {
            throw new DatabaseTypeException(ErrorMessages.ArrayCellMalformed, exception);
        }
    }

    private void Expect(DatabaseType expected)
    {
        var actual = PeekType();

        if (actual != expected)
        {
            throw new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.DatabaseKeyReaderExpectDatabaseType, expected, actual));
        }

        _position++;
    }

    // The bytes come from a file or a peer, so a value that its type cannot hold is a malformed
    // key. .NET's own argument exceptions would pass every caller that expects a type exception.
    private static DatabaseTypeException OutOfRange(DatabaseType type)
    {
        return new DatabaseTypeException(string.Format(System.Globalization.CultureInfo.CurrentCulture, ErrorMessages.KeyComponentOutOfRange, type));
    }

    private byte Take()
    {
        if (_position >= _source.Length)
        {
            throw new DatabaseTypeException(ErrorMessages.DatabaseKeyReaderTakeDatabaseType);
        }

        return _source[_position++];
    }

    private ReadOnlySpan<byte> TakeSpan(int length)
    {
        if (length > _source.Length - _position)
        {
            throw new DatabaseTypeException(ErrorMessages.DatabaseKeyReaderTakeDatabaseType);
        }

        var span = _source.Slice(_position, length);
        _position += length;
        return span;
    }

    private sealed class DebugView
    {
        private readonly bool _value0;

        public DebugView(global::Assimalign.Cohesion.Database.Types.DatabaseKeyReader value)
        {
            _value0 = value.IsAtEnd;
        }

        public bool IsAtEnd => _value0;
    }
}
