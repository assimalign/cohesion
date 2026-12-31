using System;
using System.Linq;

using Shouldly;
using Xunit;

using Assimalign.Cohesion.Database.Graph.Orm.Internal;
using Assimalign.Cohesion.Orm.Tests;
using Assimalign.Cohesion.Orm;

namespace Assimalign.Cohesion.Database.Graph.Orm.Tests;

public class GraphModelBuilderTests
{
    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should make nodes of entities and edges of relationships")]
    public void Build_WithoutNames_ShouldFollowConventions()
        => Describe(model =>
        {
            ConfigureUser(model);
            model.Edge<FollowsEntity>(ConfigureFollows);
        }).ShouldBe(
        [
            "(:User {id, infoGivenName, infoSurname}) key (id)",
            "(:UserNotification {id, message}) key (id)",
            "(:User)-[:NOTIFICATIONS]->(:UserNotification)",
            "(:User)-[:FOLLOWS {since}]->(:User) key (from, to)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should keep an edge class out of the nodes")]
    public void Edge_WithDataClass_ShouldNotAddNode()
    {
        // Act
        GraphOrmModel model = Build(builder =>
        {
            ConfigureUser(builder);
            builder.Edge<FollowsEntity>(ConfigureFollows);
        });

        // Assert
        model.Nodes.Select(node => node.Entity.Type).ShouldBe([typeof(UserEntity), typeof(UserNotificationEntity)]);
        GraphOrmEdge follows = model.Edges.Single(edge => edge.Entity?.Type == typeof(FollowsEntity));
        follows.From.Inverse.Name.ShouldBe("Following");
        follows.From.Name.ShouldBe("Follower");
        follows.To.Inverse.Name.ShouldBe("Followers");
        follows.To.Name.ShouldBe("Followed");
        SocialModel.Check(model);
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should name an edge after its class when no node leads to it")]
    public void Edge_WithoutNavigations_ShouldUseClassName()
        => Describe(model =>
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name, c => c.Location));
            model.Edge<RailRouteEntity>(route =>
            {
                route.From(r => r.Origin);
                route.To(r => r.Destination);
            });
        }).ShouldBe(
        [
            "(:City {name, locationLatitude, locationLongitude}) key (name, locationLatitude, locationLongitude)",
            "(:City)-[:RAIL_ROUTE {kilometers}]->(:City) key (from, to)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should make one edge of a many-to-many relationship")]
    public void Build_WithManyToMany_ShouldUseOneEdge()
        => Describe(model =>
        {
            model.Node<PostEntity>(post => post.HasMany(p => p.Tags).WithMany(t => t.Posts));
            model.Node<TagEntity>(tag => tag.HasKey(t => t.Name));
        }).ShouldBe(["(:Post {id}) key (id)", "(:Tag {name}) key (name)", "(:Post)-[:TAGS]->(:Tag)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should use the names the application chose")]
    public void Build_WithChosenNames_ShouldUseThem()
        => Describe(model =>
        {
            model.Node<CityEntity>("Place", city =>
            {
                city.HasKey(c => c.Name);
                city.Member(c => c.Location.Latitude).HasName("lat");
                city.Member(c => c.Location.Longitude).HasName("lon");
            });
            model.Edge<RailRouteEntity>(route =>
            {
                route.From(r => r.Origin);
                route.To(r => r.Destination);
            }).ToEdge("LEADS_TO");
            model.Node<CartEntity>(cart => cart.HasMany(c => c.Items).WithOne(i => i.Cart).ToEdge("HOLDS"));
            model.Node<CartItemEntity>(item => item.HasKey(i => i.Sku));
        }).ShouldBe(
        [
            "(:Place {name, lat, lon}) key (name)",
            "(:Cart {id}) key (id)",
            "(:CartItem {sku, quantity}) key (sku)",
            "(:Place)-[:LEADS_TO {kilometers}]->(:Place) key (from, to)",
            "(:Cart)-[:HOLDS]->(:CartItem)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should refuse an edge without both ends")]
    public void Edge_WithoutAnEnd_ShouldThrow()
    {
        Refuse(model => model.Edge<FollowsEntity>(follows => follows.From(f => f.Follower, u => u.Following)))
            .ShouldBe("FollowsEntity has no To end. An edge needs both.");
        Refuse(model => model.Edge<FollowsEntity>(follows => follows.To(f => f.Followed, u => u.Followers)))
            .ShouldBe("FollowsEntity has no From end. An edge needs both.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should refuse a node whose key is made of references")]
    public void Build_WithNodeKeyOfReferences_ShouldThrow()
        => Refuse(model =>
        {
            ConfigureUser(model);
            model.Node<FollowsEntity>(follows =>
            {
                follows.HasKey(f => f.Follower, f => f.Followed);
                follows.HasOne(f => f.Follower).WithMany(u => u.Following);
                follows.HasOne(f => f.Followed).WithMany(u => u.Followers);
            });
        }).ShouldBe("FollowsEntity.Follower cannot be part of a node's key, because a relationship becomes an edge. Declare FollowsEntity with Edge, or give it a key of its own.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should refuse an end that is not a property")]
    public void Edge_WithEndThatIsNoProperty_ShouldThrow() => Build(model => model.Edge<RailRouteEntity>(route =>
    {
        Should.Throw<ArgumentException>(() => route.From(r => new CityEntity()))
            .Message.ShouldBe("Select one property of RailRouteEntity in each lambda, as in entity => entity.Name.");
        Should.Throw<ArgumentException>(() => route.To(r => r.Destination, c => Array.Empty<RailRouteEntity>()))
            .Message.ShouldBe("Select one property of CityEntity in each lambda, as in entity => entity.Name.");
        ConfigureRoute(model, route);
    }));

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - GraphModelBuilder: Should refuse missing arguments")]
    public void Node_WithoutArguments_ShouldThrow() => Build(model =>
    {
        Should.Throw<ArgumentNullException>(() => model.Node<CityEntity>((string)null!));
        Should.Throw<ArgumentException>(() => model.Node<CityEntity>(" ", _ => { }));
        Should.Throw<ArgumentNullException>(() => model.Edge<RailRouteEntity>(null!));
        model.Edge<RailRouteEntity>(route =>
        {
            Should.Throw<ArgumentNullException>(() => route.From<CityEntity>(null!));
            Should.Throw<ArgumentNullException>(() => route.To<CityEntity>(null!));
            ConfigureRoute(model, route);
        }).ShouldSatisfyAllConditions(edge => Should.Throw<ArgumentException>(() => edge.ToEdge(" ")));
    });

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Node: Should accept a null configuration for either overload")]
    public void Node_WithNullCallback_ShouldUseConventions()
        => Describe(model =>
        {
            model.Node<CategoryEntity>(configure: null);
            model.Node<SimpleEntity>("Post", null);
            model.Edge<TripEntity>(ConfigureTrip);
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
        }).ShouldBe(
        [
            "(:Category {categoryId, title}) key (categoryId)",
            "(:Post {id}) key (id)",
            "(:City {name, locationLatitude, locationLongitude}) key (name)",
            "(:City)-[:TRIP {id, distance}]->(:City) key (id)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Edge: Should use an edge identifier before its ends and accept an explicit key")]
    public void Edge_WithIdentifier_ShouldRespectTheKeyChoice()
    {
        var implicitKey = Build(model =>
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
            model.Edge<TripEntity>(ConfigureTrip);
        });
        var explicitKey = Build(model =>
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
            model.Edge<TripEntity>(trip =>
            {
                trip.HasKey(t => t.Distance);
                trip.Member(t => t.Distance).HasName("km");
                ConfigureTrip(trip);
            });
        });

        implicitKey.Entities[1].Key.Single().Name.ShouldBe("Id");
        explicitKey.Entities[1].Key.Single().Name.ShouldBe("Distance");
        explicitKey.Edges.Single().Properties[1].Name.ShouldBe("km");
        explicitKey.ToString().ShouldEndWith("(:City)-[:TRIP {id, km}]->(:City) key (km)");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Edge: Should refuse another relationship to an edge class")]
    public void Build_WithExtraRelationship_ShouldIdentifyTheDeclaration()
        => Refuse(model =>
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
            model.Edge<TripEntity>(ConfigureTrip);
            model.Node<StationEntity>(station => station.HasOne(s => s.Trip).WithMany());
        }).ShouldBe("TripEntity is an edge, and an edge has two ends and no other relationship. StationEntity.Trip is one.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should check property names on nodes and edge classes")]
    public void Build_WithMatchingPropertyNames_ShouldRefuseDuplicates()
    {
        Refuse(model => model.Node<CategoryEntity>(category => category.Member(c => c.Title).HasName("categoryId")))
            .ShouldBe("CategoryEntity.CategoryId and CategoryEntity.Title are both stored as categoryId. Give one of them another name.");
        Refuse(model =>
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
            model.Edge<TripEntity>(trip =>
            {
                ConfigureTrip(trip);
                trip.Member(t => t.Distance).HasName("id");
            });
        }).ShouldBe("TripEntity.Id and TripEntity.Distance are both stored as id. Give one of them another name.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should allow the same edge name and distinguish property case")]
    public void Build_WithMatchingEdgeNames_ShouldAcceptBoth()
        => Describe(model =>
        {
            model.Node<CategoryEntity>(category => category.Member(c => c.Title).HasName("CategoryId"));
            model.Node<EditorEntity>(editor =>
            {
                editor.HasMany(e => e.Published).WithOne().ToEdge("EDITS");
                editor.HasMany(e => e.Drafts).WithOne().ToEdge("DRAFTS");
            });
            model.Node<ArticleEntity>(article => article.HasOne(a => a.Category).WithMany().ToEdge("EDITS"));
            model.Edge<TransferEntity>(transfer =>
            {
                transfer.From(t => t.Category);
                transfer.To(t => t.Editor);
            }).ToEdge("EDITS");
        }).ShouldBe(
        [
            "(:Category {categoryId, CategoryId}) key (categoryId)",
            "(:Editor {id}) key (id)",
            "(:Article {id, categoryId}) key (id)",
            "(:Editor)-[:EDITS]->(:Category)",
            "(:Editor)-[:DRAFTS]->(:Category)",
            "(:Article)-[:EDITS]->(:Category)",
            "(:Category)-[:EDITS]->(:Editor) key (from, to)"
        ]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should freeze nodes and both kinds of edge builders")]
    public void Build_WithRetainedBuilders_ShouldRefuseEveryGraphVerb()
    {
        GraphModelBuilder builder = new();
        GraphEdgeBuilder<TripEntity>? retained = null;
        GraphEdgeBuilder? simple = null;
        builder.Node<CityEntity>(city => city.HasKey(c => c.Name));
        var edge = builder.Edge<TripEntity>(trip =>
        {
            retained = trip;
            ConfigureTrip(trip);
        });
        builder.Node<ArticleEntity>(article => simple = article.HasOne(a => a.Category).WithMany());
        builder.Node<CategoryEntity>();

        builder.Build();

        Should.Throw<InvalidOperationException>(() => builder.Node<CartEntity>());
        Should.Throw<InvalidOperationException>(() => builder.Node<CartEntity>("Cart"));
        Should.Throw<InvalidOperationException>(() => builder.Edge<FollowsEntity>(ConfigureFollows));
        Should.Throw<InvalidOperationException>(() => retained!.From(t => t.Start));
        Should.Throw<InvalidOperationException>(() => retained!.To(t => t.Finish));
        Should.Throw<InvalidOperationException>(() => retained!.HasKey(t => t.Id));
        Should.Throw<InvalidOperationException>(() => retained!.Member(t => t.Distance));
        Should.Throw<InvalidOperationException>(() => edge.ToEdge("TRAVEL"));
        Should.Throw<InvalidOperationException>(() => simple!.ToEdge("CLASSIFIED"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Edge: Should use a prefixed identifier before the ends of an edge")]
    public void Edge_WithPrefixedIdentifier_ShouldUseItsIdentifier()
    {
        var model = Build(builder =>
        {
            builder.Node<CityEntity>(city => city.HasKey(c => c.Name));
            builder.Edge<JourneyEntity>(edge =>
            {
                edge.To(j => j.Finish);
                edge.From(j => j.Start);
            });
        });

        model.Entities[1].Key.Single().Name.ShouldBe("JourneyId");
    }

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should refuse two navigations with one edge name in the same direction")]
    public void Build_WithRepeatedEdge_ShouldIdentifyBothNavigations()
        => Refuse(model =>
        {
            model.Node<CategoryEntity>();
            model.Node<EditorEntity>(editor =>
            {
                editor.HasMany(e => e.Published).WithOne().ToEdge("EDITS");
                editor.HasMany(e => e.Drafts).WithOne().ToEdge("EDITS");
            });
        }).ShouldBe("EditorEntity.Published and EditorEntity.Drafts both use the edge EDITS. Name one of them with ToEdge.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should name both edge classes using the same name and nodes")]
    public void Build_WithRepeatedEdgeClasses_ShouldNameBothClasses()
        => Refuse(model =>
        {
            model.Edge<RailRouteEntity>(route => ConfigureRoute(model, route)).ToEdge("ROUTE");
            model.Edge<TripEntity>(ConfigureTrip).ToEdge("ROUTE");
        }).ShouldBe("RailRouteEntity and TripEntity both use the edge ROUTE. Name one of them with ToEdge.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should identify the target edge when one edge leads to another")]
    public void Build_WithEdgeToEdge_ShouldNameTheTarget()
        => Refuse(model =>
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
            model.Edge<TripEntity>(ConfigureTrip);
            model.Edge<ConnectionEntity>(connection =>
            {
                connection.From(c => c.Trip);
                connection.To(c => c.City);
            });
        }).ShouldBe("TripEntity is an edge, and an edge has two ends and no other relationship. ConnectionEntity.Trip is one.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Build: Should allow one edge name from a node to different classes")]
    public void Build_WithDifferentTargets_ShouldAllowTheSameEdgeName()
        => Describe(model =>
        {
            ConfigureUser(model);
            model.Edge<FollowsEntity>(ConfigureFollows).ToEdge("NOTIFICATIONS");
        })[2..].ShouldBe(["(:User)-[:NOTIFICATIONS]->(:UserNotification)", "(:User)-[:NOTIFICATIONS {since}]->(:User) key (from, to)"]);

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Edge: Should identify the extra property when an edge has three ends")]
    public void Edge_WithThirdEnd_ShouldIdentifyTheProperty()
        => Refuse(model =>
        {
            model.Node<CityEntity>(city => city.HasKey(c => c.Name));
            model.Edge<DetourEntity>(edge =>
            {
                edge.From(d => d.Stop);
                edge.From(d => d.Start);
                edge.To(d => d.Finish);
            });
        }).ShouldBe("DetourEntity is an edge, and an edge has two ends and no other relationship. DetourEntity.Stop is one.");

    [Fact(DisplayName = "Cohesion Test [Orm.Graph] - Edge: Should refuse an unused third relationship as soon as both ends are known")]
    public void Edge_WithUnusedRelationship_ShouldIdentifyThePropertyImmediately()
    {
        GraphModelBuilder model = new();

        Should.Throw<InvalidOperationException>(() => model.Edge<DetourEntity>(edge =>
        {
            edge.From(d => d.Start);
            edge.To(d => d.Finish);
        })).Message.ShouldBe("DetourEntity is an edge, and an edge has two ends and no other relationship. DetourEntity.Stop is one.");
    }

    private static void ConfigureTrip(GraphEdgeBuilder<TripEntity> trip)
    {
        trip.From(t => t.Start);
        trip.To(t => t.Finish);
    }

    internal static string Refuse(Action<GraphModelBuilder> configure)
        => Should.Throw<InvalidOperationException>(() => Build(configure)).Message;

    internal static void ConfigureUser(GraphModelBuilder model)
    {
        model.Node<UserEntity>(user => user.HasMany(u => u.Notifications).WithOne(n => n.User));
        model.Node<UserNotificationEntity>();
    }

    internal static void ConfigureFollows(GraphEdgeBuilder<FollowsEntity> follows)
    {
        follows.From(f => f.Follower, u => u.Following);
        follows.To(f => f.Followed, u => u.Followers);
    }

    private static void ConfigureRoute(GraphModelBuilder model, GraphEdgeBuilder<RailRouteEntity> route)
    {
        model.Node<CityEntity>(city => city.HasKey(c => c.Name));
        route.From(r => r.Origin);
        route.To(r => r.Destination);
    }

    internal static GraphOrmModel Build(Action<GraphModelBuilder> configure)
    {
        GraphModelBuilder builder = new();
        configure(builder);
        return (GraphOrmModel)builder.Build();
    }

    internal static string[] Describe(Action<GraphModelBuilder> configure) => Build(configure).ToString().Split(Environment.NewLine);
}
