using System;
using System.IO;

using Assimalign.Cohesion.Database.Storage.Internal;

namespace Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

internal sealed class RecoveryCheckpointStream : MemoryStream
{
    internal bool FailCheckpoint { get; set; }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (FailCheckpoint)
        {
            // A provider can change bytes before throwing, without changing the file length.
            GetBuffer()[StorageJournalPieces.HeaderSize + 37] ^= 0xFF;
            throw new IOException("Injected checkpoint failure after corrupting the prefix.");
        }
        base.Write(buffer);
    }
}
