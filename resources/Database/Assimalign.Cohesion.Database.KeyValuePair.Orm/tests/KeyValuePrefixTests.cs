using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests.KeyValueModelBuilderTests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public class KeyValuePrefixTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should refuse two classes under one key prefix")]
    public void Build_WithTwoClassesUnderOnePrefix_ShouldThrow()
        => Refuse(model =>
        {
            model.Entry<ShopOrderEntity>("shop");
            model.Entry<ShopCustomerEntity>("shop");
        }).ShouldBe("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells them apart. Store one of them under another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should give a derived class a prefix and a parent of its own")]
    public void Build_WithDerivedClass_ShouldKeepTheEntriesApart()
        => Describe(model =>
        {
            model.Entry<PartEntity>();
            model.Entry<BoltEntity>(bolt => bolt.HasOne(b => b.Hub).WithMany());
            model.Entry<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub).HasSegment("parts-list"));
        }).ShouldBe(
        [
            "hubs/{id}/parts-list/{id} = { id }",
            "hubs/{id}/bolts/{id} = { id, length }",
            "hubs/{id} = { id }"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should compare an explicit prefix with the prefix of a child")]
    public void Build_WithMatchingPrefixText_ShouldThrow()
        => Refuse(model =>
        {
            model.Entry<OrderCartEntity>("carts", cart => cart.HasMany(c => c.Orders).WithOne().HasSegment("items"));
            model.Entry<ShopOrderEntity>();
            model.Entry<ShopCustomerEntity>("carts/{code}/items");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in carts/{id}/items, and nothing tells them apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should keep prefixes that differ in case apart")]
    public void Build_WithPrefixInAnotherCase_ShouldKeepBoth()
        => Describe(model =>
        {
            model.Entry<ShopOrderEntity>("shop");
            model.Entry<ShopCustomerEntity>("Shop");
        }).ShouldBe(["shop/{id} = { id, kind }", "Shop/{id} = { id, name }"]);

    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should leave out the names in braces wherever they are")]
    [InlineData("{tenant}/shop", "{region}/shop")]
    [InlineData("{tenant}-shop", "{region}-shop")]
    [InlineData("shops/{tenant}-{code}/item", "shops/{region}-{id}/item")]
    public void Build_WithBracesInPrefix_ShouldThrow(string first, string second)
        => Refuse(model =>
        {
            model.Entry<ShopOrderEntity>(first);
            model.Entry<ShopCustomerEntity>(second);
        }).ShouldStartWith($"ShopOrderEntity and ShopCustomerEntity are both stored in {first}, and nothing tells them apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should keep the text between placeholders when comparing prefixes")]
    public void Build_WithDifferentTextBetweenBraces_ShouldKeepPlacesSeparate()
        => Describe(model =>
        {
            model.Entry<ShopOrderEntity>("{tenant}-orders-{code}");
            model.Entry<ShopCustomerEntity>("{tenant}-customers-{code}");
        }).ShouldBe(["{tenant}-orders-{code}/{id} = { id, kind }", "{tenant}-customers-{code}/{id} = { id, name }"]);
}
