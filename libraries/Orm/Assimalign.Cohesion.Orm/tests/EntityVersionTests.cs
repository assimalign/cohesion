using System;
using System.Linq;

using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

public class EntityVersionTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - HasVersion: Should keep the value, and the last one of several")]
    public void HasVersion_WithNumber_ShouldKeepTheValue()
    {
        TestModel model = TestModel.Build(builder =>
        {
            builder.Entity<TaskEntity>(task =>
            {
                task.HasVersion(t => t.Version);
                task.HasVersion(t => t.Revision);
            });
            builder.Entity<UrgentTaskEntity>(task => task.HasVersion(t => t.Version));
            builder.Entity<BlogEntity>();
        });

        model.Entities.Select(entity => entity.Version?.Name).ShouldBe(["Revision", "Version", null]);
        model.Entities[0].Version.ShouldBeSameAs(model.Entities[0].Values.Single(value => value.Name == "Revision"));
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - HasVersion: Should refuse a value that cannot count")]
    public void HasVersion_WithOtherValue_ShouldThrow() => new TestModelBuilder().Entity<TaskEntity>(task =>
    {
        const string advice = "Select a property of TaskEntity itself that has a setter, is stored as int or long and cannot be null. (Parameter 'version')";
        Should.Throw<ArgumentException>(() => task.HasVersion(t => t.Optional)).Message.ShouldBe($"TaskEntity.Optional cannot be the version. {advice}");
        Should.Throw<ArgumentException>(() => task.HasVersion(t => t.Small)).Message.ShouldBe($"TaskEntity.Small cannot be the version. {advice}");
        Should.Throw<ArgumentException>(() => task.HasVersion(t => t.State.Number)).Message.ShouldBe($"TaskEntity.State.Number cannot be the version. {advice}");
        Should.Throw<ArgumentException>(() => task.HasVersion(t => t.State)).Message.ShouldStartWith("TaskEntity.State is not one stored value.");
        Should.Throw<ArgumentNullException>(() => task.HasVersion(null!));
    });

    [Fact(DisplayName = "Cohesion Test [Orm] - HasVersion: Should refuse a part of the key")]
    public void Build_WithVersionInKey_ShouldThrow()
    {
        TestModelBuilder builder = new();
        builder.Entity<TaskEntity>(task => task.HasVersion(t => t.Id));

        Should.Throw<InvalidOperationException>(() => builder.Build()).Message.ShouldBe(
            "TaskEntity.Id cannot be the version and a part of the key, because every change gives it another value.");
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - HasVersion: Should be the one of the base for a class that is stored with it")]
    public void HasVersion_WithBase_ShouldBelongToTheBase()
    {
        TestModelBuilder builder = new(storesDerivedWithBase: true);
        var task = builder.Entity<TaskEntity>();
        var urgent = builder.Entity<UrgentTaskEntity>();
        task.HasVersion(t => t.Version);

        Should.Throw<InvalidOperationException>(() => urgent.HasVersion(t => t.Level)).Message.ShouldBe(
            "UrgentTaskEntity has the version of TaskEntity. Declare the version on TaskEntity, or give UrgentTaskEntity a name of its own.");
        Should.Throw<ArgumentException>(() => urgent.HasVersion(t => t.Version)).Message.ShouldStartWith("UrgentTaskEntity.Version belongs to TaskEntity");
        IOrmModel model = builder.Build();

        model.Entities[1].Version.ShouldNotBeNull().ShouldBeSameAs(model.Entities[0].Version);
    }
}

internal sealed record TaskState(string Name, int Number);

[OrmEntity]
internal partial class TaskEntity
{
    public int Id { get; set; }

    public long Version { get; set; }

    public OrderNumber Revision { get; set; }

    public int? Optional { get; set; }

    public short Small { get; set; }

    public TaskState State { get; set; } = new(string.Empty, 0);
}

[OrmEntity]
internal sealed partial class UrgentTaskEntity : TaskEntity
{
    public int Level { get; set; }
}
