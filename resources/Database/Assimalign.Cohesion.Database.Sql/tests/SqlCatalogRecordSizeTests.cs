using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Sql.Catalog;
using Assimalign.Cohesion.Database.Sql.Catalog.Tests;
using Assimalign.Cohesion.Database.Sql.Internal;
using Assimalign.Cohesion.Database.Sql.Storage;
using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Sql.Tests;

/// <summary>
/// Exercises catalog record admission using the actual encoders and the lengths of the stored tuples.
/// </summary>
public sealed class SqlCatalogRecordSizeTests
{
    private const int limit = SqlTestCatalog.PayloadLimit;
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// Records the accepted and refused lengths for each tuple.
    /// </summary>
    /// <param name="output">The test output.</param>
    public SqlCatalogRecordSizeTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// Measures a full record through its publisher and checks the first refused byte.
    /// </summary>
    /// <param name="kind">The catalog record kind.</param>
    /// <param name="refusal">The diagnostic code for the oversized tuple.</param>
    /// <returns>The asynchronous test operation.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Publish: each variable definition fits a full slot and refuses one extra byte")]
    [InlineData(1, "CS05042")]
    [InlineData(3, "CS05042")]
    [InlineData(5, "CS05042")]
    [InlineData(6, "CS03033")]
    [InlineData(9, "CS03072")]
    [InlineData(10, "CS05042")]
    [InlineData(11, "CS05042")]
    [InlineData(15, "CS05042")]
    public async Task Publish_VariableRecord_ShouldEnforceSlotLimitAsync(int kind, string refusal)
    {
        // Arrange. Grow a single ASCII field by the unused bytes in a measured tuple.
        using var sample = CreateStorage();
        await PublishAsync(sample, kind, "x", CancellationToken.None);
        int padding = limit - Record(sample, kind).Data.Length + 1;
        using var exact = CreateStorage();
        using var over = CreateStorage();

        // Act
        await PublishAsync(exact, kind, new string('x', padding), CancellationToken.None);
        var record = Record(exact, kind);
        SqlTestCatalog.Open(exact);
        Task PublishOverAsync() => PublishAsync(over, kind, new string('x', padding + 1), CancellationToken.None);

        // Assert
        limit.ShouldBe(8_076);
        record.Data.Length.ShouldBe(limit);
        record.Bytes.Length.ShouldBe(limit + SqlTestCatalog.PrefixLength);
        var failure = await Should.ThrowAsync<SqlCatalogException>(PublishOverAsync);
        failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(refusal);
        string format = kind is 6 or 9 ? "N0" : "D";
        failure.Message.ShouldContain(limit.ToString(format, CultureInfo.CurrentCulture), Case.Sensitive);
        if (kind is 1 or 3 or 5)
        {
            failure.Message.ShouldContain((limit + 1).ToString(CultureInfo.CurrentCulture), Case.Sensitive);
        }
        SqlTestCatalog.Open(over);
        Records(over, kind).ShouldBeEmpty();
        _output.WriteLine($"kind={kind} accepted={record.Data.Length} rejected={limit + 1} reason={refusal}");
    }

