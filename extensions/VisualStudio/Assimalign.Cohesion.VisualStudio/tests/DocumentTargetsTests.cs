using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.RpcContracts.Documents;
using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide;
using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Checks the lifetime of query targets and the instructions returned to the host.
/// </summary>
public sealed class DocumentTargetsTests
{
    /// <summary>Binding notifications keep escaped file URIs and follow document lifetime in order.</summary>
    /// <returns>The notification check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Targets: Should notify the host on bind, rename, close and clear")]
    public async Task Remember_WithDocumentEvents_ShouldNotifyUsingEscapedUrisAsync()
    {
        // Arrange
        using var targets = new DocumentTargets();
        var before = new Uri(Path.Combine(Path.GetTempPath(), "before #1.csql"));
        var after = new Uri(Path.Combine(Path.GetTempPath(), "after %.cgql"));
        var events = new List<RpcRequest>();
        targets.Changed += events.Add;

        // Act
        targets.Remember(before, "db", new("sql", "target"));
        await targets.RenamedAsync(new RenamedDocumentEventArgs(after, before), CancellationToken.None);
        await targets.ClosedAsync(new DocumentEventArgs(after), CancellationToken.None);
        targets.Remember(before, "db", new("sql", "next"));
        targets.Clear();

        // Assert
        events.Select(item => item.Method).ShouldBe(["cohesion/document/bind", "cohesion/document/unbind",
            "cohesion/document/bind", "cohesion/document/unbind", "cohesion/document/bind", "cohesion/document/unbind"]);
        events.Select(item => item.Params.GetProperty("uri").GetString()).ShouldBe([before.AbsoluteUri, before.AbsoluteUri,
            after.AbsoluteUri, after.AbsoluteUri, before.AbsoluteUri, before.AbsoluteUri]);
        events[2].Params.Deserialize(IdeJsonContext.Default.DocumentBind).ShouldBe(new DocumentBind(after.AbsoluteUri, "db", "sql", "target"));
        events[0].Params.GetProperty("uri").GetString().ShouldNotBeNull().ShouldContain("%20%231");
        events[5].Params.Deserialize(IdeJsonContext.Default.DocumentUnbind).ShouldBe(new DocumentUnbind(before.AbsoluteUri));
    }

