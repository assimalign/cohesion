using System;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Protocol;

namespace Assimalign.Cohesion.Database.Client.Tests;

public sealed class DatabaseConnectionFactoryTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Client] - Failed creation returns the session and its only slot")]
    [InlineData("throw")]
    [InlineData("null")]
    [InlineData("attached")]
    public async Task ConnectAsync_InvalidFactoryResult_ShouldReuseSession(string failure)
    {
        // Arrange
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var harness = await ClientTestHarness.StartAsync(
            configureSettings: settings => settings.MaxPoolSize = 1);
        var expected = new InvalidOperationException("Application connection factory failed.");
        TestConnection? previous = null;
        bool fail = true;
        await using var client = TestClient.Create(new()
        {
            Settings = harness.Client.Settings,
            ConnectionFactory = harness.Listener.CreateFactory(),
            Family = SqlProtocol.Family,
            CreateConnection = () => !fail ? new TestConnection() : failure switch
            {
                "throw" => throw expected,
                "null" => null!,
                _ => previous!,
            },
        });
        if (failure == "attached")
        {
            fail = false;
            previous = await client.ConnectAsync(timeout.Token);
            await previous.DisposeAsync();
            fail = true;
        }

        // Act
        var error = await Should.ThrowAsync<InvalidOperationException>(
            () => client.ConnectAsync(timeout.Token).AsTask());
        var session = harness.Server.Sessions.ShouldHaveSingleItem().Id;
        fail = false;
        await using var next = await client.ConnectAsync(timeout.Token);

        // Assert
        if (failure == "throw") { error.ShouldBeSameAs(expected); }
        if (previous is not null) { previous.IsOpen.ShouldBeFalse(); }
        next.IsOpen.ShouldBeTrue();
        harness.Server.Sessions.ShouldHaveSingleItem().Id.ShouldBe(session);
    }
}