    /// <summary>
    /// Checks the longest names a one-column table can supply to a retirement or tree reservation.
    /// </summary>
    /// <param name="reserveTree">Reserve an index tree instead of dropping the table.</param>
    /// <returns>The asynchronous test operation.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Reclamation intents use the stored names of a full-slot table")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reclaim_FullTableWithLongerCaseVariant_ShouldKeepStoredNamesAsync(bool reserveTree)
    {
        // Arrange. Measure the table fields after the names, then expand the caller's spelling
        // by one more byte than those fields occupy. Each A with stroke gains one UTF-8 byte.
        using var sample = CreateStorage();
        await PublishAsync(sample, 1, "x", CancellationToken.None);
        int minimum = Record(sample, 1).Data.Length;
        int suffix = minimum - SqlReclamationRecord.Encode(1, "dbo", "x").Length;
        string compact = new string('\u023A', suffix + 1);
        string padding = new string('x', limit - minimum + 1 - Encoding.UTF8.GetByteCount(compact));
        string stored = compact + padding;
        string caller = new string('\u2C65', compact.Length) + padding;
        using var storage = CreateStorage();
        await PublishAsync(storage, 1, stored, CancellationToken.None);
        var catalog = SqlTestCatalog.Open(storage);
        ulong tableId = catalog.Tables.ShouldHaveSingleItem().ObjectId;
        int tableSize = Record(storage, 1).Data.Length;
        tableSize.ShouldBe(limit);
        SqlReclamationRecord.Encode(tableId, "DBO", caller).Length.ShouldBe(limit + 1);

        // Act
        ulong owner = tableId;
        if (reserveTree)
        {
            owner = await catalog.ReserveIndexTreeOwnerAsync(tableId, CancellationToken.None);
            owner.ShouldNotBe(tableId);
        }
        else
        {
            await catalog.DropTableAsync("DBO", caller, CancellationToken.None);
        }

        // Assert
        var intent = Record(storage, SqlReclamationRecord.Kind);
        intent.Owner.ShouldBe(0UL);
        intent.Data.Length.ShouldBe(tableSize - suffix);
        var reader = new DatabaseKeyReader(intent.Data.Span);
        reader.ReadInt32().ShouldBe(SqlReclamationRecord.Kind);
        SqlReclamationRecord.Decode(ref reader).ShouldBe((owner, "dbo", stored));
        _output.WriteLine($"kind=14 tree={reserveTree} table={tableSize} suffix={suffix} accepted={intent.Data.Length}");
        var reopened = SqlTestCatalog.Open(storage);
        reopened.Tables.Count.ShouldBe(reserveTree ? 1 : 0);
        reopened.GetPendingTableReclamations().ShouldHaveSingleItem().ShouldBe(owner);
        await reopened.CompleteTableReclamationAsync(owner, CancellationToken.None);
        SqlTestCatalog.IntentCount(storage, owner).ShouldBe(0);
        SqlTestCatalog.Open(storage).GetPendingTableReclamations().ShouldBeEmpty();
    }

    /// <summary>
    /// Verifies the exact width of each fixed tuple and the loader's trailing-byte check.
    /// </summary>
    /// <param name="kind">The catalog record kind.</param>
    /// <param name="width">The encoded tuple width.</param>
    /// <param name="code">The diagnostic code for the malformed tuple.</param>
    /// <returns>The asynchronous test operation.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.Sql] - Open: fixed catalog tuples reject one trailing byte")]
    [InlineData(2, 23, "CS06059")]
    [InlineData(4, 25, "CS06061")]
    [InlineData(7, 7, "CS06059")]
    [InlineData(8, 10, "CS06059")]
    [InlineData(13, 82, "CS06059")]
    public async Task Open_FixedRecord_ShouldRejectTrailingByteAsync(int kind, int width, string code)
    {
        // Arrange. No input can widen these tuples, so append the extra byte at the slot.
        using var storage = CreateStorage();
        var catalog = SqlTestCatalog.Open(storage, Collation.CaseInsensitive);
        await catalog.SetRecordSpaceFormatVersionAsync(SqlRowCodec.RecordSpaceFormatVersion, CancellationToken.None);
        await catalog.CreateSchemaAsync(new SqlCatalogNamespace("dbo"), CancellationToken.None);
        var sequence = await catalog.CreateSequenceAsync("dbo", "s", new(), CancellationToken.None);
        catalog.AllocateSequence(sequence, CancellationToken.None);
        var state = new SqlCatalogScriptState(new string('a', 64), catalog.DdlGeneration);
        await catalog.SaveScriptStateAsync(state, CancellationToken.None);
        if (kind == 13)
        {
            var failure = await Should.ThrowAsync<SqlCatalogException>(() =>
                catalog.SaveScriptStateAsync(state with { ContentHash = state.ContentHash + "b" }, CancellationToken.None).AsTask());
            failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS03201");
        }
        SqlTestCatalog.Open(storage).ScriptState.ShouldBe(state);
        var record = Record(storage, kind);
        record.Data.Length.ShouldBe(width);
        byte[] malformed = [.. record.Data.Span, 0];
        SqlTestCatalog.Update(storage, record.PageId, record.SlotIndex, malformed);

        // Act
        var error = Should.Throw<SqlCatalogException>(() => SqlTestCatalog.Open(storage));

        // Assert
        error.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(code);
        _output.WriteLine($"kind={kind} accepted={record.Data.Length} rejected={malformed.Length} reason={code}");
    }

