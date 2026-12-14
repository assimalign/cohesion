using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Ide;
using Assimalign.Cohesion.VisualStudio.Internal;

namespace Assimalign.Cohesion.VisualStudio.Tests;

/// <summary>
/// Verifies shell behavior using only tool descriptors, nodes and notifications.
/// </summary>
public sealed class TreeModelTests
{
    /// <summary>
    /// Toolbar and default actions must preserve the chosen node and the host's routing flags.
    /// </summary>
    /// <returns>The action routing test.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Initialize: Should render the advertised tree and route its actions")]
    public async Task Initialize_WithRootActions_ShouldKeepOrderAndRouteByNodeAsync()
    {
        // Arrange
        var refresh = new ToolAction("scan", "Refresh", "refresh", InvokesCommand: true);
        var open = new ToolAction("add", "Add", "connection", IsDefault: true);
        ToolNode[] roots =
        [
            new("one", "Running locally", "local", true, "group", [refresh]),
            new("two", "Connections", "new-icon", true, "folder", [open], "Manual",
                [new("Owner", "Adhoc"), new("Definition", "SELECT *\nFROM dbo.orders")]),
        ];
        var calls = new List<(string Tool, string Node, ToolAction Action)>();
        TreeModel tree = CreateModel(_ => Task.FromResult<IReadOnlyList<ToolNode>>(roots),
            (tool, id, action) => calls.Add((tool, id.Value, action)));

        // Act
        await tree.InitializeAsync([new("tool", "Database", "database")], CancellationToken.None);
        await tree.RootActions[0].Command.ExecuteAsync(null, null!, CancellationToken.None);
        await tree.Roots[1].DefaultAction!.ExecuteAsync(null, null!, CancellationToken.None);

        // Assert
        tree.SelectedTool!.Title.ShouldBe("Database");
        tree.Roots.Select(node => node.Label).ShouldBe(["Running locally", "Connections"]);
        tree.Roots[1].Description.ShouldBe("Manual");
        tree.Roots[1].Details.ShouldBe([new TreeProperty("Name", "Connections"), new("Type", "folder"),
            new("Owner", "Adhoc"), new("Definition", "SELECT *\nFROM dbo.orders")]);
        tree.Roots[1].Icon.ShouldBe("new-icon");
        tree.Roots[0].DefaultAction.ShouldBeNull();
        tree.RootActions[1].ShouldBeSameAs(tree.Roots[1].Actions.Single());
        calls.ShouldBe([("tool", "one", refresh), ("tool", "two", open)]);
    }

    /// <summary>
    /// A previously empty branch must repopulate on a change even with no remaining expander.
    /// </summary>
    /// <returns>The lazy loading test.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Expand: Should cache until a matching branch changes")]
    public async Task Expand_WithEmptyChildren_ShouldCacheUntilMatchingChangeAsync()
    {
        // Arrange
        int reads = 0;
        TreeModel tree = CreateModel(request => Task.FromResult<IReadOnlyList<ToolNode>>(request.Parent is null
            ? [new("folder", "Folder", "folder", true, "group", [])]
            : ++reads == 1 ? [] : [new("child", "Added", "info", false, "item", [])]));
        await tree.InitializeAsync([new("tool", "Tool", "database")], CancellationToken.None);
        var folder = tree.Roots.Single();

        // Act
        await tree.RefreshAsync(new("tool", "folder"), CancellationToken.None);
        folder.Expanded = true;
        folder.Expanded = false;
        folder.Expanded = true;
        await tree.RefreshAsync(new("other", "folder"), CancellationToken.None);
        await tree.RefreshAsync(new("tool", "missing"), CancellationToken.None);

        // Assert
        reads.ShouldBe(1);
        folder.Children.ShouldBeEmpty();
        await tree.RefreshAsync(new("tool", "folder"), CancellationToken.None);
        reads.ShouldBe(2);
        folder.Children.Single().Label.ShouldBe("Added");
        tree.GetLabel("tool", "child").ShouldBe("Added");
        tree.GetLabel("other", "child").ShouldBeNull();
    }

    /// <summary>Reopening a reloadable branch updates its children and its own details.</summary>
    /// <returns>The expansion check.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Expand: Should update a reloadable branch after reopening")]
    public async Task Expand_WithReloadableChildren_ShouldRefreshOnReopenAsync()
    {
        // Arrange
        int reads = 0;
        var descriptor = new ToolNode("fields", "Fields", "folder", true, "fields", [], ReloadOnExpand: true);
        TreeModel tree = CreateModel(_ => Task.FromResult<IReadOnlyList<ToolNode>>([descriptor]), branch: request =>
        {
            request.Parent.ShouldBe(descriptor.Id);
            var updated = descriptor with { Description = reads.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Properties = [new("Sampled documents", "1")] };
            return Task.FromResult(new TreeBranch(++reads == 1 ? [] : [new("field", "city", "column", false, "field", [])], updated));
        });
        await tree.InitializeAsync([new("tool", "Tool", "database")], CancellationToken.None);
        var folder = tree.Roots.Single();

        // Act and assert
        folder.Expanded = true;
        folder.Description.ShouldBe("0");
        folder.Children.Single().Id.ShouldBeNull();
        folder.Expanded = false;
        folder.Expanded = true;
        reads.ShouldBe(2);
        folder.Description.ShouldBe("1");
        folder.Details.Last().ShouldBe(new("Sampled documents", "1"));
        folder.Children.Single().Label.ShouldBe("city");
    }

