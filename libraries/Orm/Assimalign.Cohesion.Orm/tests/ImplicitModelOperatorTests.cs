using Shouldly;
using Xunit;

namespace Assimalign.Cohesion.Orm.Tests;

/// <summary>
/// Exercises the implicit conversions compiled into the application and into generic clients.
/// </summary>
public sealed class ImplicitModelOperatorTests
{
    [Fact(DisplayName = "Cohesion Test [Orm] - Convert: Should accept a model where an entity is expected")]
    public void Convert_WithModelArgument_ShouldSupplyAnEntity()
    {
        Mailbox mailbox = new() { Id = 17, Messages = [new Reply { Number = 3 }] };
        mailbox.Messages[0].Owner = mailbox;

        MailboxEntity entity = Accept(mailbox);
        Mailbox restored = entity;

        entity.Messages![0].ShouldBeOfType<ReplyEntity>().Number.ShouldBe(3);
        entity.Messages[0].Owner.ShouldBeSameAs(entity);
        restored.Messages![0].ShouldBeOfType<Reply>().Number.ShouldBe(3);
        restored.Messages[0].Owner.ShouldBeSameAs(restored);
        restored.Id.ShouldBe(17);

        static MailboxEntity Accept(MailboxEntity value) => value;
    }

    [Fact(DisplayName = "Cohesion Test [Orm] - Convert: Should convert both ways through the generic contract")]
    public void Convert_WithOperatorConstraint_ShouldPreserveNullsAndDerivedTypes()
    {
        var entity = ToEntity<Message, MessageEntity>(new Reply { Text = "Hello", Number = 2 });
        MessageEntity? missingEntity = (Message?)null;
        Message? missingModel = (MessageEntity?)null;

        entity.ShouldBeOfType<ReplyEntity>().Number.ShouldBe(2);
        ToModel<Message, MessageEntity>(entity).ShouldBeOfType<Reply>().Text.ShouldBe("Hello");
        missingEntity.ShouldBeNull();
        missingModel.ShouldBeNull();
    }

    private static TEntity ToEntity<T, TEntity>(T value) where TEntity : class, IOrmImplicitModelOperators<T, TEntity>, IOrmEntity<TEntity>
        => value;

    private static T ToModel<T, TEntity>(TEntity value) where TEntity : class, IOrmImplicitModelOperators<T, TEntity>, IOrmEntity<TEntity>
        => value;
}
