using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage;
using Assimalign.Cohesion.Database.Storage.Units;

// Deviates from RootNamespace because every engine runs this contract with its own rows.
namespace Assimalign.Cohesion.Database.Tests;

// A data page that is damaged on disk while the database is closed. A row holds its number in
// text, so the rows of a page can be read from the file without the engine.
public sealed partial class DatabaseContractTests
{
    private const int damageRows = 60;

    [Fact(DisplayName = "Cohesion Test [Database] - Damage: after a clean close a damaged data page fails the reads of its rows and no other read or write")]
    public async Task OpenDatabaseAsync_DamagedPageAfterCleanClose_ShouldFailOnlyTheReadsOfItsRows()
    {
        // Arrange
        using var root = new SpillRoot(undoFolder);
        await CreateDamageRowsAsync(root);
        var (page, lost) = DamageRowPage(root);

        // Act
        await using var engine = await CreateSpillBuilder(root).BuildAsync();
        var database = await engine.OpenDatabaseAsync("damaged");
        var failed = new List<int>();
        foreach (int number in Enumerable.Range(0, damageRows))
        {
            try { (await ReadDamageRowAsync(database, number)).ShouldBe(DamageText(number)); }
            catch (DatabaseCorruptionException failure)
            {
                failure.Code.ShouldBe("CK06003");
                failure.PageId.ShouldBe(page);
                failure.Database.ShouldBe((DatabaseName)"damaged");
                failed.Add(number);
            }
        }

        // Assert
        failed.ShouldBe(lost);
        await using var session = await database.CreateSessionAsync();
        await WriteDamageRowsAsync(session, damageRows, 1);
        await WriteDamageRowsAsync(session, damageRows + 1, damageRows - 1);
        foreach (int number in Enumerable.Range(damageRows, damageRows)) { (await ReadDamageRowAsync(database, number)).ShouldBe(DamageText(number)); }
        database.IsOffline.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Damage: the purge worker reports a damaged data page once and goes on behind it")]
    public async Task VersionPurgeWorker_DamagedPage_ShouldReportItOnceAndSearchTheOthers()
    {
        // Arrange
        using var root = new SpillRoot(undoFolder);
        await CreateDamageRowsAsync(root);
        var (page, lost) = DamageRowPage(root);
        var clock = new ManualTimeProvider();
        var builder = CreateSpillBuilder(root);
        builder.Options.TimeProvider = clock;
        await using var engine = await builder.BuildAsync();
        var database = await engine.OpenDatabaseAsync("damaged");
        var worker = PurgeWorker(engine, database);
        bool pending = database.Coordinator.HasVersionSearchWork;
        clock.Advance(worker.Interval);

        // Act
        CheckpointPace.RunSettled(worker, default);
        var fault = worker.Fault;
        for (int visit = 0; visit < 3; visit++)
        {
            clock.Advance(worker.Interval);
            CheckpointPace.RunSettled(worker, default);
        }

        // Assert
        pending.ShouldBeTrue();
        StorageCorruptionException.Find(fault.ShouldNotBeNull()).ShouldNotBeNull().PageId.ShouldBe(page);
        worker.FailureCount.ShouldBe(1);
        worker.Fault.ShouldBeNull();
        database.Coordinator.HasVersionSearchWork.ShouldBeFalse();
        database.IsOffline.ShouldBeFalse();
        int intact = Enumerable.Range(0, damageRows).Except(lost).First();
        (await ReadDamageRowAsync(database, intact)).ShouldBe(DamageText(intact));
    }

    [Fact(DisplayName = "Cohesion Test [Database] - Damage: a crash inside a transaction refuses the open over a damaged data page")]
    public async Task OpenDatabaseAsync_DamagedPageAfterCrash_ShouldRefuse()
    {
        // Arrange: the rows are in the data file, and one more transaction is open at the crash.
        using var root = new SpillRoot(undoFolder);
        await CreateDamageRowsAsync(root);
        SpillRoot crash;
        await using (var engine = await CreateSpillBuilder(root).BuildAsync())
        {
            var database = await engine.OpenDatabaseAsync("damaged");
            await using var session = await database.CreateSessionAsync();
            await using var transaction = await session.BeginTransactionAsync();
            await WriteDamageRowsAsync(session, damageRows, 1);
            WriteAheadLog(database.DataStorage).Flush();
            crash = root.CopyAsCrash();
        }
        using var copy = crash;
        using var intact = copy.CopyAsCrash();
        var (page, _) = DamageRowPage(copy);

        // Act
        await using var refusing = await CreateSpillBuilder(copy).BuildAsync();
        var failure = await Should.ThrowAsync<DatabaseException>(async () => await refusing.OpenDatabaseAsync("damaged"));

        // Assert
        StorageCorruptionException.Find(failure).ShouldNotBeNull().PageId.ShouldBe(page);
        refusing.TryGetDatabase("damaged", out _).ShouldBeFalse();
        await using var recovering = await CreateSpillBuilder(intact).BuildAsync();
        var recovered = await recovering.OpenDatabaseAsync("damaged");
        recovered.Coordinator.HasVersionSearchWork.ShouldBeFalse();
        (await ReadDamageRowAsync(recovered, 0)).ShouldBe(DamageText(0));
    }

    private static async Task CreateDamageRowsAsync(SpillRoot root)
    {
        await using var engine = await CreateSpillBuilder(root).BuildAsync();
        var database = await engine.CreateDatabaseAsync("damaged");
        await using var session = await database.CreateSessionAsync();
        await PrepareDamageAsync(session);
        await WriteDamageRowsAsync(session, 0, damageRows);
    }

    private static string DamageText(int number) => $"row {number:D4} {new string('d', 400)}";

    // Flips one byte of a data page that holds rows, and returns the page and its rows. It is not the
    // first such page, because Graph reads one node for the name of its label when it opens.
    private static (PageId Page, int[] Rows) DamageRowPage(SpillRoot root)
    {
        string path = Path.Combine(root.DirectoryPath, "damaged", DataSet + ".dat");
        byte[] bytes = File.ReadAllBytes(path);
        var found = new List<(int Page, int[] Rows)>();
        for (int page = 1; page < bytes.Length / Page.Size; page++)
        {
            byte[] content = bytes[(page * Page.Size)..((page + 1) * Page.Size)];
            // The page type follows the page number, the LSN and the checksum.
            if (content[21] != (byte)PageType.Data) { continue; }
            int[] rows = [.. Enumerable.Range(0, damageRows).Where(number => content.AsSpan().IndexOf(Encoding.UTF8.GetBytes(DamageText(number))) >= 0)];
            if (rows.Length != 0) { found.Add((page, rows)); }
        }
        found.Count.ShouldBeGreaterThan(2);
        var damaged = found[found.Count / 2];
        bytes[damaged.Page * Page.Size + Page.Size / 2] ^= 0xFF;
        File.WriteAllBytes(path, bytes);
        return ((PageId)(long)damaged.Page, damaged.Rows);
    }
}
