using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Graph.Orm.Tests.GraphModelBuilderTests;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphDiscriminatorTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should distinguish unrelated classes sharing a label")]
    public void Build_WithUnrelatedClasses_ShouldShowBothValues()
        => Describe(model =>
        {
            model.Node<ShopOrderEntity>("shop", order => order.HasDiscriminator("Kind", "order"));
            model.Node<ShopCustomerEntity>("shop", customer => customer.HasDiscriminator("kind", "customer"));
        }).ShouldBe(
        [
            "(:shop {id, kind = order}) key (id)",
            "(:shop {id, name, kind = customer}) key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should explain how to distinguish classes sharing a label")]
    public void Build_WithoutDiscriminators_ShouldSuggestValues()
        => Refuse(model =>
        {
            model.Node<ShopOrderEntity>("shop");
            model.Node<ShopCustomerEntity>("shop");
        }).ShouldStartWith("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells ShopOrderEntity apart.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should inherit the label and relationship of a generated base")]
    public void Build_WithGeneratedHierarchy_ShouldKeepTheListOfTheBase()
        => Describe(model =>
        {
            model.Node<InboxEntity>();
            model.Node<AlertEntity>("notifications", alert => alert.HasOne(a => a.Inbox).WithMany(i => i.Alerts));
            model.Node<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
            model.Node<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        }).ShouldBe(
        [
            "(:Inbox {id}) key (id)",
            "(:notifications {id, kind}) key (id)",
            "(:notifications {id, kind = email, address}) key (id)",
            "(:notifications {id, kind = sms, phone}) key (id)",
            "(:notifications)-[:INBOX]->(:Inbox)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should detect overlapping edge ends on a base and a derived node")]
    public void Build_WithOverlappingEdges_ShouldThrow()
        => Refuse(model => ConfigureViews(model, "READS")).ShouldBe(
            "InboxViewEntity.Current and InboxViewEntity.Email both use the edge READS. Name one of them with ToEdge.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should allow the same edge to two siblings")]
    public void Build_WithSiblingTargets_ShouldKeepBothEdges()
        => Describe(model => ConfigureViews(model, "CURRENT"))[^2..].ShouldBe(
        [
            "(:InboxView)-[:READS]->(:Alert)",
            "(:InboxView)-[:READS]->(:Alert)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should treat derived edges as separate entities")]
    public void Build_WithDerivedEdgeClass_ShouldKeepBothEdges()
        => Describe(model =>
        {
            model.Node<SimpleEntity>();
            model.Edge<LegEntity>(edge =>
            {
                edge.From(j => j.Start);
                edge.To(j => j.Finish);
            });
            model.Edge<TrainLegEntity>(edge =>
            {
                edge.From(t => t.Start);
                edge.To(t => t.Finish);
            });
        }).ShouldBe(
        [
            "(:Simple {id}) key (id)",
            "(:Simple)-[:LEG]->(:Simple) key (from, to)",
            "(:Simple)-[:TRAIN_LEG {miles}]->(:Simple) key (from, to)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Node: Should refuse a node derived from an edge")]
    public void Node_WithEdgeBase_ShouldThrow()
        => Refuse(model =>
        {
            model.Node<SimpleEntity>();
            model.Edge<LegEntity>(edge =>
            {
                edge.From(j => j.Start);
                edge.To(j => j.Finish);
            });
            model.Node<TrainLegEntity>("trip");
        }).ShouldBe("TrainLegEntity derives from LegEntity, which is an edge. Declare TrainLegEntity with Edge, or use a separate class for the node.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should detect overlapping starts when the derived edge is declared first")]
    public void Build_WithOverlappingStarts_ShouldRefuseTheSameName()
        => Refuse(model =>
        {
            model.Node<SimpleEntity>();
            OrmEntityBuilder<ViewEntity, GraphEdgeBuilder>? owner = null;
            model.Node<ViewEntity>(view =>
            {
                view.HasDiscriminator("type", 1);
                owner = view;
            });
            model.Node<SharedViewEntity>(view =>
            {
                view.HasDiscriminator("type", 2);
                view.HasOne(v => v.User).WithMany().ToEdge("HAS");
            });
            owner!.HasOne(v => v.Owner).WithMany().ToEdge("HAS");
        }).ShouldBe("SharedViewEntity.User and ViewEntity.Owner both use the edge HAS. Name one of them with ToEdge.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should detect overlapping edges to a class and one that derives from it indirectly")]
    public void Build_WithEdgesTwoLevelsApart_ShouldThrow()
        => Refuse(model =>
        {
            model.Node<VehicleEntity>(vehicle => vehicle.HasDiscriminator("kind", 1));
            model.Node<MotorCarEntity>(car => car.HasDiscriminator("kind", 2));
            model.Node<RaceCarEntity>(race => race.HasDiscriminator("kind", 3));
            model.Node<ParkingEntity>(parking =>
            {
                parking.HasOne(p => p.Any).WithMany().ToEdge("HOLDS");
                parking.HasOne(p => p.Fastest).WithMany().ToEdge("HOLDS");
            });
        }).ShouldBe("ParkingEntity.Any and ParkingEntity.Fastest both use the edge HOLDS. Name one of them with ToEdge.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should give the plain advice for a relationship that the base does not have")]
    public void Build_WithSeparateNameAndOwnRelationship_ShouldNotMentionTheName()
        => Refuse(model =>
        {
            model.Node<SimpleEntity>();
            model.Node<ViewEntity>(view => view.HasOne(v => v.Owner).WithMany());
            model.Node<SharedViewEntity>("Shared", view => view.HasOne(v => v.Owner).WithMany());
        }).ShouldStartWith("SharedViewEntity.User is not part of any relationship. Name it in the WithOne or WithMany of the relationship that leads back to it.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should keep labels that differ in case apart")]
    public void Build_WithLabelInAnotherCase_ShouldNeedNoDiscriminator()
        => Describe(model =>
        {
            model.Node<ShopOrderEntity>("shop");
            model.Node<ShopCustomerEntity>("Shop");
        }).ShouldBe(["(:shop {id, kind}) key (id)", "(:Shop {id, name}) key (id)"]);

    private static void ConfigureViews(GraphModelBuilder model, string current)
    {
        model.Node<InboxEntity>(inbox => inbox.HasMany(i => i.Alerts).WithOne(a => a.Inbox));
        model.Node<AlertEntity>();
        model.Node<MailAlertEntity>(mail => mail.HasDiscriminator("kind", "email"));
        model.Node<TextAlertEntity>(text => text.HasDiscriminator("kind", "sms"));
        model.Node<InboxViewEntity>(view =>
        {
            view.HasOne(v => v.Current).WithMany().ToEdge(current);
            view.HasOne(v => v.Email).WithMany().ToEdge("READS");
            view.HasOne(v => v.Message).WithMany().ToEdge("READS");
        });
    }
}
