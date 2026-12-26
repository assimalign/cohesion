using System;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

// Deviates from the repo RootNamespace rule per design decision: database tests share the same expectations.
namespace Assimalign.Cohesion.Orm.Tests.Shop;

/// <summary>
/// Saves entities that count their changes. The class with the tests of a database derives from it.
/// </summary>
/// <typeparam name="TData">The database.</typeparam>
public abstract class SaveVersionTests<TData> : SaveTestBase<TData> where TData : PersonData, new()
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should not overwrite what another save changed in the meantime")]
    public async Task SaveChangesAsync_ChangedByAnother_ReportsOutdated()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        draft.Text = "Mine";
        await ChangeAsync(1, other => other.Title = "Theirs");

        (await FailAsync(context, OrmErrorCode.Outdated)).Message.ShouldMatch(
            "^DraftEntity cannot be saved, because its .+ changed after this version of it was read. Read it again before saving.$");

        (await Data.ReadDraftsAsync()).ShouldBe(["1 Theirs: nothing (version 4)", "2 Second: nothing (version 1)"]);
        (draft.Title, draft.Text, draft.Version).ShouldBe(("First", "Mine", 3), "a failed save changes nothing");
        await FailAsync(context, OrmErrorCode.Outdated);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should count each saved change of an entity")]
    public async Task SaveChangesAsync_NewAndChanged_CountsTheChanges()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = new() { Id = 5, Title = "New", Version = 77 };
        context.Drafts.Add(draft);

        (await context.SaveChangesAsync()).ShouldBe(1);
        draft.Version.ShouldBe(1);
        draft.Text = "Text";
        (await context.SaveChangesAsync()).ShouldBe(1);
        draft.Version.ShouldBe(2);
        draft.Text = null;
        (await context.SaveChangesAsync()).ShouldBe(1);

        draft.Version.ShouldBe(3);
        (await Data.ReadDraftsAsync()).Last().ShouldBe("5 New: nothing (version 3)");
        Data.Statements.Clear();
        (await context.SaveChangesAsync()).ShouldBe(0, "nothing changed");
        Data.Statements.ShouldBeEmpty();
        draft.Version.ShouldBe(3);
    }

    [Theory(DisplayName = "Cohesion Test [Orm] - Version: Should compare the version that an entity has from the client")]
    [InlineData(3, true)]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(0, false)]
    public async Task SaveChangesAsync_NotedUpdate_ComparesItsVersion(int version, bool isCurrent)
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = new() { Id = 1, Title = "Changed", Text = "Text", Version = version };
        context.Drafts.Update(draft);

        if (isCurrent)
        {
            (await context.SaveChangesAsync()).ShouldBe(1);
            draft.Version.ShouldBe(4);
            (await Data.ReadDraftsAsync())[0].ShouldBe("1 Changed: Text (version 4)");
        }
        else
        {
            await FailAsync(context, OrmErrorCode.Outdated);
            draft.Version.ShouldBe(version);
            (await Data.ReadDraftsAsync())[0].ShouldBe("1 First: nothing (version 3)");
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should compare the version that a loaded entity got from the client")]
    public async Task SaveChangesAsync_LoadedWithAnotherVersion_ReportsOutdated()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        (draft.Title, draft.Version) = ("Changed", 2);
        Data.Statements.Clear();

        await FailAsync(context, OrmErrorCode.Outdated);
        Data.Statements.ShouldBeEmpty("the loaded version already tells it");
        draft.Version = 3;
        (await context.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadDraftsAsync())[0].ShouldBe("1 Changed: nothing (version 4)");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should not mix the values of a loaded entity with those of a later version")]
    public async Task SaveChangesAsync_LoadedBeforeTheVersionOfTheClient_ReportsOutdated()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        await ChangeAsync(1, other => other.Title = "Theirs");

        // The client saw the title of the other save and wants the first one back, which looks like no change here.
        (draft.Title, draft.Text, draft.Version) = ("First", "Mine", 4);

        await FailAsync(context, OrmErrorCode.Outdated);
        (await Data.ReadDraftsAsync())[0].ShouldBe("1 Theirs: nothing (version 4)");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should give a loaded entity its version back when nothing else changed")]
    public async Task SaveChangesAsync_OnlyAnotherVersion_SavesNothing()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        draft.Version = 2;
        Data.Statements.Clear();

        (await context.SaveChangesAsync()).ShouldBe(0);

        Data.Statements.ShouldBeEmpty();
        draft.Version.ShouldBe(3);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should refuse an entity from a model that does not tell its version")]
    public async Task SaveChangesAsync_VersionNotSet_Throws()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity changed = new Draft { Id = 1, Title = "Changed" };
        context.Drafts.Update(changed);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.SaveChangesAsync())).Message.ShouldBe("The version of this DraftEntity is not known, "
            + "so nothing can tell whether another save changed it. Set Version to the one that was read, or load the DraftEntity first.");
        changed.Version = 3;
        (await context.SaveChangesAsync()).ShouldBe(1);

        await using IOrmContext other = Data.CreateDrafts();
        other.Drafts.Remove(new Draft { Id = 2 });
        await Should.ThrowAsync<InvalidOperationException>(async () => await other.SaveChangesAsync());
        (await Data.ReadDraftsAsync()).ShouldBe(["1 Changed: nothing (version 4)", "2 Second: nothing (version 1)"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should only remove the version that was read")]
    public async Task SaveChangesAsync_Removed_ComparesTheVersion()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
        await ChangeAsync(1, other => other.Text = "Theirs");
        context.Drafts.Remove(draft);
        await FailAsync(context, OrmErrorCode.Outdated);

        await using IOrmContext noted = Data.CreateDrafts();
        noted.Drafts.Remove(new DraftEntity { Id = 1, Version = 4 });
        (await noted.SaveChangesAsync()).ShouldBe(1);

        (await Data.ReadDraftsAsync()).ShouldBe(["2 Second: nothing (version 1)"]);
        await FailAsync(context, OrmErrorCode.NotFound);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should tell a removed entity from a changed one")]
    public async Task SaveChangesAsync_RemovedByAnother_ReportsNotFound()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity draft = (await context.Drafts.FindAsync([2]))!;
        await using IOrmContext other = Data.CreateDrafts();
        other.Drafts.Remove((await other.Drafts.FindAsync([2]))!);
        await other.SaveChangesAsync();
        draft.Text = "Mine";

        await FailAsync(context, OrmErrorCode.NotFound);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should store nothing of a save when one entity is outdated")]
    public async Task SaveChangesAsync_OneOfSeveralOutdated_StoresNothing()
    {
        await using IOrmContext context = Data.CreateDrafts();
        DraftEntity[] both = [(await context.Drafts.FindAsync([1]))!, (await context.Drafts.FindAsync([2]))!];
        both[0].Text = both[1].Text = "Mine";
        context.Drafts.Add(new DraftEntity { Id = 3, Title = "Third" });
        await ChangeAsync(2, other => other.Title = "Theirs");

        await FailAsync(context, OrmErrorCode.Outdated);

        (await Data.ReadDraftsAsync()).ShouldBe(["1 First: nothing (version 3)", "2 Theirs: nothing (version 2)"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should save an entity in the place of a removed one")]
    public async Task SaveChangesAsync_Replaced_StartsAgain()
    {
        await using IOrmContext context = Data.CreateDrafts();
        context.Drafts.Remove((await context.Drafts.FindAsync([1]))!);
        DraftEntity draft = new() { Id = 1, Title = "Another" };
        context.Drafts.Add(draft);

        await context.SaveChangesAsync();

        draft.Version.ShouldBe(1);
        (await Data.ReadDraftsAsync())[0].ShouldBe("1 Another: nothing (version 1)");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Version: Should lose no change of saves at the same time")]
    public async Task SaveChangesAsync_AtTheSameTime_LosesNoChange()
    {
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
        {
            for (int i = 0; i < 10; i++)
            {
                await CountAsync();
            }
        })));

        (await Data.ReadDraftsAsync())[0].ShouldBe("1 First: 40 (version 43)");

        async Task CountAsync()
        {
            while (true)
            {
                await using IOrmContext context = Data.CreateDrafts();
                DraftEntity draft = (await context.Drafts.FindAsync([1]))!;
                draft.Text = (int.Parse(draft.Text ?? "0", CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
                try
                {
                    await context.SaveChangesAsync();
                    return;
                }
                catch (OrmException error) when (error.Code is OrmErrorCode.Outdated or OrmErrorCode.Conflict)
                {
                    // Another one was faster, so this reads and counts again.
                }
            }
        }
    }

    private async Task ChangeAsync(int id, Action<DraftEntity> change)
    {
        await using IOrmContext context = Data.CreateDrafts();
        change((await context.Drafts.FindAsync([id]))!);
        await context.SaveChangesAsync();
    }
}
