using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests.KeyValueModelBuilderTests;

namespace Assimalign.Cohesion.Database.KeyValuePair.Orm.Tests;

public class KeyValueDiscriminatorTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should distinguish unrelated classes sharing a key prefix")]
    public void Build_WithUnrelatedClasses_ShouldShowBothValues()
        => Describe(model =>
        {
            model.Entry<ShopOrderEntity>("shop", order => order.HasDiscriminator("Kind", "order"));
            model.Entry<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("kind", "customer"));
        }).ShouldBe(
        [
            "shop/{id} = { id, kind = order }",
            "shop/{id} = { id, name, kind = customer }"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should explain how to distinguish classes sharing a key prefix")]
    public void Build_WithoutDiscriminators_ShouldSuggestValues()
        => Refuse(model =>
        {
            model.Entry<ShopOrderEntity>("shop");
            model.Entry<ShopCustomerEntity>("shop");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should inherit the key prefix and relationship of a generated base")]
    public void Build_WithGeneratedHierarchy_ShouldKeepTheListOfTheBase()
        => Describe(model =>
        {
            model.Entry<InboxEntity>();
            model.Entry<AlertEntity>("notifications", alert => alert.HasOne(a => a.Inbox).WithMany(i => i.Alerts));
            model.Entry<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
            model.Entry<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        }).ShouldBe(
        [
            "inboxes/{id} = { id }",
            "inboxes/{id}/notifications/{id} = { id, kind }",
            "inboxes/{id}/notifications/{id} = { id, kind = email, address }",
            "inboxes/{id}/notifications/{id} = { id, kind = sms, phone }"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should compare key prefixes without the names inside braces")]
    public void Build_WithDifferentParentKeys_ShouldRequireChildDiscriminators()
        => Refuse(model =>
        {
            model.Entry<OrderCartEntity>("carts", cart =>
            {
                cart.HasDiscriminator("kind", 1);
                cart.HasMany(c => c.Orders).WithOne().HasSegment("items");
            });
            model.Entry<CustomerCartEntity>("carts", cart =>
            {
                cart.HasKey(c => c.Code);
                cart.HasDiscriminator("kind", 2);
                cart.HasMany(c => c.Customers).WithOne().HasSegment("items");
            });
            model.Entry<ShopOrderEntity>();
            model.Entry<ShopCustomerEntity>();
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in carts/{id}/items, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should compare an explicit prefix with the prefix of a child")]
    public void Build_WithMatchingPrefixText_ShouldRequireBothDiscriminators()
        => Refuse(model =>
        {
            model.Entry<OrderCartEntity>("carts", cart => cart.HasMany(c => c.Orders).WithOne().HasSegment("items"));
            model.Entry<ShopOrderEntity>();
            model.Entry<ShopCustomerEntity>("carts/{code}/items");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in carts/{id}/items, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should reject a parent of only the derived class")]
    public void Build_WithParentOnDerivedClass_ShouldSuggestTheBase()
        => Refuse(model =>
        {
            model.Entry<GarageEntity>(garage => garage.HasMany(g => g.Cars).WithOne());
            model.Entry<VehicleEntity>(vehicle => vehicle.HasDiscriminator("type", 1));
            model.Entry<MotorCarEntity>(car => car.HasDiscriminator("type", 2));
        }).ShouldBe("MotorCarEntity is stored with VehicleEntity, so it cannot be under GarageEntity on its own. Declare the relationship on VehicleEntity, or give MotorCarEntity a name of its own.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should inherit the parent and segment declared later")]
    public void Build_WithParentDeclaredLast_ShouldNestTheFamily()
        => Describe(model =>
        {
            model.Entry<PartEntity>(part => part.HasDiscriminator("kind", 1));
            model.Entry<BoltEntity>(bolt => bolt.HasDiscriminator("kind", 2));
            model.Entry<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub).HasSegment("parts-list"));
        }).ShouldBe(
        [
            "hubs/{id}/parts-list/{id} = { id, kind = 1 }",
            "hubs/{id}/parts-list/{id} = { id, length, kind = 2 }",
            "hubs/{id} = { id }"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should keep prefixes that differ in case apart")]
    public void Build_WithPrefixInAnotherCase_ShouldNeedNoDiscriminator()
        => Describe(model =>
        {
            model.Entry<ShopOrderEntity>("shop");
            model.Entry<ShopCustomerEntity>("Shop");
        }).ShouldBe(["shop/{id} = { id, kind }", "Shop/{id} = { id, name }"]);

    [Theory(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should leave out the names in braces wherever they are")]
    [InlineData("{tenant}/shop", "{region}/shop")]
    [InlineData("{tenant}-shop", "{region}-shop")]
    [InlineData("shops/{tenant}-{code}/item", "shops/{region}-{id}/item")]
    public void Build_WithBracesInPrefix_ShouldRequireDiscriminators(string first, string second)
        => Refuse(model =>
        {
            model.Entry<ShopOrderEntity>(first);
            model.Entry<ShopCustomerEntity>(second);
        }).ShouldStartWith($"ShopOrderEntity and ShopCustomerEntity are both stored in {first}, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should refuse a base under a child of its derived class")]
    public void Build_WithBaseUnderDerivedClass_ShouldThrow()
        => Refuse(model =>
        {
            model.Entry<CrateEntity>(crate =>
            {
                crate.HasOne(c => c.Pallet).WithMany();
                crate.HasDiscriminator("kind", 1);
            });
            model.Entry<LargeCrateEntity>(crate => crate.HasDiscriminator("kind", 2));
            model.Entry<PalletEntity>(pallet => pallet.HasOne(p => p.Crate).WithMany());
        }).ShouldBe("CrateEntity is under PalletEntity, which puts it under its own key. Keep the key of the other entity in a property and take the relationship out of the class.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should name both parents when the first is inherited")]
    public void Build_WithInheritedAndDeclaredParents_ShouldReportBoth()
        => Refuse(model =>
        {
            model.Entry<SimpleEntity>();
            model.Entry<WorkEntity>(work =>
            {
                work.HasOne(w => w.Author).WithMany();
                work.HasDiscriminator("kind", "work");
            });
            model.Entry<VideoEntity>(video =>
            {
                video.HasOne(v => v.Editor).WithMany();
                video.HasDiscriminator("kind", "video");
            });
        }).ShouldBe("VideoEntity has two parents, Author and Editor, and a key can only sit under one. Keep the key of the other entity in a property and take the relationship out of the class.");

    [Fact(DisplayName = "Cohesion Test [Orm.KeyValuePair] - Build: Should keep the text between placeholders when comparing prefixes")]
    public void Build_WithDifferentTextBetweenBraces_ShouldKeepPlacesSeparate()
        => Describe(model =>
        {
            model.Entry<ShopOrderEntity>("{tenant}-orders-{code}");
            model.Entry<ShopCustomerEntity>("{tenant}-customers-{code}");
        }).ShouldBe(["{tenant}-orders-{code}/{id} = { id, kind }", "{tenant}-customers-{code}/{id} = { id, name }"]);
}
