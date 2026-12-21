using System;
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;


namespace Assimalign.Cohesion.Database.Hosting.Tests;

public sealed partial class DatabaseHostingEventSourceTests
{
    [Theory(DisplayName = "Cohesion Test [Database.Hosting] - Progress detail: health and events cap at 4096 UTF-16 code units without splitting surrogate pairs")]
    [InlineData(4092)]
    [InlineData(4093)]
    public async Task Health_LargeProgressDetail_ShouldBoundWithoutSplittingSurrogates(int prefixLength)
    {
        // Arrange
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await using var engine = new RecordingEngine();
        await using var database = new DetailDatabase(engine, new string('x', prefixLength) + "\U0001F600" + new string('y', 100));
        engine.Instances = [database];
        var builder = new DatabaseApplicationBuilder(new DatabaseApplicationOptions { ReopenOfflineDatabases = false });
        builder.AddEngine(engine);
        await using var app = builder.Build(guard.Token);
        using var recorder = new HostingEventRecorder(EventLevel.Informational);

        // Act
        var result = await app.Context.CheckAsync(guard.Token);
        string healthDetail = result.Data!["engine.0.provisioning.0.detail"].ShouldBeOfType<string>();
        string eventDetail = recorder.Events.Single(entry => entry.EventId == 14).Payload![12].ShouldBeOfType<string>();

        // Assert
        char.IsHighSurrogate(eventDetail[^4]).ShouldBeFalse();
        healthDetail.Length.ShouldBeLessThanOrEqualTo(4096);
        eventDetail.ShouldBe(healthDetail);
        healthDetail.ShouldEndWith("...");
        char.IsHighSurrogate(healthDetail[^4]).ShouldBeFalse();
        result.Description!.ShouldContain(healthDetail, Case.Sensitive);
    }

    private sealed class DetailDatabase : DatabaseInstance
    {
        public DetailDatabase(DatabaseEngine engine, string detail) : base("detail", engine)
        { SetProvisioningProgress(new DatabaseProvisioningProgress("RewriteTable", "items", 1, 1, false, failureCode: "TEST001", detail: detail)); }
        protected override ValueTask<DatabaseSession> CreateSessionCoreAsync(CancellationToken cancellationToken)
            => throw new NotSupportedException();
        protected override void DisposeCore() { }
        protected override ValueTask DisposeAsyncCore() => ValueTask.CompletedTask;
    }
}
