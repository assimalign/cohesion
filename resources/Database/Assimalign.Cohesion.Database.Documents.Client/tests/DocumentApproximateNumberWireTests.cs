using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Database.Documents.Client.Tests;

public sealed class DocumentApproximateNumberWireTests
{
    public static TheoryData<bool, object, string> Values => new()
    {
        { false, 0.1, "0.1" },
        { true, 0.1, "0.1" },
        { false, 0.1f, "0.1" },
        { true, 2.675f, "2.675" },
        { false, 1d / 3d, "0.3333333333333333" },
        { false, -1e-7, "-0.0000001" },
    };

    [Theory(DisplayName = "Cohesion Test [Documents.Client] - Approximate numbers: a double or float parameter travels with the digits it prints")]
    [MemberData(nameof(Values))]
    public async Task ExecuteAsync_ApproximateParameter_ShouldStoreAndFindPrintedDigits(bool tcp, object value, string expected)
    {
        // Arrange
        await using var harness = await DocumentClientTestHarness.StartAsync(tcp);
        await using var connection = await harness.Client.ConnectAsync(harness.Token);
        await connection.CreateCollectionAsync("items", harness.Token);
        await connection.PutAsync("items", "json", Encoding.UTF8.GetBytes($"{{\"n\":{expected}}}"), cancellationToken: harness.Token);
        var parameters = new Dictionary<string, object?> { ["value"] = value };

        // Act
        await connection.ExecuteAsync("INSERT INTO items (KEY, VALUE) VALUES ('sent', {'n': $value})", parameters, harness.Token);
        var found = await connection.QueryAsync("SELECT META().id FROM items WHERE n = $value ORDER BY META().id", parameters, harness.Token);

        // Assert
        var stored = (await connection.GetAsync("items", "sent", harness.Token)).ShouldNotBeNull();
        Encoding.UTF8.GetString(stored.Content.Span).ShouldBe($"{{\"n\":{expected}}}");
        found.Count.ShouldBe(2);
        found[0][0].ShouldBe("json");
        found[1][0].ShouldBe("sent");
    }
}
