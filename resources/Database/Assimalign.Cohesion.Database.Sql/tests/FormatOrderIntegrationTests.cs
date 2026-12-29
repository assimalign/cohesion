using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Tests.TestObjects;
using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Sql.Tests;

[Collection(nameof(FormatProbeRecoveryTests))]
public sealed class FormatOrderIntegrationTests
{
    [Theory(DisplayName = "Cohesion Test [Sql] - Older model and B-tree formats have one stable refusal without any file write (#1744, #1809, #1644)")]
    [InlineData(false, 33, 2)]
    [InlineData(true, 33, 2)]
    [InlineData(false, 37, 2)]
    [InlineData(true, 37, 2)]
    [InlineData(false, 38, 2)]
    [InlineData(true, 38, 2)]
    [InlineData(false, 33, 3)]
    [InlineData(true, 33, 3)]
    [InlineData(false, 37, 3)]
    [InlineData(true, 37, 3)]
    [InlineData(false, 38, 3)]
    [InlineData(true, 38, 3)]
    public async Task Open_OlderModelAndPageFormats_ShouldKeepRefusalOrderAndEveryByte(bool clean, int format, int treeFormat)
    {
        // Arrange: build the image through the existing clean/crashed refusal fixture.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-Sql-format-order-" + Guid.NewGuid().ToString("N"));
        try
        {
            await SqlFormatProbe.SeedAsync(root,
                (clean ? "clean-" : "") + (format == 33 ? $"legacy-index{treeFormat}" : $"format{format}-index{treeFormat}"));
            if (!clean) { FormatProbeCrash.AssertUncommittedImages(root); }
            var before = FormatProbeCrash.Snapshot(root);
            // Act / Assert: repeat after disposal so a refusal cannot silently scrub/checkpoint.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await using (var engine = SqlDatabaseEngine.Create("format-order", new() { RootPath = root }))
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                        await engine.OpenDatabaseAsync("probe", CancellationToken.None));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CS06041");
                    failure.Message.ShouldContain($"uses data-storage format {format}", Case.Sensitive);
                    failure.Message.ShouldNotContain("CK06101", Case.Sensitive);
                }
                FormatProbeCrash.AssertUnchanged(root, before);
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }
}
