using System;
using System.Collections.Generic;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;
using Assimalign.Cohesion.Database.Transactions;

namespace Assimalign.Cohesion.Database.Sql.Internal;

/// <summary>
/// Writes to a table's storage that need the row's encoded form.
/// </summary>
internal static class SqlStorageExtensions
{
    extension(SqlStorage storage)
    {
        /// <summary>
        /// Stores one encoded row version. The values the codec moved out of the row are written first,
        /// the row last: undo runs backwards, so a row is gone before the values it points to.
        /// </summary>
        /// <param name="transaction">The statement's storage bracket.</param>
        /// <param name="tableObjectId">The table the row belongs to.</param>
        /// <param name="image">The encoded version (<see cref="SqlRowCodec.Encode"/>).</param>
        /// <param name="versions">
        /// The ledger that undoes the write, or null for a builder whose owner is not published yet and
        /// is freed whole when the build is abandoned.
        /// </param>
        /// <param name="writer">The writer stamped on the row and its large values.</param>
        /// <returns>The stored row's name.</returns>
        internal SqlRowId InsertVersion(StorageTransaction transaction, ulong tableObjectId, byte[] image,
            RecordSpaceVersionStore? versions, out TransactionSequence writer)
        {
            writer = RecordVersionStamp.ReadStamps(image).Writer;
            ReadOnlySpan<byte> record = image;
            if (image.Length > SlottedPage.MaxRecordSize)
            {
                record = image.AsSpan(0, storage.StoreLargeValues(transaction, tableObjectId, image, writer, versions));
            }
            var location = storage.InsertRow(transaction, tableObjectId, record);
            versions?.RecordCreated(writer, location.PageId, location.SlotIndex);
            return SqlRowId.Stored(location.PageId, location.SlotIndex);
        }

        internal int StoreLargeValues(StorageTransaction transaction, ulong tableObjectId, byte[] image,
            TransactionSequence writer, RecordSpaceVersionStore? versions)
        {
            var staged = new SqlStagedRow(image);
            for (int index = 0; index < staged.Count; index++)
            {
                staged.SetLocation(index, storage.InsertLargeValue(transaction, tableObjectId, staged.GetValue(index),
                    staged.GetChecksum(index), writer, versions));
            }
            return staged.Record.Length;
        }

        /// <summary>
        /// Stamps the deleter on the values of a row version that is deleted or replaced. A value the
        /// new version still points to stays: the versions of a row share it until one of them replaces it.
        /// </summary>
        /// <param name="transaction">The statement's storage bracket.</param>
        /// <param name="tableObjectId">The table the row belongs to.</param>
        /// <param name="record">The stored version that ends.</param>
        /// <param name="replacement">The encoded version that takes its place, or null for a delete.</param>
        /// <param name="deleter">The deleting transaction.</param>
        /// <param name="versions">The ledger that undoes the stamps.</param>
        internal void TombstoneLargeValues(StorageTransaction transaction, ulong tableObjectId, ReadOnlySpan<byte> record, byte[]? replacement,
            TransactionSequence deleter, RecordSpaceVersionStore versions)
        {
            // Constant time for a table whose rows all fit.
            if (storage.GetOwnerPageCount(SqlStorage.LargeValueOwner(tableObjectId)) == 0 || SqlRowCodec.ReadPointers(record) is not { } pointers) { return; }
            storage.TombstoneLargeValues(transaction, tableObjectId, pointers,
                replacement is null ? null : SqlRowCodec.ReadPointers(SqlStagedRow.GetRecord(replacement)), deleter, versions);
        }

        /// <summary>
        /// Stamps the deleter on the values that one row version points to and the next one does not.
        /// </summary>
        /// <param name="transaction">The statement's storage bracket.</param>
        /// <param name="tableObjectId">The table the row belongs to.</param>
        /// <param name="pointers">The pointers of the version that ends.</param>
        /// <param name="kept">The pointers of the version that takes its place, or null without one.</param>
        /// <param name="deleter">The deleting transaction.</param>
        /// <param name="versions">The ledger that undoes the stamps.</param>
        internal void TombstoneLargeValues(StorageTransaction transaction, ulong tableObjectId, List<SqlLargeValuePointer> pointers,
            List<SqlLargeValuePointer>? kept, TransactionSequence deleter, RecordSpaceVersionStore versions)
        {
            foreach (var pointer in pointers)
            {
                if (kept?.Exists(candidate => candidate.Location == pointer.Location) == true) { continue; }
                storage.TombstoneLargeValue(transaction, tableObjectId, pointer.Location, pointer.Length, pointer.Checksum, deleter, versions);
            }
        }
    }
}