    /// <summary>
    /// Cancelling a refresh must retain both cached data and the subscription to later changes.
    /// </summary>
    /// <returns>The cancellation recovery test.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Refresh: Should recover from cancellation")]
    public async Task Refresh_WithCancelledRead_ShouldAcceptNextChangeAsync()
    {
        // Arrange
        int reads = 0;
        TreeModel tree = CreateModel(_ => Task.FromResult<IReadOnlyList<ToolNode>>(
            [new("node", $"Read {++reads}", "folder", true, "group", [])]));
        await tree.InitializeAsync([new("tool", "Tool", "database")], CancellationToken.None);
        var change = new TreeChanged("tool", null);

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() => tree.RefreshAsync(change, new CancellationToken(true)));
        string cached = tree.Roots.Single().Label;
        await tree.RefreshAsync(change, CancellationToken.None);

        // Assert
        cached.ShouldBe("Read 1");
        tree.Roots.Single().Label.ShouldBe("Read 3");
    }

    /// <summary>
    /// A whole-tree change must update expanded descendants without fetching unopened branches.
    /// </summary>
    /// <returns>The path restoration test.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Refresh: Should restore only expanded paths")]
    public async Task Refresh_WithRootChange_ShouldRestoreOnlyExpandedPathsAsync()
    {
        // Arrange
        var reads = new List<string?>();
        TreeModel tree = CreateModel(request =>
        {
            string? parent = request.Parent?.Value;
            reads.Add(parent);
            return Task.FromResult<IReadOnlyList<ToolNode>>(parent switch
            {
                null => [new("first", "First", "local", true, "group", []), new("second", "Second", "folder", true, "group", [])],
                "first" => [new("inner", "Inner", "folder", true, "folder", [])],
                _ => [new("leaf", $"Read {reads.Count}", "table", false, "item", [])],
            });
        });
        await tree.InitializeAsync([new("tool", "Tool", "database")], CancellationToken.None);
        tree.Roots[0].Expanded = true;
        tree.Roots[0].Children.Single().Expanded = true;

        // Act
        await tree.RefreshAsync(new("tool", null), CancellationToken.None);

        // Assert
        reads.ShouldBe([null, "first", "inner", null, "first", "inner"]);
        tree.Roots[0].Expanded.ShouldBeTrue();
        tree.Roots[0].Children.Single().Expanded.ShouldBeTrue();
        tree.Roots[0].Children.Single().Children.Single().Label.ShouldBe("Read 6");
    }

    /// <summary>
    /// A delayed response must not overwrite a newer change to the same branch.
    /// </summary>
    /// <returns>The ordering test.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - Refresh: Should discard a superseded request")]
    public async Task Refresh_WithOutOfOrderReplies_ShouldKeepLatestTreeAsync()
    {
        // Arrange
        var pending = new TaskCompletionSource<IReadOnlyList<ToolNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        int reads = 0;
        TreeModel tree = CreateModel(_ => ++reads == 1
            ? pending.Task
            : Task.FromResult<IReadOnlyList<ToolNode>>([new("latest", "Latest", "folder", true, "group", [])]));

        // Act
        Task initial = tree.InitializeAsync([new("tool", "Tool", "database")], CancellationToken.None);
        await tree.RefreshAsync(new("tool", null), CancellationToken.None);
        pending.SetResult([]);
        await initial;

        // Assert
        tree.Roots.Single().Label.ShouldBe("Latest");
    }

    /// <summary>
    /// Commands from detached Remote UI proxies must not run after a restart of the same tool.
    /// </summary>
    /// <returns>The picker and stale command test.</returns>
    [Fact(DisplayName = "Cohesion Test [VisualStudio] - ChooseTool: Should isolate tools and host sessions")]
    public async Task ChooseTool_WithRestart_ShouldIgnoreDetachedCommandsAsync()
    {
        // Arrange
        int calls = 0;
        var tools = new ToolDescriptor[] { new("one", "One", "folder"), new("two", "Two", "folder") };
        TreeModel tree = CreateModel(request => Task.FromResult<IReadOnlyList<ToolNode>>(
            [new("same", request.ToolId, "folder", false, "group", [new("open", "Open", "info", true)])]),
            (_, _, _) => calls++);
        await tree.InitializeAsync(tools, CancellationToken.None);
        var detached = tree.Roots.Single().DefaultAction!;

        // Act
        await tree.InitializeAsync(tools, CancellationToken.None);
        await detached.ExecuteAsync(null, null!, CancellationToken.None);
        await tree.ChooseTool.ExecuteAsync(tree.Tools[1], null!, CancellationToken.None);

        // Assert
        calls.ShouldBe(0);
        tree.SelectedTool!.Title.ShouldBe("Two");
        tree.Roots.Single().Label.ShouldBe("two");
    }

    private static TreeModel CreateModel(Func<TreeChildren, Task<IReadOnlyList<ToolNode>>> children,
        Action<string, ToolNodeId, ToolAction>? invoke = null, Func<TreeChildren, Task<TreeBranch>>? branch = null)
        => new((request, _) => children(request),
            (tool, id, action, _) =>
            {
                invoke?.Invoke(tool, id, action);
                return Task.CompletedTask;
            },
            _ => Task.CompletedTask, () => { }, (run, token) => run(token),
            async (request, _) => branch is null ? new(await children(request)) : await branch(request));
}
