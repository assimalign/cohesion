using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Internal;
using Assimalign.Cohesion.Database.Storage.Units;

// Deviates from RootNamespace because each model supplies its own storage strategy.
namespace Assimalign.Cohesion.Database.Tests;

public sealed partial class DatabaseContractTests
{
    /// <summary>
    /// A closed file set can open from the readable slot only when its checkpoint is still in the journal.
    /// </summary>
    /// <param name="laterCheckpoint">Write user data and checkpoint it before closing.</param>
    /// <param name="block">The unreadable half, or null to block the newest and damage the other slot.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database] - Open reports an unreadable header block unless the journal covers the other slot")]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [InlineData(false, null)]
    public async Task OpenDatabaseAsync_UnreadableHeader_ShouldRequireCoveredSlotAsync(bool laterCheckpoint, int? block)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var seed = CreateBuilder();
            seed.Options.RootPath = root;
            StorageId original;
            await using (var engine = await seed.BuildAsync(CancellationToken.None))
            {
                var database = await engine.CreateDatabaseAsync("Sales", CancellationToken.None);
                original = database.DataStorage.Id;
                if (laterCheckpoint)
                {
                    await WriteDataAsync(database);
                    database.DataStorage.Checkpoint();
                }
            }

            string directory = Path.Combine(root, "sales");
            string path = Path.Combine(directory, DataSet + ".dat");
            var data = File.ReadAllBytes(path);
            StorageHeaderSlotFormat.TryReadSlot(data, 0, out var first).ShouldBeTrue();
            StorageHeaderSlotFormat.TryReadSlot(data, 1, out var second).ShouldBeTrue();
            int unreadable = block ?? (first.Generation > second.Generation ? 0 : 1);
            if (block is null)
            {
                data[StorageHeaderSlotFormat.SlotOffset(1 - unreadable)] ^= 1;
                File.WriteAllBytes(path, data);
            }
            // Close leaves only its checkpoint. Both slots can have its floor on an empty database.
            bool covered = block.HasValue && (unreadable == 0 ? second.LsnFloor : first.LsnFloor) == Math.Max(first.LsnFloor, second.LsnFloor);
            var before = Snapshot(directory);
            var strategy = new HeaderReadStrategy(directory, unreadable);
            var builder = CreateBuilder();
            builder.Options.StorageStrategy = strategy;
            await using var reader = await builder.BuildAsync(CancellationToken.None);

            // Act
            var error = await Record.ExceptionAsync(async () => await reader.OpenDatabaseAsync("Sales", CancellationToken.None));

            // Assert
            strategy.FailedReads.ShouldBeGreaterThan(0);
            reader.TryGetDatabase("Sales", out _).ShouldBe(covered);
            if (covered)
            {
                error.ShouldBeNull();
            }
            else
            {
                AssertStorageFailure(error.ShouldBeOfType<DatabaseException>(), create: false).ShouldBeSameAs(strategy.Failure);
                AssertSnapshot(directory, before);
            }
            strategy.Enabled = false;
            var opened = await reader.OpenDatabaseAsync("Sales", CancellationToken.None);
            opened.DataStorage.Id.ShouldBe(original);
            if (laterCheckpoint) { (await ReadDataAsync(opened)).ShouldBe(7); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private sealed partial class HeaderReadStrategy
    {
        private readonly string _path;
        private readonly int _start;

        internal HeaderReadStrategy(string directory, int block)
        {
            _path = Path.Combine(directory, DataSet);
            _start = block * (Page.Size / 2);
        }

        internal IOException Failure { get; } = new("Header read failed.");
        internal int FailedReads { get; private set; }
        internal bool Enabled { get; set; } = true;
        internal Action<Storage.Storage>? OnWritableOpen { get; set; }

        private T OpenFiles<T>(bool readOnly, Func<StorageStream, StorageStream, StorageStream, T> open)
            where T : Storage.Storage
        {
            var access = readOnly ? FileAccess.Read : FileAccess.ReadWrite;
            var data = new StorageStream(new HeaderStream(_path + ".dat", access, this));
            StorageStream? journal = null, backup = null;
            try
            {
                journal = new StorageStream(new FileStream(_path + ".log", FileMode.Open, access, FileShare.Read));
                backup = new StorageStream(new FileStream(_path + ".bak", FileMode.Open, access, FileShare.Read));
                var storage = open(data, journal, backup);
                if (!readOnly) { OnWritableOpen?.Invoke(storage); }
                return storage;
            }
            catch
            {
                data.Dispose();
                journal?.Dispose();
                backup?.Dispose();
                throw;
            }
        }

        private sealed class HeaderStream : FileStream
        {
            private readonly HeaderReadStrategy _strategy;

            internal HeaderStream(string path, FileAccess access, HeaderReadStrategy strategy)
                : base(path, FileMode.Open, access, FileShare.Read, bufferSize: 1)
            {
                _strategy = strategy;
            }

            public override int Read(Span<byte> buffer)
            {
                if (_strategy.Enabled && Position < _strategy._start + Page.Size / 2 && Position + buffer.Length > _strategy._start)
                {
                    ++_strategy.FailedReads;
                    throw _strategy.Failure;
                }
                return base.Read(buffer);
            }
        }
    }
}
