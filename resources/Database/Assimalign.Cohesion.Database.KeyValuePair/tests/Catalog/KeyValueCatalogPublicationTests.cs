using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.KeyValuePair.Internal;
using Assimalign.Cohesion.Database.KeyValuePair.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.KeyValuePair.Catalog.Tests;

public sealed class KeyValueCatalogPublicationTests
{
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Grouped publication releases the gate and keeps the snapshot stable until confirmation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveIndexRegistrationsAsync_GroupedCommitPending_ShouldPublishOnlyAfterConfirmationAsync(bool failNotification)
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var pending = new ManualResetEventSlim();
            using var release = new ManualResetEventSlim();
            using var data = StorageStream.FromFile(Path.Combine(directory.FullName, "keyvalue.dat"));
            using var journal = StorageStream.FromFile(Path.Combine(directory.FullName, "keyvalue.log"));
            using var backup = StorageStream.FromFile(Path.Combine(directory.FullName, "keyvalue.bak"));
            using var storage = KeyValueStorage.Create(data, journal, backup, "kv", StorageCommitDurability.Grouped);
            storage.GroupCommitWindow = TimeSpan.Zero;
            var catalog = KeyValueCatalog.Open(storage);
            var key = new IndexDefinition("key", IndexKind.BTree, IsUnique: true);
            await catalog.SaveIndexRegistrationsAsync([new(2, key, 7)], guard.Token);
            storage.Checkpoint();
            storage.OnCommitPending = () =>
            {
                pending.Set();
                release.Wait(guard.Token);
                if (failNotification) { throw new IOException(); }
            };

            // Act: hold the notification after append. Let the flush finish before the writer returns.
            var writer = Task.Factory.StartNew<Exception?>(() => Record.Exception(() =>
                catalog.SaveIndexRegistrationsAsync([new(2, key, 11)], guard.Token).GetAwaiter().GetResult()),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            try
            {
                pending.Wait(guard.Token);
                var snapshot = await Task.Run(catalog.CaptureSnapshot, guard.Token).WaitAsync(guard.Token);
                snapshot.IndexRegistrations.ShouldHaveSingleItem().RootPageId.ShouldBe(7);
                using (TransactionCheckpointInterlock.ForStorage(storage).Enter("test", cancellationToken: guard.Token)) { }
                RecoveredRoot().ShouldBe(7);
                storage.FlushPendingCommits().ShouldBeTrue();
                RecoveredRoot().ShouldBe(11);
                writer.IsCompleted.ShouldBeFalse();
                catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId.ShouldBe(7);
            }
            finally
            {
                release.Set();
                await writer.WaitAsync(guard.Token);
                storage.OnCommitPending = null;
            }

            // Assert
            var failure = await writer;
            if (failNotification)
            {
                var unconfirmed = failure.ShouldBeOfType<DatabaseTransactionCommitUnconfirmedException>();
                unconfirmed.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CV06102");
                unconfirmed.InnerException.ShouldBeOfType<StorageOfflineException>().ShouldBeSameAs(storage.OfflineError);
            }
            else { failure.ShouldBeNull(); }
            storage.IsOffline.ShouldBe(failNotification);
            catalog.GetIndexRegistrations().ShouldHaveSingleItem().RootPageId.ShouldBe(failNotification ? 7 : 11);

            long RecoveredRoot()
            {
                using var recovered = KeyValueStorage.Open(Copy(data), Copy(journal), Copy(backup), checkpointOnOpen: false);
                return KeyValueCatalog.Open(recovered).GetIndexRegistrations().ShouldHaveSingleItem().RootPageId;
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static MemoryStream Copy(StorageStream source)
    {
        var bytes = new byte[checked((int)source.Length)];
        for (int offset = 0; offset < bytes.Length;)
        {
            int count = source.Read(bytes.AsSpan(offset), offset);
            count.ShouldBeGreaterThan(0);
            offset += count;
        }

        var result = new MemoryStream();
        result.Write(bytes);
        result.Position = 0;
        return result;
    }
}
