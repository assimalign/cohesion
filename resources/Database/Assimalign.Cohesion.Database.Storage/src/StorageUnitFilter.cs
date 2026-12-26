using System;

namespace Assimalign.Cohesion.Database.Storage;

/// <summary>
/// Decides from a stored record's first bytes whether a scan returns the record
/// (<see cref="Storage.GetUnitIterator(ulong, int, StorageUnitFilter)"/>).
/// </summary>
/// <remarks>
/// The bytes are a confirmed copy: no write or rollback overlapped the read. A record the filter
/// refuses is passed over for good. One it admits can be offered again when a write overlaps the
/// copy of the whole record, so an admission must have no effect of its own.
/// </remarks>
/// <param name="prefix">
/// The record's first bytes, up to the length the scan was opened with, or the whole record when
/// it is shorter. The span is valid only during the call.
/// </param>
/// <returns><c>true</c> to return the record; <c>false</c> to pass over it without copying it.</returns>
public delegate bool StorageUnitFilter(ReadOnlySpan<byte> prefix);
