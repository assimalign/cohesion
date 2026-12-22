using System.IO;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Storage.Tests.TestObjects;

namespace Assimalign.Cohesion.Database.KeyValuePair.Tests;

/// <summary>
/// Checks cold opens from a separate process while the test owns the primary file.
/// </summary>
public sealed class KeyValueHeldDataFileTests
{
    /// <summary>
    /// Compare the listing and all file contents before and after the child exits.
    /// </summary>
    /// <param name="declared">Whether the application declares the database at startup.</param>
    /// <param name="missingCatalog">Whether the directory has lost its catalog set.</param>
    /// <param name="code">The diagnostic for this entry point and layout.</param>
    /// <returns>The asynchronous test.</returns>
    [Theory(DisplayName = "Cohesion Test [Database.KeyValuePair] - Ordinary and declared opens preserve every file when another process holds the data file")]
    [InlineData(false, false, "CV06105")]
    [InlineData(false, true, "CV06106")]
    [InlineData(true, false, "CK06008")]
    [InlineData(true, true, "CK06008")]
    public async Task OpenDatabaseAsync_DataFileHeldByAnotherProcess_ShouldRefuseWithoutChangesAsync(bool declared, bool missingCatalog, string code)
    {
        // Arrange
        string root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            await using (var engine = KeyValueDatabaseEngine.Create("seed", new() { RootPath = root }))
            {
                await engine.CreateDatabaseAsync("sales", CancellationToken.None);
            }
            if (missingCatalog)
            {
                foreach (string path in Directory.GetFiles(Path.Combine(root, "sales"), "catalog.*")) { File.Delete(path); }
            }
            var before = FormatProbeCrash.Snapshot(root);

            // Act
            string result = await FormatProbeCrash.OpenWithHeldDataAsync(root, "keyvalue", declared);

            // Assert
            result.ShouldBe($"REFUSED {code}");
            FormatProbeCrash.AssertUnchanged(root, before);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
