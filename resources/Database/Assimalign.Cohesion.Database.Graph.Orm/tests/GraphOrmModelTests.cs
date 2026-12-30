using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Orm;
using Assimalign.Cohesion.Orm.Tests;
using static Assimalign.Cohesion.Database.Graph.Orm.Tests.GraphModelBuilderTests;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphOrmModelTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphOrmModel: Should lead from both ends of a relationship to one edge")]
    public void Model_WithRelationship_ShouldShareTheEdgeBetweenBothEnds()
    {
        // Arrange
        GraphOrmModel model = Build(ConfigureSocial);
        GraphOrmEntity user = model.Entities[0];

        // Act
        GraphOrmNavigation notifications = user.Navigations[0];
        GraphOrmEdge edge = notifications.Edge;

        // Assert
        edge.Name.ShouldBe("NOTIFICATIONS");
        edge.Entity.ShouldBeNull();
        edge.Properties.ShouldBeEmpty();
        edge.ShouldBeSameAs(model.Edges[0]);
        edge.ShouldBeSameAs(notifications.Inverse.Edge);
        edge.From.Target.ShouldBeSameAs(user);
        edge.To.Target.ShouldBeSameAs(model.Entities[1]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphOrmModel: Should have the edge of an edge class on its four navigations")]
    public void Model_WithEdgeClass_ShouldLeadToTheEdgeFromEverySide()
    {
        GraphOrmModel model = Build(ConfigureSocial);
        GraphOrmEntity user = model.Entities[0];
        GraphOrmEntity follows = model.Entities[2];

        GraphOrmEdge edge = follows.Edge.ShouldNotBeNull();

        follows.Node.ShouldBeNull();
        user.Edge.ShouldBeNull();
        edge.Entity.ShouldBeSameAs(follows);
        edge.Properties.Select(property => property.Member).ShouldBe(follows.Values);
        follows.Navigations.ShouldBe([edge.From, edge.To]);
        follows.Navigations.ShouldAllBe(navigation => navigation.Edge == edge && navigation.Inverse.Edge == edge && navigation.Target == user);
        user.Navigations.Select(navigation => navigation.Edge.Name).ShouldBe(["NOTIFICATIONS", "FOLLOWS", "FOLLOWS"]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphOrmModel: Should lead from each value to the property of the node")]
    public void Model_WithNode_ShouldKeepTheOrderOfTheValues()
    {
        GraphOrmModel model = Build(ConfigureSocial);

        GraphOrmNode node = model.Entities[0].Node.ShouldNotBeNull();

        node.Entity.ShouldBeSameAs(model.Entities[0]);
        node.Label.ShouldBe("User");
        node.Properties.Select(property => property.Name).ShouldBe(["id", "infoGivenName", "infoSurname"]);
        node.Properties.Select(property => property.Member).ShouldBe(model.Entities[0].Values);
        model.Nodes.Select(stored => stored.Entity).ShouldBe([model.Entities[0], model.Entities[1]]);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphOrmModel: Should be the same model for code that does not know the database")]
    public void Model_ThroughTheInterfaces_ShouldHaveTheSameObjects()
    {
        GraphOrmModel built = Build(ConfigureSocial);

        IOrmModel model = built;

        model.Entities.ShouldBe(built.Entities);
        model.Relationships.ShouldBe(built.Relationships);
        model.Entities[2].Key.ShouldBe(built.Entities[2].Navigations);
        model.Entities[2].Navigations[0].ToString().ShouldBe("Follows.Follower");
        model.Entities.ShouldAllBe(entity => entity.BaseEntity == null);
        model.Entities.Select(entity => entity.StoreObjects.ShouldHaveSingleItem().Name).ShouldBe(["User", "UserNotification", "FOLLOWS"]);
        model.StoreObjects.ShouldBe([.. built.Nodes, .. built.Edges]);
        StoreObjects.Describe(model).ShouldBe(
        [
            "User: id = Id, infoGivenName = Info.GivenName, infoSurname = Info.Surname",
            "UserNotification: id = Id, message = Message",
            "NOTIFICATIONS: ",
            "FOLLOWS: since = Since"
        ]);
    }

    private static void ConfigureSocial(GraphModelBuilder model)
    {
        ConfigureUser(model);
        model.Edge<FollowsEntity>(ConfigureFollows);
    }
}