    /// <summary>
    /// Save As keeps the original target, while closing and reopening the path loses it.
    /// </summary>
    /// <returns>The document event check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Rename: Should preserve identity only until close")]
    public async Task Rename_WithDifferentExtension_ShouldKeepTargetUntilCloseAsync()
    {
        // Arrange
        using var targets = new DocumentTargets(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var original = new Uri(Path.Combine(Path.GetTempPath(), "original.coql"));
        var renamed = new Uri(Path.Combine(Path.GetTempPath(), "renamed.csql"));
        targets.Remember(original, "example", new OpenDocumentView("oql", "orders"));
        var first = targets.Find(original).ShouldNotBeNull();
        var other = new Uri(Path.Combine(Path.GetTempPath(), "other.coql"));
        targets.Remember(other, "example", new OpenDocumentView("oql", "orders"));

        // Act
        await targets.RenamedAsync(new RenamedDocumentEventArgs(moniker: renamed, oldMoniker: original), CancellationToken.None);
        QueryTarget? afterRename = targets.Find(renamed);
        Uri? location = targets.FindDocument(first);
        await targets.ClosedAsync(new DocumentEventArgs(renamed), CancellationToken.None);

        // Assert
        targets.Find(original).ShouldBeNull();
        afterRename.ShouldBe(new QueryTarget("example", "oql", "orders"));
        location.ShouldBe(renamed);
        targets.FindDocument(first).ShouldBeNull();
        targets.Find(renamed).ShouldBeNull();
    }

    /// <summary>
    /// Selection offsets refer to UTF-16 code units in the entire unmodified editor buffer.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - CreateRequest: Should preserve UTF-16 offsets and line endings")]
    public void CreateRequest_WithSelection_ShouldRetainFullTextAndTarget()
    {
        // Arrange
        using var targets = new DocumentTargets(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")));
        var query = new Uri(Path.Combine(Path.GetTempPath(), "query.csql"));
        targets.Remember(query, "database", new OpenDocumentView("sql", "db:original"));
        const string text = "-- 😀\r\nSELECT 42";

        // Act
        QueryTarget target = targets.Find(query).ShouldNotBeNull();
        QueryRequest selected = target.CreateRequest(text, 7, text.Length);
        QueryRequest caret = target.CreateRequest(text, 7, 7);
        targets.Clear();

        // Assert
        selected.ShouldBe(new QueryRequest("sql", text, "db:original", 7, 16));
        caret.ShouldBe(new QueryRequest("sql", text, "db:original", 7, 7));
        targets.Find(query).ShouldBeNull();
    }

    /// <summary>
    /// The file suffix for each registered language enables the command only on Cohesion documents.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - NewPath: Should number query files and restrict Run Query")]
    public void NewPath_WithQueryLanguages_ShouldNumberFilesAndLimitActivation()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var targets = new DocumentTargets(root.FullName);

            // Act
            string sql = targets.NewPath("sql", "sample");
            string oql = targets.NewPath("oql", "sample");
            string gql = targets.NewPath("gql", "sample");
            string http = targets.NewPath("http", "orders");
            string unknown = targets.NewPath("../outside", "../outside");

            // Assert
            Path.GetFileName(sql).ShouldBe("sample 1.csql");
            Path.GetFileName(oql).ShouldBe("sample 2.coql");
            Path.GetFileName(http).ShouldBe("orders 4.chttp");
            Path.GetFileName(gql).ShouldBe("sample 3.cgql");
            Directory.GetParent(sql)!.Parent!.FullName.ShouldBe(root.FullName);
            Path.GetDirectoryName(unknown).ShouldBe(Path.GetDirectoryName(sql));
            Path.GetExtension(unknown).ShouldBe(".txt");
            foreach (string path in new[] { sql, oql, gql, http, "SAMPLE.CSQL" })
            {
                Regex.IsMatch(path, QueryDocumentTypes.FileNamePattern).ShouldBeTrue();
            }
            foreach (string path in new[] { unknown, "sample.sql", "sample.csql.bak", "csql" })
            {
                Regex.IsMatch(path, QueryDocumentTypes.FileNamePattern).ShouldBeFalse();
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// Shutdown removes only this session's empty scratch documents, including closed queries.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Dispose: Should keep saved queries and remove empty files")]
    public void Dispose_WithSavedAndEmptyFiles_ShouldOnlyRemoveEmptyScratchFiles()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var targets = new DocumentTargets(root.FullName);
            string empty = targets.NewPath("sql", "sample");
            string saved = targets.NewPath("sql", "sample");
            File.WriteAllText(empty, string.Empty);
            File.WriteAllText(saved, "SELECT 42");

            // Act
            targets.Clear();
            targets.Dispose();

            // Assert
            File.Exists(empty).ShouldBeFalse();
            File.ReadAllText(saved).ShouldBe("SELECT 42");
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// A second window can clean expired sessions without removing another window's queries.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Startup: Should remove only expired inactive query sessions")]
    public void Startup_WithMultipleSessions_ShouldPreserveActiveRecentAndUnrelatedFolders()
    {
        // Arrange
        var root = Directory.CreateTempSubdirectory();
        try
        {
            using var active = new DocumentTargets(root.FullName);
            string open = active.NewPath("sql", "sample");
            File.WriteAllText(open, "SELECT 42");
            var expired = root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
            File.WriteAllText(Path.Combine(expired.FullName, "sample 1.csql"), "SELECT 1");
            var recent = root.CreateSubdirectory(Guid.NewGuid().ToString("N"));
            var unrelated = root.CreateSubdirectory("Other");
            DateTime old = DateTime.UtcNow.AddDays(-8);
            Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(open)!, old);
            expired.LastWriteTimeUtc = old;
            unrelated.LastWriteTimeUtc = old;

            // Act
            using var next = new DocumentTargets(root.FullName);
            string path = next.NewPath("sql", "sample");

            // Assert
            Path.GetDirectoryName(path).ShouldNotBe(Path.GetDirectoryName(open));
            File.ReadAllText(open).ShouldBe("SELECT 42");
            Directory.Exists(expired.FullName).ShouldBeFalse();
            Directory.Exists(recent.FullName).ShouldBeTrue();
            Directory.Exists(unrelated.FullName).ShouldBeTrue();
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>
    /// The picker response preserves the tool's fields and uses the advertised continuation command.
    /// </summary>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - WithPath: Should preserve transfer fields and original panel")]
    public void WithPath_WithTransferInstruction_ShouldPreserveArgumentsAndTarget()
    {
        // Arrange
        var command = new ToolCommand("tool", "form",
            JsonElement.Parse("""{"overwrite":false,"name":"a","path":"old"}"""), "container", "panel");
        const string path = @"C:\data\chosen file";

        // Act
        ToolCommand retry = ShellSession.WithPath(command, "transfer", path);

        // Assert
        retry.ToolId.ShouldBe(command.ToolId);
        retry.NodeId.ShouldBe(command.NodeId);
        retry.PanelId.ShouldBe(command.PanelId);
        retry.CommandId.ShouldBe((ToolActionId)"transfer");
        retry.Arguments.GetProperty("overwrite").GetBoolean().ShouldBeFalse();
        retry.Arguments.GetProperty("name").GetString().ShouldBe("a");
        retry.Arguments.GetProperty("path").GetString().ShouldBe(path);
        command.Arguments.GetProperty("path").GetString().ShouldBe("old");
    }
}
