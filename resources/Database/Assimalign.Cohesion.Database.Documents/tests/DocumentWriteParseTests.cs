using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;
using Assimalign.Cohesion.Database.Indexing;
using Assimalign.Cohesion.Database.Types;

namespace Assimalign.Cohesion.Database.Documents.Tests;

/// <summary>
/// All indexes of a collection take their entries from one parse of the document that a write brings and
/// from one parse of the document that it replaces.
/// </summary>
public sealed class DocumentWriteParseTests
{
    private static readonly string[] _indexes =
    [
        "CREATE INDEX by_n ON {0} (n)",
        "CREATE UNIQUE INDEX by_code ON {0} (code)",
        "CREATE INDEX by_tag ON {0} (tag, n)",
        "CREATE INDEX by_maybe ON {0} (maybe INCLUDE MISSING)",
        "CREATE INDEX by_item ON {0} (DISTINCT ARRAY i FOR i IN items END)",
        "CREATE INDEX by_large ON {0} (DISTINCT ARRAY i FOR i IN items WHEN i > 3 END)",
        "CREATE INDEX by_text ON {0} (text) USING FTS",
        "CREATE INDEX by_place ON {0} (at) USING PLANAR",
        "CREATE INDEX by_globe ON {0} (globe) USING GEO",
        "CREATE VECTOR INDEX by_vector ON {0} (e VECTOR) WITH {{\"dimension\":2,\"similarity\":\"euclidean\"}}",
    ];

    private readonly ITestOutputHelper _output;

