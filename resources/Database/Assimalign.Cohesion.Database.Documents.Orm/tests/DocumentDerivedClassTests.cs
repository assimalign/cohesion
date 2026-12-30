using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentDerivedClassTests : IAsyncLifetime
{
    // No class of the model has the last two alerts.
    private const string documents = """
        {
            "inboxes": { "1": { "id": 1 }, "2": { "id": 2 }, "3": { "id": 3 } },
            "notifications": {
                "10": { "id": 10, "kind": "email", "address": "ada@example.org", "inboxId": "1" },
                "11": { "id": 11, "kind": "sms", "phone": "555-0100", "inboxId": "1" },
                "12": { "id": 12, "kind": "email", "inboxId": "2" },
                "13": { "id": 13, "kind": "push", "inboxId": "1" },
                "14": { "id": 14, "address": "alan@example.org", "inboxId": "2" }
            },
            "receipts": {
                "1": { "id": 1, "mailId": "10" },
                "2": { "id": 2, "mailId": "11" },
                "3": { "id": 3 }
            }
        }
        """;

    private DocumentTestDatabase _database = null!;

    public async Task InitializeAsync() => _database = await DocumentTestDatabase.CreateAsync(documents);

    public async Task DisposeAsync() => await _database.DisposeAsync();

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should create the class that each document names, and skip what the model does not have")]
    public async Task ToListAsync_BaseClass_CreatesTheClassOfEachDocument()
    {
        await using AlertContext context = new(_database.Client);

        List<AlertEntity> alerts = await context.Alerts.OrderBy(a => a.Id).ToListAsync();

        alerts.Select(Describe).ShouldBe(["10 MailAlertEntity ada@example.org", "11 TextAlertEntity 555-0100", "12 MailAlertEntity "]);
        alerts.Select(alert => alert.Kind).ShouldBe(["email", "sms", "email"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should only find the documents of the class")]
    public async Task ToListAsync_DerivedClass_FindsItsDocuments()
    {
        await using AlertContext context = new(_database.Client);

        (await context.Mails.OrderBy(m => m.Id).ToListAsync()).Select(mail => mail.Id).ShouldBe([10, 12]);
        (await context.Mails.Where(m => m.Address == null).ToListAsync()).ShouldHaveSingleItem().Id.ShouldBe(12);
        (await context.Texts.Where(t => t.Phone != null).Select(t => t.Id).ToListAsync()).ShouldBe([11]);
        (await context.Texts.Where(t => t.Id == 10).ToListAsync()).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should only count the documents of the class")]
    public async Task CountAsync_BaseOrDerivedClass_CountsItsDocuments()
    {
        await using AlertContext context = new(_database.Client);

        (await context.Alerts.CountAsync()).ShouldBe(3);
        (await context.Mails.CountAsync()).ShouldBe(2);
        (await context.Texts.AnyAsync()).ShouldBeTrue();
        (await context.Texts.Where(t => t.Id == 10).AnyAsync()).ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should not find a document of another class by its key")]
    public async Task FindAsync_DocumentOfAnotherClass_ReturnsNull()
    {
        await using AlertContext context = new(_database.Client);

        (await context.Texts.FindAsync([10])).ShouldBeNull("it is not loaded yet");
        AlertEntity? alert = await context.Alerts.FindAsync([10]);
        (await context.Texts.FindAsync([10])).ShouldBeNull("it is loaded");
        (await context.Mails.FindAsync([10])).ShouldBeSameAs(alert);
        (await context.Alerts.FindAsync([13])).ShouldBeNull("the model does not have its class");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should load a relationship to several classes")]
    public async Task Include_BaseClass_LoadsEveryClass()
    {
        await using AlertContext context = new(_database.Client);
        _database.Statements.Clear();

        List<InboxEntity> inboxes = await context.Inboxes.OrderBy(i => i.Id).Include(i => i.Alerts!.OrderByDescending(a => a.Id)).ToListAsync();

        inboxes.Select(inbox => string.Join(", ", inbox.Alerts!.Select(Describe))).ShouldBe(
            ["11 TextAlertEntity 555-0100, 10 MailAlertEntity ada@example.org", "12 MailAlertEntity ", ""]);
        inboxes[0].Alerts!.ShouldAllBe(alert => alert.Inbox == inboxes[0]);
        _database.Statements.Count.ShouldBe(1);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should filter and count by a relationship")]
    public async Task Where_Relationship_CountsTheClassesOfTheModel()
    {
        await using AlertContext context = new(_database.Client);

        (await context.Mails.Where(m => m.Inbox!.Id == 2).Select(m => m.Id).ToListAsync()).ShouldBe([12]);
        (await context.Inboxes.OrderBy(i => i.Id).Select(i => i.Alerts!.Count).ToListAsync()).ShouldBe([2, 1, 0]);
        (await context.Inboxes.Where(i => i.Alerts!.Any(a => a.Kind == "push")).ToListAsync()).ShouldBeEmpty();
        (await context.Texts.Where(t => t.Inbox!.Alerts!.Count == 2).Select(t => t.Id).ToListAsync()).ShouldBe([11]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should treat a reference to a document of another class as one to nothing")]
    public async Task Include_ReferenceToAnotherClass_IsNull()
    {
        await using AlertContext context = new(_database.Client);

        List<ReceiptEntity> receipts = await context.Receipts.OrderBy(r => r.Id).Include(r => r.Mail).ToListAsync();

        receipts.Select(receipt => receipt.Mail?.Id).ShouldBe([10, null, null]);
        (await context.Receipts.Where(r => r.Mail == null).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync()).ShouldBe([2, 3]);
        (await context.Receipts.OrderBy(r => r.Id).Select(r => r.Mail!.Kind).ToListAsync()).ShouldBe(["email", null, null]);
        (await context.Receipts.Where(r => r.Mail!.Address == null).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync()).ShouldBe([2, 3]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should point to the set of the class instead of a test for it")]
    public async Task Where_TestOfTheClass_Refuses()
    {
        await using AlertContext context = new(_database.Client);

        NotSupportedException error = await Should.ThrowAsync<NotSupportedException>(async () => await context.Alerts.Where(a => a is MailAlertEntity).ToListAsync());

        error.Message.ShouldBe("OQL cannot evaluate (entity Is MailAlertEntity). Load the entities first, and evaluate it on the results.");
        await Should.ThrowAsync<NotSupportedException>(async () => await context.Alerts.Where(a => ((MailAlertEntity)a).Address == null).ToListAsync());
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should keep unrelated classes in one collection apart")]
    public async Task ToListAsync_UnrelatedClassesInOneCollection_FindTheirOwn()
    {
        await _database.StoreAsync("""
            { "shop": { "1": { "id": 1, "kind": "order" }, "2": { "id": 2, "kind": "customer", "name": "Ada" }, "3": { "id": 3, "kind": "order" } } }
            """);
        await using CounterContext context = new(_database.Client);

        (await context.Set<ShopOrderEntity>().OrderBy(o => o.Id).ToListAsync()).ShouldBe([new ShopOrderEntity(1, "order"), new ShopOrderEntity(3, "order")]);
        (await context.Set<ShopCustomerEntity>().ToListAsync()).ShouldBe([new ShopCustomerEntity(2, "Ada")]);
        (await context.Set<ShopCustomerEntity>().FindAsync([1])).ShouldBeNull();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Derived classes: Should tell the classes apart by a property, which the base can have too")]
    public async Task ToListAsync_PropertyAsDiscriminator_CreatesTheClassOfEachDocument()
    {
        await _database.StoreAsync("""
            { "pets": { "1": { "id": 1, "kind": 0, "code": "rex" }, "2": { "id": 2, "kind": 1, "code": "tom", "lives": 9 }, "3": { "id": 3, "kind": 7, "code": "?" } } }
            """);
        await using PetContext context = new(_database.Client);

        List<PetEntity> pets = await context.Set<PetEntity>().OrderBy(p => p.Id).ToListAsync();

        pets.Select(pet => pet.GetType()).ShouldBe([typeof(PetEntity), typeof(CatEntity)]);
        ((CatEntity)pets[1]).Lives.ShouldBe(9);
        (await context.Set<CatEntity>().ToListAsync()).ShouldHaveSingleItem().ShouldBeSameAs(pets[1]);
        (await context.Set<PetEntity>().Where(p => p.Kind == PetKind.Dog).ToListAsync()).ShouldHaveSingleItem().ShouldBeSameAs(pets[0]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save derived classes: Should store what tells the class of each new entity, and give it to the entity")]
    public async Task SaveChangesAsync_NewEntities_StoresTheirClass()
    {
        await using AlertContext context = new(_database.Client);
        MailAlertEntity mail = new() { Id = 20, Address = "ada@example.org", Inbox = await context.Inboxes.FindAsync([1]) };
        TextAlertEntity text = new() { Id = 21, Kind = "email", Phone = "555-0199" };
        context.Alerts.Add(mail);
        context.Texts.Add(text);

        (await context.SaveChangesAsync()).ShouldBe(2);

        (await ReadAsync("notifications", 20)).ShouldBe("""{"id":20,"kind":"email","address":"ada@example.org","inboxId":"1"}""");
        (await ReadAsync("notifications", 21)).ShouldBe("""{"id":21,"kind":"sms","phone":"555-0199"}""");
        (mail.Kind, text.Kind).ShouldBe(("email", "sms"), "the class decides");
        await using AlertContext other = new(_database.Client);
        (await other.Alerts.Where(a => a.Id >= 20).OrderBy(a => a.Id).ToListAsync()).Select(Describe)
            .ShouldBe(["20 MailAlertEntity ada@example.org", "21 TextAlertEntity 555-0199"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save derived classes: Should store the class when the entity has no property for it")]
    public async Task SaveChangesAsync_ClassWithoutProperty_StoresIt()
    {
        await _database.StoreAsync("""{ "shop": {} }""");
        await using CounterContext context = new(_database.Client);
        context.Set<ShopCustomerEntity>().Add(new ShopCustomerEntity(1, "Ada"));
        context.Set<ShopOrderEntity>().Add(new ShopOrderEntity(2, null));
        await context.SaveChangesAsync();

        (await ReadAsync("shop", 1)).ShouldBe("""{"id":1,"name":"Ada","kind":"customer"}""");
        (await ReadAsync("shop", 2)).ShouldBe("""{"id":2,"kind":"order"}""");
        context.Set<ShopOrderEntity>().Add(new ShopOrderEntity(1, null));
        (await Should.ThrowAsync<OrmException>(async () => await context.SaveChangesAsync())).Code.ShouldBe(OrmErrorCode.AlreadyExists, "the classes share their ids");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save derived classes: Should not change or remove a document that got another class")]
    public async Task SaveChangesAsync_DocumentOfAnotherClass_IsNotFound()
    {
        await using AlertContext context = new(_database.Client);
        MailAlertEntity mail = (await context.Mails.FindAsync([10]))!;
        await _database.StoreAsync("""{ "notifications": { "10": { "id": 10, "kind": "sms", "phone": "555-0111" } } }""");
        mail.Address = "ada@example.com";
        _database.Statements.Clear();

        (await Should.ThrowAsync<OrmException>(async () => await context.SaveChangesAsync())).Code.ShouldBe(OrmErrorCode.NotFound);

        _database.Statements.ShouldBe(["""
            MERGE INTO "notifications" AS t USING @p0 AS s ON META(t).id = s[0] WHEN MATCHED THEN UPDATE SET t."address" = s[1] WHERE t."kind" = @p1
            """]);
        context.Mails.Remove(mail);
        (await Should.ThrowAsync<OrmException>(async () => await context.SaveChangesAsync())).Code.ShouldBe(OrmErrorCode.NotFound);
        (await ReadAsync("notifications", 10)).ShouldBe("""{"id":10,"kind":"sms","phone":"555-0111"}""");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save derived classes: Should refuse a class that the model does not have")]
    public async Task Add_ClassOutsideTheModel_IsRefused()
    {
        await using AlertContext context = new(_database.Client);

        Should.Throw<InvalidOperationException>(() => context.Alerts.Add(new LetterAlertEntity { Id = 20 })).Message.ShouldBe(
            "A LetterAlertEntity cannot be saved as AlertEntity, because it is not stored with it. Declare its collection in ConfigureModel, and use the set or a relationship "
            + "of its own class.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Save derived classes: Should save the entities of a list as the class that each one has")]
    public async Task SaveChangesAsync_MixedList_StoresEachClass()
    {
        await using AlertContext context = new(_database.Client);
        InboxEntity inbox = (await context.Inboxes.Where(i => i.Id == 1).Include(i => i.Alerts).FirstOrDefaultAsync())!;
        context.Alerts.Remove(inbox.Alerts!.Single(alert => alert.Id == 11));
        inbox.Alerts!.OfType<MailAlertEntity>().Single().Address = null;
        inbox.Alerts!.Add(new TextAlertEntity { Id = 20, Phone = "555-0133" });

        (await context.SaveChangesAsync()).ShouldBe(3);

        (await _database.ExecuteAsync("SELECT RAW n FROM notifications AS n WHERE n.inboxId = '1' AND n.kind <> 'push' ORDER BY n.id"))
            .ShouldBe(["""{"id":10,"kind":"email","inboxId":"1"}""", """{"id":20,"kind":"sms","phone":"555-0133","inboxId":"1"}"""]);
        inbox.Alerts!.Select(Describe).ShouldBe(["10 MailAlertEntity ", "20 TextAlertEntity 555-0133"]);
    }

    private async Task<string> ReadAsync(string collection, int id)
        => (await _database.ExecuteAsync($"SELECT RAW d FROM {collection} AS d WHERE META(d).id = '{id}'")).ShouldHaveSingleItem();

    private static string Describe(AlertEntity alert)
        => $"{alert.Id} {alert.GetType().Name} {(alert is MailAlertEntity mail ? mail.Address : ((TextAlertEntity)alert).Phone)}";

    private sealed class CounterContext : DocumentOrmContext
    {
        public CounterContext(DocumentClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            model.Collection<ShopOrderEntity>("shop", order => order.HasDiscriminator("kind", "order"));
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("kind", "customer"));
        }
    }

    private sealed class PetContext : DocumentOrmContext
    {
        public PetContext(DocumentClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            model.Collection<PetEntity>(pet => pet.HasDiscriminator("Kind", PetKind.Dog));
            model.Collection<CatEntity>(cat => cat.HasDiscriminator("Kind", PetKind.Cat));
        }
    }
}

// The model does not have it.
internal sealed class LetterAlertEntity : AlertEntity;
