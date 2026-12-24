using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Documents.Orm.Tests.DocumentModelBuilderTests;

namespace Assimalign.Cohesion.Database.Documents.Orm.Tests;

public class DocumentDiscriminatorTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should distinguish unrelated classes sharing a collection")]
    public void Build_WithUnrelatedClasses_ShouldShowBothValues()
        => Describe(model =>
        {
            model.Collection<ShopOrderEntity>("shop", order => order.HasDiscriminator("kind", "order"));
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("kind", "customer"));
        }).ShouldBe(
        [
            "shop { id, kind = order } key (id)",
            "shop { id, name, kind = customer } key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should explain how to distinguish classes sharing a collection")]
    public void Build_WithoutDiscriminators_ShouldSuggestValues()
        => Refuse(model =>
        {
            model.Collection<ShopOrderEntity>("shop");
            model.Collection<ShopCustomerEntity>("shop");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should inherit the collection and relationship of a generated base")]
    public void Build_WithGeneratedHierarchy_ShouldKeepTheListOfTheBase()
        => Describe(model =>
        {
            model.Collection<InboxEntity>();
            model.Collection<AlertEntity>("notifications", alert => alert.HasOne(a => a.Inbox).WithMany(i => i.Alerts));
            model.Collection<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
            model.Collection<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        }).ShouldBe(
        [
            "inboxes { id } key (id)",
            "notifications { id, kind, inboxId } key (id)",
            "notifications { id, kind = email, address, inboxId } key (id)",
            "notifications { id, kind = sms, phone, inboxId } key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should keep the chosen field name when the discriminator selects a property")]
    public void Build_WithEnumProperty_ShouldKeepTheChosenName()
        => Describe(model =>
        {
            model.Collection<PetEntity>(pet =>
            {
                pet.Member(p => p.Kind).HasName("species");
                pet.HasDiscriminator("KIND", PetKind.Dog);
            });
            model.Collection<CatEntity>(cat => cat.HasDiscriminator("Species", PetKind.Cat));
        }).ShouldBe(["pets { id, species = Dog, code } key (id)", "pets { id, species = Cat, code, lives } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should let the property holding the reference distinguish documents")]
    public void Build_WithReferencePropertyAsDiscriminator_ShouldUseOneField()
        => Describe(model =>
        {
            model.Collection<CategoryEntity>();
            model.Collection<ArticleEntity>(article =>
            {
                article.HasDiscriminator("CategoryId", 1);
                article.HasOne(a => a.Category).WithMany().HasField("categoryId");
            });
        })[1].ShouldBe("articles { id, categoryId = 1 } key (id)");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse a reference in a separate discriminator field")]
    public void Build_WithReferenceInDiscriminatorField_ShouldThrow()
        => Refuse(model =>
        {
            model.Collection<CategoryEntity>();
            model.Collection<ArticleEntity>(article =>
            {
                article.HasDiscriminator("label", 1);
                article.HasOne(a => a.Category).WithMany().HasField("label");
            });
        }).ShouldBe("The field label of articles is the discriminator, so it cannot hold the reference for ArticleEntity.Category. Name another field with HasField.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should refuse the default collection name of the base")]
    public void Build_WithExplicitDefaultName_ShouldSuggestLeavingItOut()
        => Refuse(model =>
        {
            model.Collection<PetEntity>();
            model.Collection<CatEntity>("pets");
        }).ShouldBe("CatEntity is given the name pets, where a base class of it is already stored. Leave the name out to store CatEntity with PetEntity, or give CatEntity another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should keep inherited references in the key")]
    public void Build_WithReferenceKey_ShouldPrintTheBaseField()
        => Describe(model =>
        {
            model.Collection<HubEntity>(hub => hub.HasMany(h => h.Parts).WithOne(p => p.Hub).HasField("owner"));
            model.Collection<PartEntity>(part =>
            {
                part.HasKey(p => p.Hub);
                part.HasDiscriminator("bolt", false);
            });
            model.Collection<BoltEntity>(bolt => bolt.HasDiscriminator("bolt", true));
        }).ShouldBe(
        [
            "hubs { id } key (id)",
            "parts { id, bolt = False, owner } key (owner)",
            "parts { id, length, bolt = True, owner } key (owner)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should keep collections that differ in case apart")]
    public void Build_WithCollectionInAnotherCase_ShouldNeedNoDiscriminator()
        => Describe(model =>
        {
            model.Collection<ShopOrderEntity>("shop");
            model.Collection<ShopCustomerEntity>("Shop");
        }).ShouldBe(["shop { id, kind } key (id)", "Shop { id, name } key (id)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should compare discriminator names after applying the field convention")]
    public void Build_WithDifferentDiscriminatorFieldCase_ShouldNameBothFields()
        => Refuse(model =>
        {
            model.Collection<ShopOrderEntity>("shop", order => order.HasDiscriminator("Kind", "order"));
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("Kind", "customer"));
        }).ShouldBe("ShopOrderEntity and ShopCustomerEntity are both stored in shop, but their discriminators are stored as kind and Kind. Give both the same name, with HasDiscriminator or, for a property, with Member(...).HasName.");

    [Fact(DisplayName = "Cohesion Test [Orm.Documents] - Build: Should match a renamed discriminator field with a separate field")]
    public void Build_WithRenamedDiscriminator_ShouldUseTheStoredName()
        => Describe(model =>
        {
            model.Collection<ShopOrderEntity>("shop", order =>
            {
                order.HasDiscriminator("kind", "order");
                order.Member(o => o.Kind).HasName("NoteKind");
            });
            model.Collection<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("NoteKind", "customer"));
        }).ShouldBe(["shop { id, NoteKind = order } key (id)", "shop { id, name, NoteKind = customer } key (id)"]);
}