    public DocumentWriteParseTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse for each image: a write reads the document that it replaces once for all indexes and its own never")]
    [InlineData("INSERT INTO items (KEY, VALUE) VALUES ('new', {\"n\":1,\"code\":-1})", 0, 0)]
    [InlineData("UPSERT INTO items (KEY, VALUE) VALUES ('0003', {\"n\":1,\"code\":-1})", 1, 0)]
    [InlineData("UPDATE items d SET d.n = 9 WHERE META(d).id = '0003'", 2, 1)]
    [InlineData("UPDATE items d SET d.n = 9 WHERE META(d).id IN ['0003','0005','0007']", 6, 3)]
    [InlineData("DELETE FROM items d WHERE META(d).id = '0003' AND d.n >= 0", 2, 1)]
    [InlineData("MERGE INTO items t USING ['0003','new'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.n = 9 WHEN NOT MATCHED THEN INSERT {\"n\":1,\"code\":-1}", 2, 1)]
    public async Task ExecuteAsync_ManyIndexes_ShouldReadEachReplacedDocumentOnce(string statement, int indexed, int plain)
    {
        foreach (bool hasIndexes in new[] { true, false })
        {
            // Arrange
            await using var fixture = await CreateAsync(hasIndexes);
            int reads = 0;
            fixture.Database.DataStorage.BeforeContentRead = () => reads++;

            // Act
            await fixture.ExecuteAsync(statement);

            // Assert: the statement reads a document once to change it. Without an index nobody needs the old image again.
            reads.ShouldBe(hasIndexes ? indexed : plain, $"{(hasIndexes ? "indexes" : "no index")}: {statement}");
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse for each image: a write of the collection reads the document that it replaces once")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PutAsync_ManyIndexes_ShouldReadTheReplacedDocumentOnce(bool hasIndexes)
    {
        // Arrange
        await using var fixture = await CreateAsync(hasIndexes);
        int reads = 0;
        fixture.Database.DataStorage.BeforeContentRead = () => reads++;

        // Act
        await fixture.PutAsync("new", Json(100));
        int inserted = reads;
        await fixture.PutAsync("new", Json(101));
        int replaced = reads - inserted;
        bool deleted = await fixture.Items.DeleteAsync(fixture.Session, "new", cancellationToken: CancellationToken.None);

        // Assert
        inserted.ShouldBe(0);
        replaced.ShouldBe(hasIndexes ? 1 : 0);
        deleted.ShouldBeTrue();
        (reads - inserted - replaced).ShouldBe(hasIndexes ? 1 : 0);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse for each image: every kind of index gets the entries of each image")]
    public async Task ExecuteAsync_EveryKindOfIndex_ShouldAnswerAsWithoutOne()
    {
        // Arrange: the same documents twice, with every kind of index and with none.
        await using var fixture = await CreateAsync(hasIndexes: true);
        var plain = await fixture.Session.CreateCollectionAsync("plain", CancellationToken.None);
        await fixture.FillAsync(plain, 40, Json);
        string[] writes =
        [
            "UPDATE {0} d SET d.n = d.n + 7, d.tag = CASE WHEN d.n % 2 = 0 THEN 't1' ELSE 't2' END, d.items = [d.n, 99] WHERE d.n % 3 = 0",
            "UPDATE {0} d UNSET d.maybe, d.at, d.e WHERE d.n % 5 = 1",
            "UPDATE {0} d SET d.text = 'green field', d.maybe = NULL, d.globe = {{\"type\":'Point',\"coordinates\":[d.n, 3]}} WHERE d.n % 4 = 2",
            "DELETE FROM {0} d WHERE d.n % 7 = 3",
            "UPSERT INTO {0} (KEY, VALUE) VALUES ('0001', {{\"n\":1000,\"code\":5000,\"items\":[5,6],\"text\":'red',\"at\":[1.5,1.5],\"e\":[0.25,9]}}), ('x', {{\"code\":5001}})",
            "MERGE INTO {0} t USING ['0002','y'] AS s ON KEY s WHEN MATCHED THEN UPDATE SET t.n = 2000 WHEN NOT MATCHED THEN INSERT {{\"n\":3000,\"code\":5002,\"tag\":'t1'}}",
        ];
        string[] queries =
        [
            "SELECT META(d).id, d.tag FROM {0} d WHERE d.n >= 10 AND d.n < 30 ORDER BY META(d).id",
            "SELECT META(d).id, d.n FROM {0} d WHERE d.code = 107",
            "SELECT META(d).id, d.n FROM {0} d WHERE d.tag = 't1' AND d.n > 5 ORDER BY META(d).id",
            "SELECT META(d).id, d.n FROM {0} d WHERE d.maybe IS MISSING ORDER BY META(d).id",
            "SELECT META(d).id, d.n FROM {0} d WHERE d.maybe IS NULL ORDER BY META(d).id",
            "SELECT META(d).id, d.n FROM {0} d WHERE ANY i IN d.items SATISFIES i = 99 END ORDER BY META(d).id",
            "SELECT META(d).id, d.n FROM {0} d WHERE ANY i IN d.items SATISFIES i > 3 AND i < 99 END ORDER BY META(d).id",
            "SELECT META(d).id, d.n FROM {0} d WHERE {2}(d.text, 'green') ORDER BY META(d).id",
            "SELECT META(d).id, d.n FROM {0} d ORDER BY PLANAR_DISTANCE(d.at, [1,1]), META(d).id LIMIT 30",
            "SELECT META(d).id, d.n FROM {0} d ORDER BY GEO_DISTANCE(d.globe, {{\"type\":'Point',\"coordinates\":[5, 5]}}), META(d).id LIMIT 30",
            "SELECT META(d).id, d.n FROM {0} d ORDER BY {1}VECTOR_DISTANCE(d.e, [1,2], 'EUCLIDEAN'), META(d).id LIMIT 100",
        ];

        // Act and assert
        await CompareAsync("filled");
        foreach (string write in writes)
        {
            long changed = await fixture.ExecuteAsync(string.Format(CultureInfo.InvariantCulture, write, "items"));
            (await fixture.ExecuteAsync(string.Format(CultureInfo.InvariantCulture, write, "plain"))).ShouldBe(changed);
            changed.ShouldBeGreaterThan(0);
            await CompareAsync(write);
        }
        await fixture.ExecuteAsync("DELETE FROM items");
        await fixture.ExecuteAsync("DELETE FROM plain");
        await CompareAsync("empty");

        async Task CompareAsync(string state)
        {
            foreach (string query in queries)
            {
                var rows = await fixture.RowsAsync(string.Format(CultureInfo.InvariantCulture, query, "items", "APPROX_", "SEARCH"));
                var expected = await fixture.RowsAsync(string.Format(CultureInfo.InvariantCulture, query, "plain", "", "CONTAINS"));
                rows.ShouldBe(expected, $"{state}: {query}");
            }

            // A query skips an entry that a write forgot to remove. So the entries themselves have to be the ones
            // of an index that is built now.
            foreach (string index in _indexes)
            {
                string name = index.Split(' ').First(word => word.StartsWith("by_", StringComparison.Ordinal));
                await fixture.ExecuteAsync(string.Format(CultureInfo.InvariantCulture, index, "plain"));
                (await EntriesAsync(fixture, "items", name)).ShouldBe(await EntriesAsync(fixture, "plain", name), $"{state}: {name}");
                await fixture.ExecuteAsync($"DROP INDEX {name} ON plain");
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse for each image: a write holds one parsed document at a time, and pays for it once")]
    public async Task PutAsync_LargeDocuments_ShouldPayForOneParsedDocument()
    {
        // Arrange: a document of 100 KB takes much more memory than what the indexes keep of it.
        string json = $"{{\"at\":[1,2],\"pad\":[{string.Join(',', Enumerable.Repeat("12345", 16_000))}]}}";

        // Act
        const string index = "CREATE INDEX {0} ON items (at) USING PLANAR";
        long insert = await LeastWriteBudgetAsync("one", json, WriteKind.Insert, index);
        long replace = await LeastWriteBudgetAsync("one", json, WriteKind.Replace, index);
        long delete = await LeastWriteBudgetAsync("one", json, WriteKind.Delete, index);
        long replaceMany = await LeastWriteBudgetAsync("one", json, WriteKind.Replace, index, index, index, index);

        // Assert: what can be written can also be replaced and deleted. The indexes keep 2,048 bytes each.
        _output.WriteLine($"insert {insert:N0}, replace {replace:N0}, delete {delete:N0}, replace with four indexes {replaceMany:N0} bytes");
        insert.ShouldBeGreaterThan(json.Length);
        replace.ShouldBe(insert);
        delete.ShouldBe(insert);
        replaceMany.ShouldBe(replace + 3 * 2048);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse for each image: whoever reads an image again gets the same JSON")]
    public async Task Read_SecondReader_ShouldGetTheSameJson()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("one", "{\"n\":1}");
        await using var transaction = await fixture.Session.BeginTransactionAsync(cancellationToken: CancellationToken.None);
        int reads = 0;
        fixture.Database.DataStorage.BeforeContentRead = () => reads++;
        long reserved = 0;
        int reservations = 0;
        void Reserve(long bytes)
        {
            reserved += bytes;
            reservations++;
        }

        await fixture.Database.RunAsync(fixture.Session, operation =>
        {
            var collection = fixture.Database.Catalog.FindCollection("items", operation.Context.Snapshot).ShouldNotBeNull();
            var entry = fixture.Database.Catalog.FindDocument(collection.Id, "one", operation.Context.Snapshot).ShouldNotBeNull();
            using var image = fixture.Database.Catalog.OpenImage(entry);

            // Act: the second reader brings a reservation, and the third one has nothing left to pay.
            var first = image.Read(null, CancellationToken.None);
            var second = image.Read(Reserve, CancellationToken.None);
            long paid = reserved;
            int payments = reservations;
            var third = image.Read(Reserve, CancellationToken.None);

            // Assert: two elements are equal when they are the same part of the same parsed document.
            first.GetProperty("n").GetInt32().ShouldBe(1);
            second.Equals(first).ShouldBeTrue();
            third.Equals(first).ShouldBeTrue();
            reads.ShouldBe(1);
            payments.ShouldBeGreaterThan(0);
            reservations.ShouldBe(payments);
            paid.ShouldBeGreaterThan(entry.Length);
            return new ValueTask<bool>(true);
        }, CancellationToken.None);
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse for each image: a document that is too short to exceed a limit never does")]
    public void MayExceed_AnyContent_ShouldBeTrueWheneverTheReservationIsLarger()
    {
        // Arrange: contents with as many tokens for their length as JSON can have, and with few.
        string deep = new string('[', 128) + new string(']', 128);
        double closest = 0;
        foreach (int count in new[] { 0, 1, 5, 20, 21, 22, 84, 85, 86, 341, 342, 1000, 1365, 1366, 5461, 5462, 40_000, 87_381, 87_382, 350_000, 700_000 })
        {
            foreach (string json in new[] { "1", deep, $"[{string.Join(',', Enumerable.Repeat("1", count))}]", $"[{string.Join(',', Enumerable.Repeat("[]", count))}]", $"\"{new string('x', count)}\"" })
            {
                // Act
                var image = new DocumentImage(Encoding.UTF8.GetBytes(json));
                long reserved = 0;
                using (image) { image.Read(bytes => reserved += bytes, CancellationToken.None); }

                // Assert
                DocumentImage.MayExceed(image.Length, reserved - 1).ShouldBeTrue($"{image.Length} bytes: {reserved}");
                closest = Math.Max(closest, (double)reserved / image.Length);
            }
        }
        _output.WriteLine($"at most {closest:F1} times the length");
        DocumentImage.MayExceed(100, 1_000_000).ShouldBeFalse();
        DocumentImage.MayExceed(int.MaxValue, long.MaxValue).ShouldBeFalse();
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse for each image: the memory of the statement pays for the parsed document")]
    [InlineData("UPDATE items d SET d.n = 2 WHERE META(d).id = 'one'", "")]
    [InlineData("DELETE FROM items d WHERE META(d).id = 'one'", "")]
    [InlineData("DELETE FROM items d WHERE META(d).id = 'one'", "USING FTS")]
    [InlineData("UPSERT INTO items (KEY, VALUE) VALUES ('one', {\"n\":2})", "")]
    public async Task ExecuteAsync_SmallStatementMemory_ShouldRefuseTheWrite(string statement, string method)
    {
        // Arrange: a document of 40 KB with 20,000 numbers takes about 0.5 MB parsed, and the statement has 0.3 MB.
        await using var plain = await CreateLargeAsync(hasIndex: false);
        await using var fixture = await CreateLargeAsync(hasIndex: true);

        // Act
        long written = await plain.ExecuteAsync(statement);
        var refused = await Should.ThrowAsync<DatabaseException>(() => fixture.ExecuteAsync(statement));

        // Assert: a write of the collection has no statement, and its memory is not limited.
        written.ShouldBe(1);
        refused.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CD05018");
        (await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.n > 0")).ShouldBe(["1"]);
        await fixture.PutAsync("one", "{\"n\":3}");
        (await fixture.RowsAsync("SELECT RAW d.n FROM items d WHERE d.n > 0")).ShouldBe(["3"]);

        async Task<DocumentAccessFixture> CreateLargeAsync(bool hasIndex)
        {
            var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = 300_000 });
            if (hasIndex) { await fixture.ExecuteAsync($"CREATE INDEX by_n ON items (n) {method}"); }
            await fixture.PutAsync("one", $"{{\"n\":1,\"a\":[{string.Join(',', Enumerable.Repeat(1, 20_000))}]}}");
            return fixture;
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse for each image: a write pays for what each vector and spatial index keeps")]
    public async Task PutAsync_VectorAndSpatialIndexes_ShouldPayForWhatTheyKeep()
    {
        // Arrange
        const string json = """{"e":[1,2]}""";
        const string vector = "CREATE VECTOR INDEX {0} ON items (e VECTOR) WITH {{\"dimension\":2,\"similarity\":\"euclidean\"}}";
        const string place = "CREATE INDEX {0} ON items (at) USING PLANAR";
        string id = new('i', 40);
        long parsed = 0;
        using (var image = new DocumentImage(Encoding.UTF8.GetBytes(json))) { image.Read(bytes => parsed += bytes, CancellationToken.None); }

        // Act
        long oneVector = await LeastWriteBudgetAsync(id, json, WriteKind.Insert, vector);
        long twoVectors = await LeastWriteBudgetAsync(id, json, WriteKind.Insert, vector, vector);
        long onePlace = await LeastWriteBudgetAsync(id, json, WriteKind.Insert, place);
        long twoPlaces = await LeastWriteBudgetAsync(id, json, WriteKind.Insert, place, place);

        // Assert: the workspace of 34 vectors is there once. Each vector stays, and its reading needs a copy.
        oneVector.ShouldBe(96 * 1024 + 34 * sizeof(float) * 2 + (1024 + 8 * 2) + (256 + 8 * 2 + 80) + parsed);
        twoVectors.ShouldBe(oneVector + 1024 + 8 * 2);

        // Without a point, the key is one byte and the id of the document. It is there twice with its undo copy.
        twoPlaces.ShouldBe(onePlace + 2048 + 2 * (1 + 2 * id.Length - 8));
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse for each image: an index build pays for the parsed document and for the path")]
    [InlineData("CREATE INDEX {0} ON items ({1})", 0)]
    [InlineData("CREATE INDEX {0} ON items ({1}) USING FTS", 0)]
    [InlineData("CREATE VECTOR INDEX {0} ON items ({1} VECTOR) WITH {{\"dimension\":2,\"similarity\":\"euclidean\"}}", 96 * 1024)]
    public async Task ExecuteAsync_IndexBuild_ShouldPayForTheParsedDocument(string index, long workspace)
    {
        // Arrange: a document with 20,000 numbers takes about 0.5 MB.
        string json = $"{{\"n\":1,\"a\":[{string.Join(',', Enumerable.Repeat(1, 20_000))}]}}";
        long parsed = 0;
        using (var image = new DocumentImage(Encoding.UTF8.GetBytes(json))) { image.Read(bytes => parsed += bytes, CancellationToken.None); }

        // Act
        long shortPath = await LeastBuildBudgetAsync("p");
        long longPath = await LeastBuildBudgetAsync(new string('p', 101));

        // Assert
        _output.WriteLine($"parsed {parsed:N0}, build {shortPath:N0}, with a long path {longPath:N0} bytes");
        shortPath.ShouldBeGreaterThan(parsed + workspace);
        // A character of the path takes 80 bytes while a document is read, and one in the description of the index.
        longPath.ShouldBe(shortPath + 100 * (80 + 1));

        async Task<long> LeastBuildBudgetAsync(string path)
        {
            await using var fixture = await DocumentAccessFixture.CreateAsync();
            await fixture.PutAsync("one", json);
            int count = 0;
            return await LeastBudgetAsync(async budget =>
            {
                fixture.Database.Catalog.IndexBuildMemoryBudget = budget;
                await fixture.ExecuteAsync(string.Format(CultureInfo.InvariantCulture, index, $"built{count++}", path));
            });
        }
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse for each image: the parsed document counts in addition to what the statement holds")]
    [InlineData("INSERT INTO items (KEY k, VALUE v) SELECT 'two' AS k, s AS v FROM source s", "")]
    [InlineData("INSERT INTO items (KEY k, VALUE v) SELECT 'two' AS k, s AS v FROM source s", "USING PLANAR")]
    [InlineData("UPDATE items d SET d.n = 2", "")]
    [InlineData("UPDATE items d SET d.n = 2", "USING PLANAR")]
    public async Task ExecuteAsync_StatementHoldsDocuments_ShouldAddTheParsedOne(string statement, string method)
    {
        // Arrange
        string json = $"{{\"n\":1,\"a\":[{string.Join(',', Enumerable.Repeat(1, 20_000))}]}}";
        long parsed = 0;
        using (var image = new DocumentImage(Encoding.UTF8.GetBytes(json))) { image.Read(bytes => parsed += bytes, CancellationToken.None); }

        // Act
        long plain = await LeastBudgetAsync(budget => WriteAsync(budget, hasIndex: false));
        long indexed = await LeastBudgetAsync(budget => WriteAsync(budget, hasIndex: true));

        // Assert: the statement holds at least the new document when the indexes read it.
        _output.WriteLine($"parsed {parsed:N0}, without an index {plain:N0}, with one {indexed:N0} bytes");
        indexed.ShouldBeGreaterThan(plain);
        indexed.ShouldBeGreaterThan(parsed + json.Length);

        async Task WriteAsync(long budget, bool hasIndex)
        {
            await using var fixture = await DocumentAccessFixture.CreateAsync(new() { StatementMemoryBudget = budget });
            if (hasIndex) { await fixture.ExecuteAsync($"CREATE INDEX by_n ON items (n) {method}"); }
            var source = await fixture.Session.CreateCollectionAsync("source", CancellationToken.None);
            fixture.Database.Catalog.IndexBuildMemoryBudget = 16L * 1024 * 1024;
            await fixture.PutAsync(source, "one", json);
            await fixture.PutAsync("one", json);
            fixture.Database.Catalog.IndexBuildMemoryBudget = budget;
            (await fixture.ExecuteAsync(statement)).ShouldBe(1);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Documents] - One parse for each image: an index refuses the new document before anybody reads the old one")]
    public async Task PutAsync_ReplacedContentIsDamaged_ShouldReportTheNewDocumentFirst()
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("one", "{\"at\":[1,2],\"n\":1}");
        await fixture.ExecuteAsync("CREATE INDEX by_n ON items (n)");
        await fixture.ExecuteAsync("CREATE INDEX by_place ON items (at) USING PLANAR WITH {\"min\":0,\"max\":10}");
        fixture.Database.DataStorage.BeforeContentRead = () => throw new JsonException("The old document is damaged.");

        // Act
        var damaged = await Should.ThrowAsync<DatabaseException>(() => fixture.PutAsync("one", "{\"at\":[3,4]}"));
        var outside = await Should.ThrowAsync<DatabaseException>(() => fixture.PutAsync("one", "{\"at\":[11,4]}"));
        fixture.Database.DataStorage.BeforeContentRead = null;

        // Assert: neither write has changed anything.
        damaged.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CK06003");
        outside.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CD02032");
        (await fixture.RowsAsync("SELECT RAW d.at FROM items d WHERE d.n = 1")).ShouldBe(["[1,2]"]);
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - One parse for each image: every kind of index names a damaged document")]
    [InlineData("CREATE INDEX by_text ON items (text) USING FTS")]
    [InlineData("CREATE INDEX by_globe ON items (globe) USING GEO")]
    [InlineData("CREATE VECTOR INDEX by_vector ON items (e VECTOR) WITH {\"dimension\":2,\"similarity\":\"euclidean\"}")]
    public async Task PutAsync_ReplacedContentIsDamaged_ShouldNameTheDamage(string index)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.PutAsync("one", "{\"text\":\"red\",\"n\":1}");
        await fixture.ExecuteAsync(index);
        fixture.Database.DataStorage.BeforeContentRead = () => throw new JsonException("The old document is damaged.");

        // Act
        var damaged = await Should.ThrowAsync<DatabaseException>(() => fixture.PutAsync("one", "{\"n\":2}"));
        fixture.Database.DataStorage.BeforeContentRead = null;

        // Assert
        damaged.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CK06003");
        (await fixture.RowsAsync("SELECT RAW d.n FROM items d")).ShouldBe(["1"]);
    }

    // The smallest budget that is enough, to the byte.
    private static async Task<long> LeastBudgetAsync(Func<long, Task> run)
    {
        long low = 0;
        long high = 16L * 1024 * 1024;
        while (low + 1 < high)
        {
            long budget = low + (high - low) / 2;
            try
            {
                await run(budget);
                high = budget;
            }
            catch (DatabaseException refused)
            {
                refused.Diagnostics.ShouldContain(diagnostic => diagnostic.Code == "CD05018");
                low = budget;
            }
        }
        return high;
    }

    private static async Task<long> LeastWriteBudgetAsync(string id, string json, WriteKind kind, params string[] indexes)
    {
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        for (int i = 0; i < indexes.Length; i++)
        {
            await fixture.ExecuteAsync(string.Format(CultureInfo.InvariantCulture, indexes[i], $"index{i}"));
        }
        long plenty = fixture.Database.Catalog.IndexBuildMemoryBudget;
        return await LeastBudgetAsync(async budget =>
        {
            fixture.Database.Catalog.IndexBuildMemoryBudget = plenty;
            await fixture.Items.DeleteAsync(fixture.Session, id, cancellationToken: CancellationToken.None);
            if (kind != WriteKind.Insert) { await fixture.PutAsync(id, json); }
            fixture.Database.Catalog.IndexBuildMemoryBudget = budget;
            if (kind != WriteKind.Delete) { await fixture.PutAsync(id, json); }
            else { await fixture.Items.DeleteAsync(fixture.Session, id, cancellationToken: CancellationToken.None); }
        });
    }

    // Every entry of an index that the session sees, with the document that it belongs to.
    private static ValueTask<List<string>> EntriesAsync(DocumentAccessFixture fixture, string collection, string name)
        => fixture.Database.RunAsync(fixture.Session, async operation =>
        {
            var catalog = fixture.Database.Catalog;
            var snapshot = operation.Context.Snapshot;
            var id = catalog.FindCollection(collection, snapshot).ShouldNotBeNull().Id;
            var index = catalog.GetIndexes(id, snapshot).Single(index => index.Name == name);
            var entries = new List<string>();
            if (index.AnalyzerId != 0)
            {
                var postings = catalog.ResolvePostings(index);
                foreach (var term in postings.EnumerateTerms(IndexKeyRange.All))
                {
                    await using var cursor = postings.OpenCursor(snapshot, term);
                    while (await cursor.MoveNextAsync(CancellationToken.None)) { Add(term, cursor.CurrentEntryReference); }
                }
                entries.Sort(StringComparer.Ordinal);
                return entries;
            }
            if (index.Dimension != 0)
            {
                foreach (var match in catalog.ResolveGraph(index).Search(snapshot, DatabaseVector.Create([1f, 2f]), 1000).Span)
                {
                    Add(match.Distance, match.EntryReference);
                }
            }
            var tree = index.Dimension != 0 ? catalog.ResolveNulls(index) : catalog.ResolveIndex(index);
            await using var keys = tree.OpenCursor(snapshot, IndexKeyRange.All);
            while (await keys.MoveNextAsync(CancellationToken.None)) { Add(keys.CurrentKey, keys.CurrentEntryReference); }
            entries.Sort(StringComparer.Ordinal);
            return entries;

            void Add(object value, ulong reference)
            {
                string text = value is IndexKey key ? Convert.ToHexString(key.Encoded.Span) : string.Create(CultureInfo.InvariantCulture, $"{value}");
                entries.Add($"{text} {catalog.PostingDocument(id, reference, snapshot)?.Id ?? "of no document"}");
            }
        }, CancellationToken.None);

    private enum WriteKind
    {
        Insert,
        Replace,
        Delete,
    }

    private static async Task<DocumentAccessFixture> CreateAsync(bool hasIndexes)
    {
        var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.FillAsync(40, Json);
        foreach (string index in hasIndexes ? _indexes : [])
        {
            await fixture.ExecuteAsync(string.Format(CultureInfo.InvariantCulture, index, "items"));
        }
        return fixture;
    }

    private static string Json(int i)
        => $"{{\"n\":{i},\"code\":{i + 100},\"tag\":\"t{i % 5}\",\"items\":[{i % 6},{i % 7}],\"at\":[{i % 8},{i / 8}],\"text\":\"{(i % 2 == 0 ? "green" : "red")} apple\"," +
            $"\"globe\":{{\"type\":\"Point\",\"coordinates\":[{i % 9 - 4},{i % 5}]}},\"e\":[{i}.5,{i * 3 % 11}]{(i % 3 == 0 ? "" : $",\"maybe\":{i}")}}}";
}
