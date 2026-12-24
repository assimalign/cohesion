using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Hosting.Internal;
using Assimalign.Cohesion.Database.Sql;
using Assimalign.Cohesion.Web.Health;

namespace Assimalign.Cohesion.Database.Hosting.Tests;

[Collection(DatabaseProvisioningHealthCollection.Name)]
public sealed class DatabaseHealthIdentityTests
{
    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - A declared Sales and pending sales share one database identity")]
    public async Task GetHealthAsync_DatabaseNameContract_ShouldAddressDeclaredDatabaseIgnoringCase()
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddSqlEngine("Store", sql => sql.AddDatabase("Sales"));
        await using var application = builder.Build();
        var context = application.Context;
        var engine = context.GetEngine("Store");
        PendingReopens(context.ReopenService.ShouldNotBeNull()) =
            [new ReopenState(engine, "sales", null, 1, new InvalidOperationException(), TimeSpan.Zero)];

        // Act
        var health = await context.GetHealthAsync("database/Store/sales", CancellationToken.None);

        // Assert
        engine.TryGetDatabase("sales", out var database).ShouldBeTrue();
        database!.Name.ToString().ShouldBe("Sales");
        context.HealthComponentNames.ShouldBe(["engine/Store", "database/Store/sales", "database.accepting"]);
        health.Status.ShouldBe(DatabaseHealthStatus.Healthy);
        (await context.GetHealthAsync("database/Store/SALES", CancellationToken.None)).Status.ShouldBe(health.Status);
        (await context.GetHealthAsync("database/store/sales", CancellationToken.None)).Status.ShouldBe(DatabaseHealthStatus.Unhealthy);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Deferred database declarations preserve the engine refusal")]
    public void Build_DatabaseNameContract_ShouldRefuseBeforeProvisioning()
    {
        // Arrange
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddSqlEngine("Store", sql => sql.AddDatabase("nul.txt"));
        var expected = Should.Throw<ArgumentException>(() => SqlDatabaseEngine.CreateBuilder("Store").AddDatabase("nul.txt"));

        // Act
        var failure = Should.Throw<ArgumentException>(() => builder.Build());

        // Assert
        failure.Message.ShouldBe(expected.Message);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Out of memory escapes discovery and both component evaluation forms (#1790)")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task GetHealthAsync_WithOutOfMemoryInventory_ShouldPropagate(int path)
    {
        // Arrange
        var failure = new OutOfMemoryException();
        await using var engine = new RecordingEngine("memory") { InventoryException = failure };
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act / Assert
        if (path == 0) { Should.Throw<OutOfMemoryException>(() => application.Context.HealthComponentNames).ShouldBeSameAs(failure); }
        else
        {
            (await Should.ThrowAsync<OutOfMemoryException>(() => path == 1
                ? application.Context.GetHealthAsync("engine/memory", CancellationToken.None).AsTask()
                : (Task)application.Context.GetHealthAsync(CancellationToken.None).AsTask())).ShouldBeSameAs(failure);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Discovery alone evaluates no healthy engine (#1790)")]
    public async Task HealthComponentNames_WithHealthyEngine_ShouldReadNoOfflineState()
    {
        // Arrange
        await using var engine = new RecordingEngine("healthy");
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act
        var names = application.Context.HealthComponentNames;

        // Assert
        names.ShouldBe(["engine/healthy", "database.accepting"]);
        engine.OfflineReads.ShouldBe(0);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Cancellation during inventory escapes both component evaluation forms (#1790)")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetHealthAsync_CallerCancelsDuringInventory_ShouldCancel(bool single)
    {
        // Arrange
        using var caller = new CancellationTokenSource();
        await using var engine = new RecordingEngine("custom", EngineModel.Custom);
        await using var database = new IdentityDatabase(engine, "tenant 1");
        engine.OpenInventory = () => { caller.Cancel(); return [database]; };
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act / Assert
        var failure = await Should.ThrowAsync<OperationCanceledException>(() => single
            ? application.Context.GetHealthAsync("database/custom/tenant%201", caller.Token).AsTask()
            : (Task)application.Context.GetHealthAsync(caller.Token).AsTask());
        failure.CancellationToken.ShouldBe(caller.Token);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Escaped custom database names agree with the HTTP aggregate (#1790)")]
    public async Task GetHealthAsync_WithEscapedDatabaseName_ShouldMatchAggregate()
    {
        // Arrange
        await using var engine = new RecordingEngine("custom", EngineModel.Custom);
        await using var database = new IdentityDatabase(engine, "tenant 1");
        engine.Instances = [database];
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act
        var name = application.Context.HealthComponentNames.Single(value => value.StartsWith("database/", StringComparison.Ordinal));
        var single = await application.Context.GetHealthAsync(name, CancellationToken.None);
        var aggregate = await application.Context.CheckAsync(CancellationToken.None);

        // Assert
        name.ShouldBe("database/custom/tenant%201");
        single.Status.ShouldBe(DatabaseHealthStatus.Healthy);
        ((int)single.Status).ShouldBe((int)aggregate.Status);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Escaped database names use ordinal ignore-case equality")]
    public async Task GetHealthAsync_EscapedDatabaseName_ShouldMatchDecodedCase()
    {
        // Arrange
        await using var engine = new RecordingEngine("custom", EngineModel.Custom);
        await using var database = new IdentityDatabase(engine, "Été");
        engine.Instances = [database];
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act
        var health = await application.Context.GetHealthAsync("database/custom/%C3%A9t%C3%A9", CancellationToken.None);

        // Assert
        health.Status.ShouldBe(DatabaseHealthStatus.Healthy);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Distinct ASCII and non-ASCII database names keep separate components (#1879)")]
    [InlineData("S", "ſ", "%C5%BF")]
    [InlineData("I", "ı", "%C4%B1")]
    [InlineData("K", "\u212A", "%E2%84%AA")]
    public async Task GetHealthAsync_WithDistinctNames_ShouldKeepDistinctComponents(string letter, string other, string escaped)
    {
        // Arrange
        await using var engine = new RecordingEngine("custom", EngineModel.Custom);
        await using var ascii = new IdentityDatabase(engine, letter);
        await using var nonAscii = new IdentityDatabase(engine, other);
        engine.Instances = [ascii, nonAscii];
        engine.Offline = [letter.ToLowerInvariant()];
        string asciiName = "database/custom/" + letter.ToLowerInvariant();
        string otherName = "database/custom/" + escaped;
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act
        var names = application.Context.HealthComponentNames;
        var observations = await application.Context.GetHealthAsync(CancellationToken.None);

        // Assert
        ((DatabaseName)letter).ShouldNotBe((DatabaseName)other);
        names.ShouldBe(["engine/custom", otherName, asciiName, "database.accepting"]);
        observations.Select(value => value.Name).ShouldBe(names);
        observations.Single(value => value.Name == asciiName).Status.ShouldBe(DatabaseHealthStatus.Unhealthy);
        observations.Single(value => value.Name == otherName).Status.ShouldBe(DatabaseHealthStatus.Healthy);
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Discovery and Complete sort escaped component names identically (#1790)")]
    public async Task HealthComponentNames_WithEscapedNames_ShouldMatchCompleteOrder()
    {
        // Arrange
        await using var engine = new RecordingEngine("custom", EngineModel.Custom);
        await using var ascii = new IdentityDatabase(engine, "z");
        await using var escaped = new IdentityDatabase(engine, "\u212A");
        engine.Instances = [ascii, escaped];
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act
        var names = application.Context.HealthComponentNames;
        var observations = await application.Context.GetHealthAsync(CancellationToken.None);

        // Assert
        names.ShouldBe(["engine/custom", "database/custom/%E2%84%AA", "database/custom/z", "database.accepting"]);
        observations.Select(value => value.Name).ShouldBe(names);
    }

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Open, offline, failed and pending inventories share one escaped component spelling (#1879)")]
    [InlineData("Tenant 1", "TENANT 1", "tenant 1", "tenant%201")]
    [InlineData("Été", "ÉTÉ", "été", "%C3%89t%C3%89")]
    [InlineData("\U00010428A", "\U00010400A", "\U00010428a", "%F0%90%90%80a")]
    public async Task GetHealthAsync_WithInventoryCaseVariants_ShouldKeepComponentIdentity(
        string mixed, string upper, string lower, string escaped)
    {
        // Arrange
        await using var engine = new RecordingEngine("custom", EngineModel.Custom);
        await using var database = new IdentityDatabase(engine, mixed);
        engine.Instances = [database];
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();
        var context = application.Context;
        string component = "database/custom/" + escaped;

        // Act / Assert
        await CheckAsync(mixed, DatabaseHealthStatus.Healthy);
        engine.Offline = [upper];
        await CheckAsync(upper, DatabaseHealthStatus.Unhealthy);
        engine.Instances = [];
        engine.Offline = [];
        var service = context.ReopenService.ShouldNotBeNull();
        PendingReopens(service) = [new ReopenState(engine, lower, null, 1, new InvalidOperationException(), TimeSpan.Zero)];
        await CheckAsync(lower, DatabaseHealthStatus.Unhealthy);
        PendingReopens(service) = [];
        await Should.ThrowAsync<NotSupportedException>(() => engine.OpenDatabaseAsync(mixed, CancellationToken.None).AsTask());
        await CheckAsync(mixed, DatabaseHealthStatus.Unhealthy);

        async Task CheckAsync(string reported, DatabaseHealthStatus status)
        {
            var names = context.HealthComponentNames;
            var observations = await context.GetHealthAsync(CancellationToken.None);

            // Assert
            names.ShouldBe(["engine/custom", component, "database.accepting"]);
            observations.Select(value => value.Name).ShouldBe(names);
            var complete = observations.Single(value => value.Name == component);
            complete.Status.ShouldBe(status);
            complete.Data["database"].ShouldBe(reported);
            foreach (string spelling in new[] { mixed, upper, lower })
            {
                var single = await context.GetHealthAsync("database/custom/" + Uri.EscapeDataString(spelling), CancellationToken.None);
                single.Name.ShouldBe(component);
                single.Status.ShouldBe(status);
                single.Data["database"].ShouldBe(reported);
            }
        }
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Every Unicode scalar preserves database component identity (#1879)")]
    public void DatabaseName_AllUnicodeScalars_ShouldPreserveIdentity()
    {
        // Arrange
        const int limit = 0x110000;
        const string prefix = "database/custom/";
        var names = new HashSet<DatabaseName>(limit);

        // Act / Assert
        for (int scalar = 0; scalar < limit; scalar++)
        {
            if (!Rune.IsValid(scalar)) { continue; }
            // The prefix makes a white-space scalar a valid database name too.
            DatabaseName name = "x" + char.ConvertFromUtf32(scalar);
            string component = DatabaseHealthObservations.DatabaseName("custom", name);
            // If each component decodes to its own identity, distinct identities cannot share one.
            DatabaseName decoded = Uri.UnescapeDataString(component.AsSpan(prefix.Length));
            if (decoded != name) { decoded.ShouldBe(name, $"U+{scalar:X}"); }
            if (names.Add(name)) { continue; }

            names.TryGetValue(name, out var first);
            CheckLookup(first, name);
            CheckLookup(name, first);
        }

        static void CheckLookup(DatabaseName stored, DatabaseName requested)
        {
            string key = DatabaseHealthObservations.DatabaseName("custom", requested);
            var observations = new DatabaseHealthObservations(key);
            observations.WantsDatabase("custom", stored).ShouldBeTrue();
            observations.Database("custom", stored, false, null, null);
            observations.GetComponent(key).Status.ShouldBe(DatabaseHealthStatus.Healthy);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_pendingReopens")]
    private static extern ref IReadOnlyList<ReopenState> PendingReopens(DatabaseReopenService service);

    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Invalid UTF-16 engine names fail all registration paths (#1790)")]
    [InlineData(0xD800)]
    [InlineData(0xD801)]
    [InlineData(0xDC00)]
    public async Task AddEngine_WithUnpairedSurrogate_ShouldRejectBeforeFactory(int surrogate)
    {
        // Arrange
        string name = "engine" + (char)surrogate;
        await using var engine = new RecordingEngine(name, EngineModel.Custom);
        var builder = DatabaseApplication.CreateBuilder();
        bool invoked = false;

        // Act / Assert
        Should.Throw<ArgumentException>(() => builder.AddEngine(engine));
        Should.Throw<ArgumentException>(() => builder.AddEngine(name, _ => { invoked = true; return engine; }));
        Should.Throw<ArgumentException>(() => ((IDatabaseApplicationBuilder)builder).AddEngine(name, _ => { invoked = true; return engine; }));
        invoked.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Database.Hosting] - Engine names retain valid surrogate pairs and ordinal identity (#1790)")]
    public async Task AddEngine_WithValidSurrogatePair_ShouldKeepEscapedIdentity()
    {
        // Arrange
        await using var engine = new RecordingEngine("engine\U0001F600", EngineModel.Custom);
        var builder = DatabaseApplication.CreateBuilder();
        builder.AddEngine(engine);
        await using var application = builder.Build();

        // Act / Assert
        application.Context.HealthComponentNames.ShouldContain("engine/engine%F0%9F%98%80");
    }

    private sealed class IdentityDatabase : DatabaseInstance
    {
        internal IdentityDatabase(DatabaseEngine engine, string name) : base(name, engine) { }
        protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        protected override void DisposeCore() { }
        protected override ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
    }
}
