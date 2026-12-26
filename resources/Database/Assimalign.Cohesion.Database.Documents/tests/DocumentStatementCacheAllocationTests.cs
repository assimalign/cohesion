#if !DEBUG
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;
using Xunit.Abstractions;

using Assimalign.Cohesion.Database.Documents.Internal;
using Assimalign.Cohesion.Database.Documents.Language;
using Assimalign.Cohesion.Database.Documents.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection(nameof(DocumentLikeCancellationCollection))]
public sealed class DocumentStatementCacheAllocationTests
{
    private readonly ITestOutputHelper _output;

    public DocumentStatementCacheAllocationTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Theory(DisplayName = "Cohesion Test [Documents] - Statement cache: Should halve what parsing and planning a point read allocate (#1538)")]
    [InlineData("SELECT * FROM items WHERE META().id = $id")]
    [InlineData("SELECT i.name, i.k FROM items AS i WHERE META(i).id = $id")]
    [InlineData("SELECT i.name FROM items AS i WHERE i.k = $k")]
    [InlineData("SELECT i.name FROM items AS i WHERE i.k = $k LIMIT $id")]
    public async Task ReadStatement_RepeatedPointRead_ShouldAllocateLessThanHalfAsync(string query)
    {
        // Arrange
        await using var fixture = await DocumentAccessFixture.CreateAsync();
        await fixture.ExecuteAsync("CREATE INDEX k ON items (k)");
        var database = fixture.Database;
        var parameters = new Dictionary<string, object?> { ["id"] = 7, ["k"] = 7 };

        // Act
        var (first, repeated) = await database.RunAsync(fixture.Session, operation =>
        {
            DocumentStatementPlan Plan(OqlQueryStatement syntax, DocumentStatement? shared) => new DocumentPlanner(database.Catalog,
                operation.Context.Snapshot, parameters, functions: database.Engine.Functions, shared: shared).Plan(syntax.OqlExpression, operation: operation);
            long alone = Measure(() => Plan(DocumentQueryRequest.FromOql(database.Engine.ParserOptions, query, parameters).Statement, null));
            return ValueTask.FromResult((alone, Measure(() =>
            {
                var shared = database.ReadStatement(query);
                return Plan(shared.Syntax, shared);
            })));
        }, CancellationToken.None);

        // Assert
        _output.WriteLine($"{query}: {first:N0} bytes for a new text, {repeated:N0} for a repeated one");
        repeated.ShouldBeLessThan(first / 2);
    }

    private static long Measure(Func<object> run)
    {
        for (int i = 0; i < 100; i++) { GC.KeepAlive(run()); }
        long minimum = long.MaxValue;
        for (int round = 0; round < 5; round++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) { GC.KeepAlive(run()); }
            minimum = Math.Min(minimum, GC.GetAllocatedBytesForCurrentThread() - before);
        }
        return minimum / 100;
    }
}
#endif
