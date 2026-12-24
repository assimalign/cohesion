using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Internal;
using Assimalign.Cohesion.Database.Graph.Tests.TestObjects;
using Assimalign.Cohesion.Database.Transactions;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Graph.Tests;

public sealed class GraphCatalogFormatTests
{
    [Theory(DisplayName = "Cohesion Test [Graph] - Catalog format: uncheckpointed v3 images refuse before logical scrub")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task OpenDatabaseAsync_UncheckpointedVersionThree_ShouldRefuseBeforeLogicalScrubAsync(int kind)
    {
        // Arrange / Act
        var failure = await RefuseUncheckpointedCatalogAsync(kind);

        // Assert: the recovered read-only gate refuses before physical redo (#1744).
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
        failure.Message.ShouldContain("supports only format 12", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Catalog format: uncheckpointed v3 refusal names the database")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task OpenDatabaseAsync_UncheckpointedVersionThree_ShouldNameDatabaseAsync(int kind)
    {
        // Arrange / Act
        var failure = await RefuseUncheckpointedCatalogAsync(kind);

        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
        failure.Message.ShouldContain("LegacyGraph", Case.Sensitive);
        failure.Diagnostics[0].Message.ShouldBe(failure.Message);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Catalog format: every v4 record kind refuses from WAL without writes (#1806)")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public async Task OpenDatabaseAsync_UncheckpointedVersionFour_ShouldRefuseEveryKindAsync(int kind)
    {
        // Arrange / Act
        var failure = await RefuseUncheckpointedCatalogAsync(kind, 4);
        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
        failure.Message.ShouldContain("supports only format 12", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Catalog format: every v5 record kind refuses from WAL without writes (#1806)")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public async Task OpenDatabaseAsync_UncheckpointedVersionFive_ShouldRefuseEveryKindAsync(int kind)
    {
        // Arrange / Act
        var failure = await RefuseUncheckpointedCatalogAsync(kind, 5);
        // Assert
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
        failure.Message.ShouldContain("supports only format 12", Case.Sensitive);
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Refuse catalog format six in recovered records without writing")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public async Task OpenDatabaseAsync_UncheckpointedVersionSix_ShouldPreserveFiles(int kind)
    {
        var failure = await RefuseUncheckpointedCatalogAsync(kind, 6);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Refuse format seven for each catalog kind before replay")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public async Task OpenDatabaseAsync_UncheckpointedVersionSeven_ShouldPreserveFiles(int kind)
    {
        var failure = await RefuseUncheckpointedCatalogAsync(kind, 7);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Refuse format eight for every catalog kind before replay")]
    [InlineData(0)] [InlineData(1)] [InlineData(2)] [InlineData(3)]
    [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)]
    public async Task OpenDatabaseAsync_UncheckpointedVersionEight_ShouldPreserveFiles(int kind)
    {
        var failure = await RefuseUncheckpointedCatalogAsync(kind, 8);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CG06019");
    }

    private static async Task<DatabaseException> RefuseUncheckpointedCatalogAsync(int kind, byte version = 3)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string root = Path.Combine(Path.GetTempPath(), "cohesion-catalog-wal-" + Guid.NewGuid().ToString("N"));
        try
        {
            string directory = Path.Combine(root, "legacygraph");
            Directory.CreateDirectory(directory);
            using (var data = new MemoryStream())
            using (var journal = new MemoryStream())
            using (var backup = new MemoryStream())
            using (var storage = GraphStorage.Create(data, journal, backup, "LegacyGraph"))
            {
                // Review probe kinds: 0 label, 1 relationship type, 3 index, 4 named type constraint.
                Guid id = Guid.NewGuid();
                CatalogRecord record = kind switch
                {
                    0 => new(label: new(id, "N")),
                    1 => new(relationshipType: new(id, "T")),
                    2 => new(property: new(id, "p")),
                    3 => new(index: new(id, "index", "p")),
                    4 => new(constraint: new(id, "typed", "p", DatabaseType.Int64)),
                    5 => new(graphType: GraphTypeDeclaration.Create()),
                    6 => new(nodeType: GraphNodeTypeDeclaration.Create("N")),
                    _ => new(edgeType: GraphEdgeTypeDeclaration.Create("T", "N", "M")),
                };
                byte[] bytes = GraphCatalogCodec.Encode(record, new TransactionSequence(7));
                if (kind == 3 && version == 3) { bytes = bytes[..^1]; } // A v3 index has no v4 kind byte.
                bytes[17] = version;
                using (var bracket = storage.BeginTransaction())
                {
                    storage.InsertEntry(bracket, bytes);
                    bracket.Commit();
                }
                storage.FlushPendingCommits();
                data.ToArray().AsSpan().IndexOf(bytes).ShouldBe(-1);
                // WAL page deltas may split or compress a record; inspect its recovered bytes.
                using (var probe = GraphStorage.Open(new MemoryStream(data.ToArray(), writable: false),
                    new MemoryStream(journal.ToArray(), writable: false), new MemoryStream(backup.ToArray(), writable: false)))
                using (var records = probe.GetUnitIterator(0))
                {
                    records.MoveNext().ShouldBeTrue();
                    records.Current.Data.ToArray().ShouldBe(bytes);
                    records.MoveNext().ShouldBeFalse();
                }
                // Copy live streams before disposal/checkpoint: the only v3 record is in the WAL.
                File.WriteAllBytes(Path.Combine(directory, "graph.dat"), data.ToArray());
                File.WriteAllBytes(Path.Combine(directory, "graph.log"), journal.ToArray());
                File.WriteAllBytes(Path.Combine(directory, "graph.bak"), backup.ToArray());
                journal.Length.ShouldBeGreaterThan(0);
            }
            var before = Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes);
            await using var reopened = GraphDatabaseEngine.Create("format", new() { RootPath = root });
            var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                await reopened.OpenDatabaseAsync("LegacyGraph", timeout.Token));
            reopened.TryGetDatabase("LegacyGraph", out _).ShouldBeFalse();
            foreach (var (path, bytes) in before) { File.ReadAllBytes(path).ShouldBe(bytes, path); }
            return failure;
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }

    [Theory(DisplayName = "Cohesion Test [Graph] - Catalog format: earlier and future versions refuse before scrub and preserve every file")]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(255)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(10)]
    [InlineData(11)]
    public Task OpenDatabaseAsync_UnsupportedCatalogVersion_ShouldRefuseWithoutWritingAsync(byte version)
        => RefuseCleanImageAsync(version);

    [Theory(DisplayName = "Cohesion Test [Graph] - Opening a damaged vector index definition preserves every file")]
    [InlineData(5)] [InlineData(1)]
    public Task OpenDatabaseAsync_InvalidVectorDefinition_ShouldRefuseWithoutWritingAsync(int fromEnd)
        => RefuseCleanImageAsync(12, fromEnd);

    [Theory(DisplayName = "Cohesion Test [Graph] - Corrupt point element kind or extent refuses before writing")]
    [InlineData(33)] [InlineData(32)] [InlineData(24)] [InlineData(16)] [InlineData(8)]
    [InlineData(32, true)] [InlineData(24, true)] [InlineData(16, true)] [InlineData(8, true)]
    public Task OpenDatabaseAsync_InvalidPointDefinition_ShouldPreserveFiles(int offset, bool reversed = false)
        => RefuseCleanImageAsync(12, offset, reversed);

    private static async Task RefuseCleanImageAsync(byte version, int fieldOffset = 0, bool reversed = false)
    {
        string[] codes = fieldOffset == 0 ? ["CG06019"] : ["CK06003", "CG06018", "CG06006"];
        // Alter a cleanly closed catalog record through a real storage bracket.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string root = Path.Combine(Path.GetTempPath(), "cohesion-catalog-format-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var engine = GraphDatabaseEngine.Create("format", new() { RootPath = root }))
            {
                var database = await engine.CreateDatabaseAsync("graph", timeout.Token);
                await using var session = await database.CreateSessionAsync(timeout.Token);
                await session.ExecuteAsync(fieldOffset == 0 ? "INSERT (:N {p:1})" : fieldOffset >= 8 ? "CREATE POINT INDEX ix FOR (n:N) ON n.p" :
                    "CREATE VECTOR INDEX ix FOR (n:N) ON n.p OPTIONS {dimension:64}", cancellationToken: timeout.Token);
            }
            string directory = Path.Combine(root, "graph");
            using (var storage = GraphStorage.Open(File.Open(Path.Combine(directory, "graph.dat"), FileMode.Open, FileAccess.ReadWrite),
                File.Open(Path.Combine(directory, "graph.log"), FileMode.Open, FileAccess.ReadWrite),
                File.Open(Path.Combine(directory, "graph.bak"), FileMode.Open, FileAccess.ReadWrite), checkpointOnOpen: false))
            {
                using var records = storage.GetUnitIterator(0);
                do { records.MoveNext().ShouldBeTrue(); }
                while (fieldOffset != 0 && records.Current.Data.Span[16] != 4);
                var record = records.Current;
                byte[] bytes = record.Data.ToArray();
                bytes[17].ShouldBe((byte)12);
                bytes[17] = version;
                if (fieldOffset == 33) { bytes[^33] = 255; }
                else if (fieldOffset >= 8)
                {
                    double value = reversed ? (fieldOffset >= 24 ? 1_000_001 : -1_000_000) : double.NaN;
                    System.Buffers.Binary.BinaryPrimitives.WriteDoubleLittleEndian(bytes.AsSpan(bytes.Length - fieldOffset), value);
                }
                else if (fieldOffset != 0) { bytes[^fieldOffset] = 0; }
                using var bracket = storage.BeginTransaction();
                storage.UpdateEntry(bracket, record.PageId, record.SlotIndex, bytes);
                bracket.Commit();
            }
            var before = Directory.GetFiles(directory).ToDictionary(path => path, File.ReadAllBytes);

            // Act
            await using var reopened = GraphDatabaseEngine.Create("format", new() { RootPath = root });
            var failure = await Should.ThrowAsync<DatabaseException>(async () => await reopened.OpenDatabaseAsync("graph", timeout.Token));

            // Assert
            failure.Diagnostics.Select(d => d.Code).ShouldBe(codes);
            reopened.FailedOpens.ShouldHaveSingleItem().FailureCode.ShouldBe(codes[0]);
            reopened.FailedOpens[0].ExceptionType.ShouldBe(failure.GetType().Name);
            if (fieldOffset == 0) { failure.Message.ShouldContain("supports only format 12", Case.Sensitive); }
            reopened.TryGetDatabase("graph", out _).ShouldBeFalse();
            await reopened.DisposeAsync();
            Directory.GetFiles(directory).Order().ShouldBe(before.Keys.Order());
            foreach (var (file, bytes) in before) { File.ReadAllBytes(file).ShouldBe(bytes); }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }
}
