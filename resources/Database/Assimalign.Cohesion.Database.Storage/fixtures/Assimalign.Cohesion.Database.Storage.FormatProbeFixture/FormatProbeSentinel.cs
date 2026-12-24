using System.Globalization;
using System.IO;

using Assimalign.Cohesion.Database.Storage.Units;

namespace Assimalign.Cohesion.Database.Storage.FormatProbeFixture;

/// <summary>
/// Checkpoints the page whose next touch must journal an uncommitted full image.
/// The model tests and the crash child prepare this same page before any format changes.
/// </summary>
internal static class FormatProbeSentinel
{
    internal static void Prepare(Storage storage, string path)
    {
        using var transaction = storage.BeginTransaction();
        using (var page = storage.AllocatePageForWrite(transaction, PageType.Data, ulong.MaxValue))
        {
            new SlottedPage(page.Page).Initialize();
            page.Page.AsSpan()[512] = 0x43;
            page.MarkDirty();
            File.WriteAllText(path, ((long)page.Id).ToString(CultureInfo.InvariantCulture));
        }
        transaction.Commit();
        storage.Checkpoint();
    }
}