    private static SqlStorage CreateStorage()
        => SqlTestCatalog.CreateStorage("catalog-size");

    private static SqlTestCatalog.Record Record(SqlStorage storage, int kind)
        => Records(storage, kind).ShouldHaveSingleItem();

    private static List<SqlTestCatalog.Record> Records(SqlStorage storage, int kind)
    {
        var result = new List<SqlTestCatalog.Record>();
        using var iterator = SqlTestCatalog.Scan(storage);
        while (iterator.MoveNext())
        {
            var unit = iterator.Current;
            if (unit.Kind == kind) { result.Add(unit); }
        }
        return result;
    }

    private static async Task PublishAsync(SqlStorage storage, int kind, string field, CancellationToken cancellationToken)
    {
        var catalog = SqlTestCatalog.Open(storage);
        if (kind != SqlCatalogCreation.NamespaceRecordKind)
        {
            await catalog.CreateSchemaAsync(new SqlCatalogNamespace("dbo"), cancellationToken);
        }

        // A with stroke uses two UTF-8 bytes in upper case and three in lower case.
        // Equivalent names let the registration fill a slot while the description still fits.
        string compact = new string('\u023A', 128) + field;
        string expanded = new string('\u2C65', 128) + field;
        SqlCatalogColumn column = new("k", new DatabaseTypeInfo(DatabaseType.Int32));
        switch (kind)
        {
            case 1:
                await catalog.CreateTableAsync("dbo", field, [column], cancellationToken: cancellationToken);
                break;
            case 3:
            case 5:
                var table = await catalog.CreateTableAsync("dbo", "t", [column], cancellationToken: cancellationToken);
                var index = new SqlCatalogIndex(table.ObjectId, kind == 3 ? compact : field, ["k"], false);
                var tree = await PreparedCatalogIndexes.CreateAsync(catalog, storage, table.ObjectId,
                    new IndexDefinition(kind == 3 ? expanded : field));
                await catalog.CreateIndexAsync(index, [tree], cancellationToken);
                break;
            case 6:
                var view = new SqlCatalogView("dbo", field, "SELECT 1 AS k", [column], [], [], []);
                await catalog.CreateViewAsync(view, cancellationToken: cancellationToken);
                break;
            case 9:
                await catalog.CreateSequenceAsync("dbo", field, new(), cancellationToken);
                break;
            case 10:
                var function = new SqlCatalogFunction("f", "\"F\"()", [], [], "TEXT", "IMMUTABLE", false,
                    $"'{field}'", [], DatabaseObjectOwner.Adhoc, null);
                await catalog.CreateFunctionAsync(function, cancellationToken);
                break;
            case 11:
                var domain = new SqlCatalogDomain("d", "TEXT", $"'{field}'", false, null, null, [], DatabaseObjectOwner.Adhoc, null);
                await catalog.CreateDomainAsync(domain, cancellationToken);
                break;
            case SqlCatalogCreation.NamespaceRecordKind:
                await catalog.CreateSchemaAsync(new SqlCatalogNamespace(field), cancellationToken);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
}
