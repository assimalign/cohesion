using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.KeyValuePair.Client;
using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Internal;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm.Tests.Shop;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public class KeyValueKeyTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Key: Should write a value of every type as a part of the key, and read the same value")]
    public void WriteKey_ValueOfEveryType_ReadsTheSameValue()
    {
        (Expression<Func<SampleEntity, object?>> Property, object Value, string Text)[] keys =
        [
            (s => s.Text, "a/b~c", "a~1b~0c"), (s => s.Text, "~1", "~01"), (s => s.Text, "", ""), (s => s.Text, " \u00e9%", " \u00e9%"), (s => s.Char, '/', "~1"),
            (s => s.Boolean, true, "true"), (s => s.SByte, (sbyte)-7, "-7"), (s => s.Byte, (byte)7, "7"), (s => s.Int16, (short)-300, "-300"),
            (s => s.UInt16, (ushort)300, "300"), (s => s.Int32, 0, "0"), (s => s.UInt32, 5u, "5"), (s => s.Int64, long.MinValue, "-9223372036854775808"),
            (s => s.UInt64, ulong.MaxValue, "18446744073709551615"), (s => s.Number, CustomerLevel.Gold, "2"), (s => s.Maybe, 7, "7"),
            (s => s.Decimal, 1.10m, "1.1"), (s => s.Double, 0.1, "0.1"), (s => s.Single, 0.1f, "0.1"), (s => s.Double, 1e30, "1E+30"),
            (s => s.Guid, new Guid("0b2f6c3e-0a4d-4a57-8d5e-1f2a3b4c5d6e"), "0b2f6c3e-0a4d-4a57-8d5e-1f2a3b4c5d6e"),
            (s => s.Date, new DateOnly(2026, 12, 24), "2026-12-24"), (s => s.Time, new TimeOnly(13, 37, 59), "13:37:59.0000000"),
            (s => s.Moment, new DateTime(2026, 12, 24, 13, 37, 59), "2026-12-24T13:37:59.0000000Z"),
            (s => s.Instant, new DateTimeOffset(2026, 12, 24, 13, 37, 59, TimeSpan.FromHours(2)), "2026-12-24T11:37:59.0000000Z"),
            (s => s.Duration, TimeSpan.FromSeconds(1), "10000000"), (s => s.Bytes, new byte[] { 1, 0, 255 }, "AQD~1")
        ];

        foreach (var (property, value, text) in keys)
        {
            EntityMap map = GetMap(property);
            EntityKey key = new(7, value);

            map.WriteKey(key).ShouldBe($"albums/7/samples/{text}");

            map.FindParent($"albums/7/samples/{text}", out string[] parts).ShouldBe("albums/7");
            map.ReadKey(new EntityKey(7), parts).ShouldBe(key, text);
        }
    }

    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Key: Should refuse a part that it would write in another way")]
    [InlineData("")]
    [InlineData("x")]
    [InlineData("007")]
    [InlineData("1.0")]
    [InlineData(" 1")]
    [InlineData("+1")]
    [InlineData("1E1")]
    [InlineData("3000000000")]
    public void ReadKey_AnotherNumber_Throws(string part)
        => Should.Throw<InvalidOperationException>(() => GetMap(s => s.Int32).ReadKey(new EntityKey(7), [part])).Message.ShouldBe(
            $"SampleEntity.Int32 is stored as Int32, but an entry has another value for it: {part}. Change the type of the property, or correct the entry.");

    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Key: Should refuse an escape that it does not write")]
    [InlineData("a~")]
    [InlineData("a~2b")]
    [InlineData("~~1")]
    public void ReadKey_AnotherEscape_Throws(string part)
        => Should.Throw<InvalidOperationException>(() => GetMap(s => s.Text).ReadKey(new EntityKey(7), [part])).Message.ShouldStartWith("SampleEntity.Text is stored as String");

    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Key: Should only take the entries of its class")]
    [InlineData("albums/7/samples/a", "albums/7")]
    [InlineData("albums/7/samples/", "albums/7")]
    [InlineData("samples/a", null)]
    [InlineData("albums/7/samples", null)]
    [InlineData("albums/7/samples/a/b", null)]
    [InlineData("albums/7/Samples/a", null)]
    [InlineData("albums/7/old-samples/a", null)]
    [InlineData("", null)]
    public void FindParent_AnyKey_ReturnsTheKeyOfTheParent(string key, string? parent)
        => GetMap(s => s.Text).FindParent(key, out _).ShouldBe(parent);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Key: Should put the parent first in the key, wherever the class names it")]
    public async Task FindAsync_ParentNamedLast_TakesTheKeysAsDeclared()
    {
        await using KeyValueTestDatabase database = await KeyValueTestDatabase.CreateAsync("""
            { "categories/5": { "categoryId": 5, "title": "News" }, "categories/5/articles/8": { "id": 8, "categoryId": 5 } }
            """);
        await using NewsContext context = new(database.Client);

        ArticleEntity article = (await context.Set<ArticleEntity>().FindAsync([8, 5]))!;
        CategoryEntity category = (await context.Set<CategoryEntity>().FindWithChildrenAsync([5]))!;

        article.Id.ShouldBe(8);
        article.Category.ShouldBeSameAs(category);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Key: Should refuse a property that repeats the key of the parent with another type")]
    public void Build_AnotherTypeForTheParentKey_NamesBoth()
        => KeyValueModelBuilderTests.Refuse(model =>
        {
            model.Entry<CategoryEntity>();
            model.Entry<LinkEntity>(link => link.HasOne(l => l.Category).WithMany());
        }).ShouldBe("LinkEntity.CategoryId cannot repeat the key of CategoryEntity, because it is stored as String and that key as Int32. "
            + "Give both the same type, or give CategoryId another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Key: Should refuse a type that JSON does not have")]
    public void Build_UnknownType_NamesTheProperty()
        => KeyValueModelBuilderTests.Refuse(model => model.Entry<BookmarkEntity>()).ShouldBe(
            "BookmarkEntity.Address is stored as Uri, and JSON has no value for it. Store it as a text, a number, a date, a GUID or binary data.");

    private static EntityMap GetMap(Expression<Func<SampleEntity, object?>> key) => KeyValueModelBuilderTests.Build(model =>
    {
        model.Entry<AlbumEntity>(album => album.HasMany(a => a.Samples).WithOne());
        model.Entry<SampleEntity>(sample => sample.HasKey(key));
    }).Maps[typeof(SampleEntity)];

    private sealed class NewsContext : KeyValueOrmContext
    {
        public NewsContext(KeyValueClient client)
            : base(client)
        {
        }

        protected override void ConfigureModel(KeyValueModelBuilder model)
        {
            model.Entry<CategoryEntity>();
            model.Entry<ArticleEntity>(article =>
            {
                article.HasKey(a => a.Id, a => a.Category);
                article.HasOne(a => a.Category).WithMany();
            });
        }
    }
}
