using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Graph.Orm.Tests.GraphModelBuilderTests;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphInheritanceTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should refuse two classes with one label")]
    public void Build_WithTwoClassesUnderOneLabel_ShouldThrow()
        => Refuse(model =>
        {
            model.Node<ShopOrderEntity>("shop");
            model.Node<ShopCustomerEntity>("shop");
        }).ShouldBe("ShopOrderEntity and ShopCustomerEntity are both stored in shop, and nothing tells them apart. Store one of them under another name.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should give a derived class a label and edges of its own")]
    public void Build_WithDerivedClasses_ShouldKeepTheNodesApart()
        => Describe(model =>
        {
            model.Node<VehicleEntity>();
            model.Node<RaceCarEntity>(race => race.HasKey(r => r.VehicleId));
            model.Node<ParkingEntity>(parking =>
            {
                parking.HasOne(p => p.Any).WithMany().ToEdge("HOLDS");
                parking.HasOne(p => p.Fastest).WithMany().ToEdge("HOLDS");
            });
        }).ShouldBe(
        [
            "(:Vehicle {vehicleId, name, sizeWidth, sizeHeight}) key (vehicleId)",
            "(:RaceCar {vehicleId, name, sizeWidth, sizeHeight, doors, power, team}) key (vehicleId)",
            "(:Parking {id}) key (id)",
            "(:Parking)-[:HOLDS]->(:Vehicle)",
            "(:Parking)-[:HOLDS]->(:RaceCar)"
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

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Node: Should store a class that derives from an edge class as a node")]
    public void Node_WithEdgeBase_ShouldKeepItsOwnRelationships()
        => Describe(model =>
        {
            model.Node<SimpleEntity>();
            model.Edge<LegEntity>(edge =>
            {
                edge.From(j => j.Start);
                edge.To(j => j.Finish);
            });
            model.Node<TrainLegEntity>("Trip", trip =>
            {
                trip.HasKey(t => t.Miles);
                trip.HasOne(t => t.Start).WithMany();
                trip.HasOne(t => t.Finish).WithMany();
            });
        }).ShouldBe(
        [
            "(:Simple {id}) key (id)",
            "(:Trip {miles}) key (miles)",
            "(:Simple)-[:LEG]->(:Simple) key (from, to)",
            "(:Trip)-[:START]->(:Simple)",
            "(:Trip)-[:FINISH]->(:Simple)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should give the plain advice for a relationship that the base does not have")]
    public void Build_WithOwnRelationshipMissing_ShouldNotMentionTheBase()
        => Refuse(model =>
        {
            model.Node<SimpleEntity>();
            model.Node<ViewEntity>(view => view.HasOne(v => v.Owner).WithMany());
            model.Node<SharedViewEntity>(view => view.HasOne(v => v.Owner).WithMany());
        }).ShouldStartWith("SharedViewEntity.User is not part of any relationship. Name it in the WithOne or WithMany of the relationship that leads back to it.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should keep labels that differ in case apart")]
    public void Build_WithLabelInAnotherCase_ShouldKeepBoth()
        => Describe(model =>
        {
            model.Node<ShopOrderEntity>("shop");
            model.Node<ShopCustomerEntity>("Shop");
        }).ShouldBe(["(:shop {id, kind}) key (id)", "(:Shop {id, name}) key (id)"]);
}
