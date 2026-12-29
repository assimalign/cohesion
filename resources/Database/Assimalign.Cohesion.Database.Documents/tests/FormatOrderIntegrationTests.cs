using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.Documents.Tests;

[Collection(nameof(FormatProbeFixTests))]
public sealed class FormatOrderIntegrationTests
{
    [Theory(DisplayName = "Cohesion Test [Documents] - Older model and B-tree formats have one stable refusal without any file write (#1744, #1809, #1644)")]
    [InlineData(false, 2, 2)]
    [InlineData(true, 2, 2)]
    [InlineData(false, 3, 2)]
    [InlineData(true, 3, 2)]
    [InlineData(false, 2, 3)]
    [InlineData(true, 2, 3)]
    [InlineData(false, 3, 3)]
    [InlineData(true, 3, 3)]
    public async Task Open_OlderModelAndPageFormats_ShouldKeepRefusalOrderAndEveryByte(bool clean, int format, int treeFormat)
    {
        // Arrange: build the image through the existing clean/crashed refusal fixture.
        string root = Path.Combine(Path.GetTempPath(), "cohesion-Documents-format-order-" + Guid.NewGuid().ToString("N"));
        try
        {
            await FormatProbeCrash.SeedAsync("Documents", root, legacy: true,
                (clean ? "clean-" : "") + (format == 2 ? $"legacy-index{treeFormat}" : $"index3-index{treeFormat}"));
            if (!clean) { FormatProbeCrash.AssertUncommittedImages(root); }
            var before = FormatProbeCrash.Snapshot(root);
            // Act / Assert: repeat after disposal so a refusal cannot silently scrub/checkpoint.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                await using (var engine = DocumentDatabaseEngine.Create("format-order", new() { RootPath = root }))
                {
                    var failure = await Should.ThrowAsync<DatabaseException>(async () =>
                        await engine.OpenDatabaseAsync("probe", CancellationToken.None));
                    failure.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe("CD06105");
                    failure.Message.ShouldNotContain("CK06101", Case.Sensitive);
                    failure.Message.ShouldContain($"Document catalog kind 4 format: found {format}, supported 8", Case.Sensitive);
                }
                FormatProbeCrash.AssertUnchanged(root, before);
            }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }
    }
}
