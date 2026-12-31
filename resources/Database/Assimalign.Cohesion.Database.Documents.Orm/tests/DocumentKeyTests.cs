using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Documents.Client;
using Assimalign.Cohesion.Database.Documents.Orm.Internal;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentKeyTests
{
    private static readonly Guid _cart = new("0b2f6c3e-0a4d-4a57-8d5e-1f2a3b4c5d6e");
    private static readonly DocumentKey _pair = new([StoredType.Find(typeof(string))!, StoredType.Find(typeof(int))!]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should write a value of every type as an id, and read the same value")]
    public void Write_KeyWithOneValue_ReadsTheSameValue()
    {
        (object Value, string Id)[] keys =
        [
            (@"a|b\c", @"a|b\c"), ('x', "x"), (true, "true"), (false, "false"), ((sbyte)-7, "-7"), ((byte)7, "7"), (-300, "-300"),
            (long.MinValue, "-9223372036854775808"), (ulong.MaxValue, "18446744073709551615"), (CustomerLevel.Gold, "2"),
            (1.10m, "1.1"), (0.1, "0.1"), (0.1f, "0.1"), (1e30, "1E+30"), (_cart, "0b2f6c3e-0a4d-4a57-8d5e-1f2a3b4c5d6e"),
            (new DateOnly(2026, 12, 24), "2026-12-24"), (new TimeOnly(13, 37, 59), "13:37:59.0000000"),
            (new DateTime(2026, 12, 24, 13, 37, 59), "2026-12-24T13:37:59.0000000Z"),
            (new DateTimeOffset(2026, 12, 24, 13, 37, 59, TimeSpan.FromHours(2)), "2026-12-24T11:37:59.0000000Z"),
            (TimeSpan.FromSeconds(1), "10000000"), (new byte[] { 1, 0, 255 }, "AQD/")
        ];

        foreach (var (value, id) in keys)
        {
            DocumentKey key = new([StoredType.Find(value.GetType())!]);

            key.Write(new EntityKey(value)).ShouldBe(id);
            key.Read(id).ShouldBe(new EntityKey(value), id);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should keep the values of a key apart, whatever text they have")]
    public void Write_KeyWithSeveralValues_ReadsTheSameValues()
    {
        DocumentKey nested = new([StoredType.FindReference(_pair), StoredType.Find(typeof(string))!]);
        (DocumentKey Key, EntityKey Value, string Id)[] keys =
        [
            (_pair, new EntityKey("a", 1), "a|1"),
            (_pair, new EntityKey("", 1), "|1"),
            (_pair, new EntityKey(@"a|b\c", 2), @"a\|b\\c|2"),
            (_pair, new EntityKey(@"\", 3), @"\\|3"),
            (nested, new EntityKey(new EntityKey("a|b", 2), "|"), @"a\\\|b\|2|\|")
        ];

        foreach (var (key, value, id) in keys)
        {
            key.Write(value).ShouldBe(id);
            key.Read(id).ShouldBe(value, id);
        }
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should refuse every id that is not the one of a key")]
    public void Read_AnotherId_ReturnsNull()
    {
        DocumentKey number = new([StoredType.Find(typeof(int))!]);
        DocumentKey guid = new([StoredType.Find(typeof(Guid))!]);

        new[] { "", "x", "007", "1.0", " 1", "+1", "1E1", "3000000000" }.Where(id => number.Read(id) is not null).ShouldBeEmpty();
        new[] { "0B2F6C3E-0a4d-4a57-8d5e-1f2a3b4c5d6e", "0b2f6c3e0a4d4a578d5e1f2a3b4c5d6e" }.Where(id => guid.Read(id) is not null).ShouldBeEmpty();
        new[] { "", "a", "a|x", "a|1|2", @"a\|1", @"\a|1", @"a|1\" }.Where(id => _pair.Read(id) is not null).ShouldBeEmpty();
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should name the document whose id is not a key")]
    public async Task ToListAsync_IdThatIsNoKey_NamesIt()
    {
        await using DocumentTestDatabase database = await DocumentTestDatabase.CreateAsync("""{ "carts": { "seven": { "id": "seven" } } }""");
        await using CartContext context = new(database.Client);

        InvalidOperationException error = await Should.ThrowAsync<InvalidOperationException>(async () => await context.Set<CartEntity>().ToListAsync());

        error.Message.ShouldBe(
            "CartEntity.Id is stored as Guid, but a document has another value for it: seven. Change the type of the property, or correct the document.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should read the key from the id, also when the document repeats it differently")]
    public async Task ToListAsync_AnotherKeyInTheDocument_ReadsTheId()
    {
        await using DocumentTestDatabase database = await DocumentTestDatabase.CreateAsync(
            $$$"""{ "carts": { "{{{_cart}}}": { "id": 5 }, "{{{Guid.Empty}}}": {} } }""");
        await using CartContext context = new(database.Client);

        List<CartEntity> carts = await context.Set<CartEntity>().ToListAsync();

        carts.Select(cart => cart.Id).ShouldBe([_cart, Guid.Empty], ignoreOrder: true);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should find and load entities whose key has the key of others")]
    public async Task FindAsync_KeyInsideAKey_FindsTheEntity()
    {
        await using DocumentTestDatabase database = await DocumentTestDatabase.CreateAsync($$$"""
            {
                "carts": { "{{{_cart}}}": { "id": "{{{_cart}}}" } },
                "cartItems": { "{{{_cart}}}|a\\|b": { "sku": "a|b", "quantity": 2, "cartId": "{{{_cart}}}" } },
                "itemNotes": { "{{{_cart}}}\\|a\\\\\\|b|gift": { "kind": "gift", "text": "Wrap it", "item": "{{{_cart}}}|a\\|b" } }
            }
            """);
        await using CartContext context = new(database.Client);
        IOrmNavigationEntitySet<ItemNoteEntity> notes = context.Set<ItemNoteEntity>();

        ItemNoteEntity? note = await notes.FindAsync([new object[] { _cart, "a|b" }, "gift"]);

        note!.Text.ShouldBe("Wrap it");
        (await notes.FindAsync([new object[] { _cart, "a" }, "gift"])).ShouldBeNull();
        (await notes.Include(n => n.Item).ThenInclude(i => i.Cart).ToListAsync()).ShouldHaveSingleItem().ShouldBeSameAs(note);
        note.Item!.Quantity.ShouldBe(2);
        note.Item.Cart!.Id.ShouldBe(_cart);
        (await notes.Where(n => n.Item == note.Item && n.Kind == "gift").ToListAsync()).ShouldBe([note]);
        (await notes.Where(n => n.Item!.Cart!.Id == _cart && n.Item.Sku == "a|b").ToListAsync()).ShouldBe([note]);
        await RefuseAsync([_cart, "gift"], "Part 1 of the key of ItemNoteEntity is a Object[], not a Guid.");
        await RefuseAsync([new object[] { _cart }, "gift"], "The key of CartItemEntity has 2 part(s), not 1.");
        await RefuseAsync([new object[] { _cart, 5 }, "gift"], "Part 2 of the key of CartItemEntity is a String, not a Int32.");

        async Task RefuseAsync(object[] key, string message)
            => (await Should.ThrowAsync<ArgumentException>(async () => await notes.FindAsync(key))).Message.ShouldStartWith(message);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should load and release a reference to an entity whose whole key is the one of another")]
    public async Task Include_KeyThatIsAnotherKey_LoadsTheEntity()
    {
        await using DocumentTestDatabase database = await DocumentTestDatabase.CreateAsync($$$"""
            {
                "carts": {},
                "cartItems": { "{{{_cart}}}|a\\|b": { "sku": "a|b", "quantity": 2, "cartId": "{{{_cart}}}" } },
                "itemNotes": {},
                "itemGifts": { "{{{_cart}}}|a\\|b": { "message": "Enjoy", "itemId": "{{{_cart}}}|a\\|b" } },
                "giftCards": { "1": { "id": 1, "giftId": "{{{_cart}}}|a\\|b" }, "2": { "id": 2 } }
            }
            """);
        await using (CartContext context = new(database.Client))
        {
            List<GiftCardEntity> cards = await context.Set<GiftCardEntity>().Include(card => card.Gift).OrderBy(card => card.Id).ToListAsync();

            cards.Select(card => card.Gift?.Message).ShouldBe(["Enjoy", null]);
            cards[0].Gift.ShouldBeSameAs(await context.Set<ItemGiftEntity>().FindAsync([new object[] { _cart, "a|b" }]));
            cards[0].Gift = null;
            (await context.SaveChangesAsync()).ShouldBe(1);
        }

        await using CartContext after = new(database.Client);
        (await after.Set<GiftCardEntity>().Where(card => card.Gift == null).ToListAsync()).Count.ShouldBe(2);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Key: Should refuse a list of ids for entities whose key has several values")]
    public async Task Model_ListOfIdsForSeveralValues_NamesTheProperty()
    {
        await using DocumentTestDatabase database = await DocumentTestDatabase.CreateAsync("{}");
        await using WishContext context = new(database.Client);

        Should.Throw<InvalidOperationException>(() => context.Model).Message.ShouldBe(
            "WishListEntity.ItemIds and WishListEntity.Items both use the field itemIds of wishLists. Give each relationship its own field with HasField.");
    }

    internal sealed class WishContext : DocumentOrmContext
    {
        public WishContext(DocumentClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            model.Collection<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Collection<CartItemEntity>(item => item.HasKey(i => i.Cart, i => i.Sku));
            model.Collection<WishListEntity>(list => list.HasMany(l => l.Items).WithMany().HasField("ItemIds"));
        }
    }

    internal sealed class CartContext : DocumentOrmContext
    {
        public CartContext(DocumentClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(DocumentModelBuilder model)
        {
            model.Collection<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart));
            model.Collection<CartItemEntity>(item => item.HasKey(i => i.Cart, i => i.Sku));
            model.Collection<ItemNoteEntity>(note =>
            {
                note.HasKey(n => n.Item, n => n.Kind);
                note.HasOne(n => n.Item).WithMany().HasField("item");
            });
            model.Collection<ItemGiftEntity>(gift =>
            {
                gift.HasKey(g => g.Item);
                gift.HasOne(g => g.Item).WithMany();
            });
            model.Collection<GiftCardEntity>(card => card.HasOne(c => c.Gift).WithMany());
        }
    }
}
