using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Sql.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Sql.Orm.Tests;

public class SqlSaveFailureTests : IAsyncLifetime
{
    private const string people = """SELECT * FROM "Person" ORDER BY "Id" """;

    private SqlTestDatabase _database = null!;

    public async Task InitializeAsync()
        => _database = await SqlTestDatabase.CreateAsync(ShopContext.Script, ShopContext.Rows, CrewContext.Script, CrewContext.Rows, PersonContext.Script);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should store nothing, and save everything at the next attempt")]
    public async Task SaveChangesAsync_AfterAFailure_SavesEverything()
    {
        await using CrewContext crews = CreateCrews();
        MemberEntity ann = (await crews.Members.FindAsync([1]))!;
        ann.Name = "Anna";
        CrewEntity twin = new() { Id = 3, Name = "Red", Members = [new MemberEntity { Id = 4, Name = "Dan" }] };
        crews.Crews.Add(twin);
        crews.Badges.Remove((await crews.Badges.FindAsync(["X0"]))!);

        OrmException error = await FailAsync(crews, OrmErrorCode.AlreadyExists);

        error.Message.ShouldBe("CrewEntity cannot be saved, because its key, or another value that only one row can have, is taken.");
        error.InnerException.ShouldBeOfType<SqlClientException>().Diagnostics[0].Code.ShouldBe("CS03037");
        (await _database.ExecuteAsync("""SELECT "Name" FROM "Member" WHERE "Id" = 1""")).ShouldBe(["Ann"]);
        (await _database.ExecuteAsync("""SELECT COUNT(*) FROM "Badge" """)).ShouldBe(["3"]);
        twin.Members![0].CrewId.ShouldBe(0, "a failed save changes no entity");

        twin.Name = "Green";
        (await crews.SaveChangesAsync()).ShouldBe(4);

        (await _database.ExecuteAsync("""SELECT "Name", "CrewId" FROM "Member" ORDER BY "Id" """)).ShouldBe(["Anna, 1", "Ben, 1", "Cleo, 2", "Dan, 3"]);
        (await _database.ExecuteAsync("""SELECT COUNT(*) FROM "Badge" """)).ShouldBe(["2"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should find a taken key without the database when it knows the entity")]
    public async Task SaveChangesAsync_KeyOfALoadedEntity_FailsBeforeSending()
    {
        await using PersonContext context = new(_database.Client);
        await context.People.ToListAsync();
        context.People.Add(new PersonEntity { Id = 1, Name = "Another", PasswordHash = "" });
        _database.Statements.Clear();

        (await FailAsync(context, OrmErrorCode.AlreadyExists)).InnerException.ShouldBeNull();

        _database.Statements.ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell that a row is gone")]
    public async Task SaveChangesAsync_DeletedRow_ReportsNotFound()
    {
        await using PersonContext context = new(_database.Client);
        List<PersonEntity> both = await context.People.OrderBy(p => p.Id).ToListAsync();
        await _database.ExecuteAsync("""DELETE FROM "Person" WHERE "Id" = 2""");
        both[0].City = "Paris";
        both[1].City = "Rome";

        (await FailAsync(context, OrmErrorCode.NotFound)).Message.ShouldBe("PersonEntity cannot be saved, because its row is not in the database any more.");

        (await _database.ExecuteAsync(people)).ShouldBe(["1, Ada, London, abc"]);
        context.People.Remove(both[1]);
        await FailAsync(context, OrmErrorCode.NotFound);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell which side of a foreign key is wrong")]
    public async Task SaveChangesAsync_ForeignKey_ReportsTheSide()
    {
        await using ShopContext shop = new(_database.Client);
        shop.Customers.Remove((await shop.Customers.FindAsync([new CustomerId(1)]))!);

        (await FailAsync(shop, OrmErrorCode.StillReferenced)).Message.ShouldBe(
            "CustomerEntity cannot be removed, because other rows refer to it. Remove them as well, or let the database decide what happens to them.");

        await using CrewContext crews = CreateCrews();
        MemberEntity member = new() { Id = 9, Name = "Nobody", CrewId = 99 };
        crews.Members.Add(member);
        (await FailAsync(crews, OrmErrorCode.ReferenceNotFound)).Message.ShouldBe("MemberEntity cannot be saved, because it refers to a row that is not in the database.");
        member.CrewId = 1;
        (await crews.SaveChangesAsync()).ShouldBe(1);
        member.CrewId = 99;
        await FailAsync(crews, OrmErrorCode.ReferenceNotFound);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell that the database checked the changes at the end")]
    public async Task SaveChangesAsync_DeferredForeignKey_ReportsTheEnd()
    {
        await _database.ExecuteAsync("CREATE TABLE \"Setting\" (\"Id\" INT PRIMARY KEY REFERENCES \"Crew\" (\"Id\") DEFERRABLE INITIALLY DEFERRED, \"Value\" TEXT)");
        await using SettingContext context = new(_database.Client);
        context.Settings.Add(new SettingEntity { Id = 1 });
        await context.SaveChangesAsync();
        context.Settings.Add(new SettingEntity { Id = 99 });
        (await FailAsync(context, OrmErrorCode.ReferenceNotFound)).Message.ShouldBe("SettingEntity cannot be saved, because it refers to a row that is not in the database.");
        context.Settings.Remove((await context.Settings.FindAsync([1]))!);

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe("The database refused the changes at the end of the save. The inner exception has its answer.");
        error.InnerException.ShouldBeOfType<SqlClientException>().Diagnostics[0].Code.ShouldBe("CS03039");
        (await _database.ExecuteAsync("SELECT \"Id\" FROM \"Setting\"")).ShouldBe(["1"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell that a value is missing")]
    public async Task SaveChangesAsync_MissingValue_NamesTheProperty()
    {
        await using CrewContext crews = CreateCrews();
        crews.Crews.Add(new CrewEntity { Id = 3, Name = null! });
        (await FailAsync(crews, OrmErrorCode.ValueMissing)).Message.ShouldBe("CrewEntity.Name needs a value and has none.");
        await using CrewContext others = CreateCrews();
        others.Badges.Add(new BadgeEntity { Code = null! });
        (await FailAsync(others, OrmErrorCode.ValueMissing)).Message.ShouldBe("The key of BadgeEntity has no value.");

        await using PersonContext context = new(_database.Client);
        context.People.Add(new PersonEntity { Id = 3, Name = "Alan" });
        OrmException error = await FailAsync(context, OrmErrorCode.ValueMissing);
        error.Message.ShouldBe("PersonEntity cannot be saved, because a column has no value and needs one.");
        error.InnerException.ShouldBeOfType<SqlClientException>();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should give the answer of the database when it has no code of its own")]
    public async Task SaveChangesAsync_TextTooLong_HasTheInnerException()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        ada.City = new string('x', 100);

        OrmException error = await FailAsync(context, OrmErrorCode.Unknown);

        error.Message.ShouldBe("PersonEntity cannot be saved. The inner exception has the answer of the database.");
        error.InnerException.ShouldBeOfType<SqlClientException>().Diagnostics[0].Code.ShouldBe("CS02012");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should tell that the database cannot be reached")]
    public async Task SaveChangesAsync_StoppedServer_ReportsUnavailable()
    {
        await using PersonContext context = new(_database.Client);
        context.People.Remove((await context.People.FindAsync([1]))!);
        await _database.StopAsync();

        OrmException error = await FailAsync(context, OrmErrorCode.Unavailable);

        error.Message.ShouldBe("The database cannot be reached, so nothing was saved. The inner exception has the reason.");
        await FailAsync(context, OrmErrorCode.Unavailable);
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Failed save: Should only claim an outcome that it knows when the connection breaks")]
    [InlineData(1, "DELETE", OrmErrorCode.OutcomeUnknown)]
    [InlineData(2, "COMMIT", OrmErrorCode.OutcomeUnknown)]
    [InlineData(2, "INSERT", OrmErrorCode.Unavailable)]
    [InlineData(2, "BEGIN", OrmErrorCode.Unavailable)]
    public async Task SaveChangesAsync_BrokenConnection_ReportsWhatIsKnown(int changes, string statement, OrmErrorCode code)
    {
        await using PersonContext context = new(_database.Client);
        context.People.Remove((await context.People.FindAsync([1]))!);
        if (changes == 2)
        {
            context.People.Add(new PersonEntity { Id = 3, Name = "Alan", PasswordHash = "" });
        }

        _database.Sending = text =>
        {
            if (text.StartsWith(statement, StringComparison.Ordinal))
            {
                _database.Sending = null;
                _database.Break();
            }
        };

        (await FailAsync(context, code)).Message.ShouldBe(code == OrmErrorCode.OutcomeUnknown
            ? "The connection was lost before the database confirmed the save, so the changes may or may not be stored."
            : "The database cannot be reached, so nothing was saved. The inner exception has the reason.");
        (await context.SaveChangesAsync()).ShouldBe(changes, "the changes are still noted");
    }

    [Theory(DisplayName = "Cohesion Test [Orm.Sql] - Conflict: Should repeat a save after another one changed the same row")]
    [InlineData(4)]
    [InlineData(5)]
    public async Task SaveChangesAsync_Conflicts_TriesFiveTimes(int conflicts)
    {
        await using PersonContext context = new(_database.Client);
        List<PersonEntity> both = await context.People.OrderBy(p => p.Id).ToListAsync();
        both[0].City = "Paris";
        both[1].City = "Rome";
        int attempts = 0;
        _database.Sending = text =>
        {
            // Another connection holds the second row, and commits while the save waits for it.
            if (text == "BEGIN" && attempts++ < conflicts)
            {
                Task.Run(() => HoldAsync("""UPDATE "Person" SET "Name" = 'Rival' WHERE "Id" = 2""")).Wait();
            }
        };

        if (conflicts < 5)
        {
            (await context.SaveChangesAsync()).ShouldBe(2);
            (await _database.ExecuteAsync(people)).ShouldBe(["1, Ada, Paris, abc", "2, Rival, Rome, def"]);
        }
        else
        {
            (await FailAsync(context, OrmErrorCode.Conflict)).Message.ShouldBe(
                "Other changes to the same rows came in between at every attempt, so nothing was saved. Another save can succeed.");
            (await _database.ExecuteAsync(people)).ShouldBe(["1, Ada, London, abc", "2, Rival, NULL, def"]);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Cancelled save: Should store nothing and save everything later")]
    public async Task SaveChangesAsync_Cancelled_KeepsTheChanges()
    {
        await using PersonContext context = new(_database.Client);
        context.People.Remove((await context.People.FindAsync([1]))!);
        context.People.Add(new PersonEntity { Id = 3, Name = "Alan", PasswordHash = "" });
        using CancellationTokenSource early = new();
        await early.CancelAsync();
        _database.Statements.Clear();
        await Should.ThrowAsync<OperationCanceledException>(async () => await context.SaveChangesAsync(early.Token));
        _database.Statements.ShouldBeEmpty();
        using CancellationTokenSource late = new();
        _database.Sending = text =>
        {
            if (text.StartsWith("INSERT", StringComparison.Ordinal))
            {
                late.Cancel();
            }
        };

        await Should.ThrowAsync<OperationCanceledException>(async () => await context.SaveChangesAsync(late.Token));

        _database.Sending = null;
        (await _database.ExecuteAsync(people)).ShouldBe(["1, Ada, London, abc", "2, Grace, NULL, def"]);
        (await context.SaveChangesAsync()).ShouldBe(2);
        (await _database.ExecuteAsync(people)).ShouldBe(["2, Grace, NULL, def", "3, Alan, NULL, "]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should have the context for itself")]
    public async Task SaveChangesAsync_WhileItRuns_RefusesOthers()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        ada.City = "Paris";
        List<Exception?> errors = [];
        _database.Sending = _ =>
        {
            _database.Sending = null;
            errors.Add(Record.Exception(() => context.People.Add(new PersonEntity { Id = 7 })));
            errors.Add(Record.Exception(() => context.People.Update(new PersonEntity { Id = 7 })));
            errors.Add(Record.Exception(() => context.People.Remove(ada)));
            errors.Add(Record.Exception(() => context.SaveChangesAsync().AsTask().GetAwaiter().GetResult()));
            errors.Add(Record.Exception(() => context.People.ToListAsync().AsTask().GetAwaiter().GetResult()));
        };

        (await context.SaveChangesAsync()).ShouldBe(1);

        errors.Select(error => error?.Message).Distinct().ShouldBe(["This context is saving. Wait for the end of it before using the context again."]);
        errors.Count.ShouldBe(5);
        (await context.People.ToListAsync()).Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Sql] - Save: Should wait for the queries of its context")]
    public async Task SaveChangesAsync_WhileAQueryRuns_Throws()
    {
        await using PersonContext context = new(_database.Client);
        PersonEntity ada = (await context.People.FindAsync([1]))!;
        ada.City = "Paris";
        Exception? error = null;
        _database.Sending = _ =>
        {
            _database.Sending = null;
            error = Record.Exception(() => context.SaveChangesAsync().AsTask().GetAwaiter().GetResult());
        };

        await context.People.ToListAsync();

        error.ShouldBeOfType<InvalidOperationException>().Message.ShouldBe("This context is running a query. Wait for the end of it before saving.");
        (await context.SaveChangesAsync()).ShouldBe(1);
    }

    private CrewContext CreateCrews() => new(_database.Client);

    private static async Task<OrmException> FailAsync(IOrmContext context, OrmErrorCode code)
    {
        OrmException error = await Should.ThrowAsync<OrmException>(async () => await context.SaveChangesAsync());
        error.Code.ShouldBe(code, error.ToString());
        return error;
    }

    // Changes a row, and commits a moment later.
    private async Task HoldAsync(string statement)
    {
        SqlConnection connection = await _database.Client.ConnectAsync();
        await connection.ExecuteAsync("BEGIN TRANSACTION");
        await connection.ExecuteAsync(statement);
        _ = Task.Run(async () =>
        {
            await Task.Delay(60);
            await connection.ExecuteAsync("COMMIT");
            await connection.DisposeAsync();
        });
    }
}
