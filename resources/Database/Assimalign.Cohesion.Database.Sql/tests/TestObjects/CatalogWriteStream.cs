using System;
using System.IO;

namespace Assimalign.Cohesion.Database.Sql.Tests.TestObjects;

/// <summary>
/// Stops the catalog's journal drain, flush or checkpoint page write at the backing handle.
/// </summary>
internal sealed class CatalogWriteStream : MemoryStream
{
    internal Action? BeforeWrite { get; set; }
    internal Action? BeforeFlush { get; set; }

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer)
    {
        BeforeWrite?.Invoke();
        base.Write(buffer);
    }

    /// <inheritdoc />
    public override void Flush()
    {
        BeforeFlush?.Invoke();
        base.Flush();
    }
}
