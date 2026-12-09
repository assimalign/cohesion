using System;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Storage.Tests;

[Collection(nameof(StorageEventSourceCollection))]
public sealed class StorageTempSeekTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "temp-seek-" + Guid.NewGuid().ToString("N"));

    [Theory(DisplayName = "Cohesion Test [Storage] - Saved temp positions read records on and across page boundaries (#1789)")]
    [InlineData(0)]
    [InlineData(8152)]
    [InlineData(8154)]
    [InlineData(8156)]
    [InlineData(20000)]
    public void OpenReader_SavedPositions_ShouldReadExactSuffix(int prefix)
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun();
        run.Append(new byte[prefix]);
        long position = run.Position;
        byte[] payload = Enumerable.Range(0, 20000).Select(i => (byte)i).ToArray();
        run.Append(payload); long empty = run.Position; run.Append([]);
        long tail = run.Position; run.Append([3, 1, 4]); long end = run.Position; run.Seal();
        var buffer = new byte[run.MaximumRecordLength];
        // Act / Assert
        using var reader = run.OpenReader(8192, position);
        reader.TryRead(buffer, out int size).ShouldBeTrue(); size.ShouldBe(payload.Length); buffer.ShouldBe(payload);
        reader.TryRead(buffer, out size).ShouldBeTrue(); size.ShouldBe(0);
        reader.TryRead(buffer, out size).ShouldBeTrue(); buffer[..size].ShouldBe(new byte[] { 3, 1, 4 });
        reader.TryRead(buffer, out _).ShouldBeFalse();
        using var atEmpty = run.OpenReader(8192, empty); atEmpty.TryRead(buffer, out size).ShouldBeTrue(); size.ShouldBe(0);
        using var atTail = run.OpenReader(8192, tail); atTail.TryRead(buffer, out size).ShouldBeTrue(); size.ShouldBe(3);
        using var atEnd = run.OpenReader(8192, end); atEnd.TryRead(buffer, out _).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Temp seek validates the visited page and permanently fails after damage (#1789)")]
    public void OpenReader_DamageAfterSeek_ShouldRefuse()
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun(); run.Append(new byte[20000]);
        long position = run.Position; run.Append(new byte[20000]); run.Seal();
        using var reader = run.OpenReader(8192, position);
        RandomAccess.Write(RunFile(run).SafeFileHandle, new byte[] { 123 }, 2 * 8192 + 64);
        // Act / Assert
        Should.Throw<StorageTempException>(() => reader.TryRead(new byte[20000], out _)).Code.ShouldBe("CK05004");
        Should.Throw<StorageTempException>(() => reader.TryRead(new byte[20000], out _)).Code.ShouldBe("CK05004");
        Should.Throw<StorageTempException>(() => reader.Seek(0)).Code.ShouldBe("CK05004");
        Should.Throw<StorageTempException>(() => reader.SeekFixedRecord(0)).Code.ShouldBe("CK05004");
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - Seeking inside a temp record or its length prefix fails the next read (#1789)")]
    [InlineData(1, false)]
    [InlineData(4, false)]
    [InlineData(8160, false)]
    [InlineData(16320, false)]
    [InlineData(20008, false)]
    [InlineData(4, true)]
    [InlineData(8160, true)]
    public void Seek_InteriorPosition_ShouldPermanentlyFailTheNextRead(int position, bool fixedWidth)
    {
        // Arrange: zero payload bytes would decode as a plausible empty record.
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun();
        var buffer = new byte[20000];
        run.Append(buffer);
        run.Append(fixedWidth ? buffer : new byte[16]);
        run.Seal();
        using var reader = run.OpenReader(StorageTempSpace.PageSize);
        using var positioned = run.OpenReader(StorageTempSpace.PageSize, position);

        // Act
        reader.Seek(position);

        // Assert
        Should.Throw<StorageTempException>(() => reader.TryRead(buffer, out _)).Code.ShouldBe("CK05004");
        Should.Throw<StorageTempException>(() => reader.Seek(0)).Code.ShouldBe("CK05004");
        Should.Throw<StorageTempException>(() => positioned.TryRead(buffer, out _)).Code.ShouldBe("CK05004");
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - One temp reader seeks by saved position and fixed ordinal through framed pages (#1789)")]
    [InlineData(0)]
    [InlineData(12)]
    [InlineData(8154)]
    [InlineData(8156)]
    [InlineData(20000)]
    public void Seek_FixedRecord_ShouldReuseCursorAcrossPageBoundaries(int width)
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun();
        var starts = new long[12];
        var buffer = new byte[width];
        for (int i = 0; i < starts.Length; i++)
        {
            starts[i] = run.Position;
            Array.Fill(buffer, (byte)i);
            run.Append(buffer);
        }
        run.Seal();
        using var reader = run.OpenReader(StorageTempSpace.PageSize);

        // Act / Assert
        foreach (int index in new[] { 0, 11, 4, 3, 0, 6 })
        {
            reader.SeekFixedRecord(index);
            reader.TryRead(buffer, out int size).ShouldBeTrue();
            size.ShouldBe(width);
            buffer.All(value => value == index).ShouldBeTrue();
            reader.Seek(starts[index]);
            reader.TryRead(buffer, out _).ShouldBeTrue();
            buffer.All(value => value == index).ShouldBeTrue();
        }
        reader.SeekFixedRecord(starts.Length);
        reader.TryRead(buffer, out _).ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() => reader.SeekFixedRecord(-1));
        Should.Throw<ArgumentOutOfRangeException>(() => reader.SeekFixedRecord(starts.Length + 1));
        reader.Seek(starts[1]);
        reader.TryRead(buffer, out _).ShouldBeTrue();
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A temp reader rejects ordinal access to variable-width records and keeps its position (#1789)")]
    public void Seek_VariableRecords_ShouldPreserveCursorOnInvalidOrdinalSeek()
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun();
        run.Append([1]);
        long second = run.Position;
        run.Append([2, 3]);
        run.Seal();
        using var reader = run.OpenReader(StorageTempSpace.PageSize, second);

        // Act / Assert
        Should.Throw<InvalidOperationException>(() => reader.SeekFixedRecord(0));
        var buffer = new byte[2];
        reader.TryRead(buffer, out int size).ShouldBeTrue();
        size.ShouldBe(2);
        buffer.ShouldBe(new byte[] { 2, 3 });
        reader.Seek(0);
        reader.TryRead(buffer, out size).ShouldBeTrue();
        size.ShouldBe(1);
        buffer[0].ShouldBe((byte)1);
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A seek within the reader's last page detects subsequent damage (#1789)")]
    public void Seek_CachedPage_ShouldRevalidateWhenReading()
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun();
        run.Append([1]);
        run.Append([2]);
        run.Seal();
        using var reader = run.OpenReader(StorageTempSpace.PageSize);
        var buffer = new byte[1];
        reader.TryRead(buffer, out _).ShouldBeTrue();
        RandomAccess.Write(RunFile(run).SafeFileHandle, new byte[] { 123 }, 64);

        // Act / Assert
        reader.SeekFixedRecord(0);
        Should.Throw<StorageTempException>(() => reader.TryRead(buffer, out _)).Code.ShouldBe("CK05004");
        Should.Throw<StorageTempException>(() => reader.Seek(0)).Code.ShouldBe("CK05004");
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - Temp seek refuses unsealed, disposed and out of range positions (#1789)")]
    public void OpenReader_InvalidState_ShouldRefuse()
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun(); run.Append([1]);
        // Act / Assert
        Should.Throw<InvalidOperationException>(() => run.OpenReader(8192, 0));
        run.Seal();
        Should.Throw<ArgumentOutOfRangeException>(() => run.OpenReader(8191, 0));
        Should.Throw<ArgumentOutOfRangeException>(() => run.OpenReader(8192, -1));
        Should.Throw<ArgumentOutOfRangeException>(() => run.OpenReader(8192, run.Position + 1));
        run.Dispose();
        Should.Throw<ObjectDisposedException>(() => run.OpenReader(8192, 0));
        Should.Throw<ObjectDisposedException>(() => _ = run.Position);
    }

    [Theory(DisplayName = "Cohesion Test [Storage] - A temp prefix keeps its original end, seek bounds and width across later appends (#1789)")]
    [InlineData(0)]
    [InlineData(8154)]
    [InlineData(8156)]
    [InlineData(20000)]
    public void OpenPrefixReader_InterleavedAppend_ShouldReadOnlyCapturedRecords(int width)
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun();
        using var empty = run.OpenPrefixReader(8192);
        var data = new byte[width];
        run.Append(data);
        long second = run.Position;
        Array.Fill(data, (byte)37);
        run.Append(data);
        long end = run.Position;
        using var prefix = run.OpenPrefixReader(8192);
        var buffer = new byte[width];

        // Act
        prefix.TryRead(buffer, out int length).ShouldBeTrue();
        length.ShouldBe(width);
        run.Append(new byte[width + 4096]);

        // Assert
        empty.TryRead([], out _).ShouldBeFalse();
        prefix.TryRead(buffer, out length).ShouldBeTrue();
        buffer.ShouldBe(data);
        prefix.TryRead(buffer, out _).ShouldBeFalse();
        prefix.SeekFixedRecord(1);
        prefix.TryRead(buffer, out _).ShouldBeTrue();
        buffer.ShouldBe(data);
        run.Seal();
        prefix.Seek(second);
        prefix.TryRead(buffer, out _).ShouldBeTrue();
        prefix.Seek(end);
        prefix.TryRead(buffer, out _).ShouldBeFalse();
        Should.Throw<ArgumentOutOfRangeException>(() => prefix.Seek(run.Position));
        Should.Throw<ArgumentOutOfRangeException>(() => prefix.SeekFixedRecord(3));
    }

    [Fact(DisplayName = "Cohesion Test [Storage] - A temp prefix detects damage after its writer flushes the captured tail (#1789)")]
    public void OpenPrefixReader_DamagedFlushedTail_ShouldPermanentlyFail()
    {
        // Arrange
        using var space = StorageTempSpace.CreateCore(_directory, 1048576, () => 0, () => long.MaxValue);
        using var statement = space.CreateStatement(1048576);
        using var run = statement.CreateRun();
        run.Append([1]);
        using var prefix = run.OpenPrefixReader(8192);
        run.Append(new byte[8192]);

        // Act
        RandomAccess.Write(RunFile(run).SafeFileHandle, new byte[] { 123 }, 64);

        // Assert
        Should.Throw<StorageTempException>(() => prefix.TryRead(new byte[1], out _)).Code.ShouldBe("CK05004");
        Should.Throw<StorageTempException>(() => prefix.Seek(0)).Code.ShouldBe("CK05004");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_file")]
    private static extern ref FileStream RunFile(StorageTempRun run);
    public void Dispose() { if (Directory.Exists(_directory)) { Directory.Delete(_directory, true); } }
}
