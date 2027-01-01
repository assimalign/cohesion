using Shouldly;
using Xunit;

using Assimalign.Cohesion.Connections.Tcp.Internal;

namespace Assimalign.Cohesion.Connections.Tcp.Tests;

public sealed class ReplyWaitsTests
{
    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Three slow replies in a row end the polling, however slow they are")]
    [InlineData(4)]
    [InlineData(1000)]
    public void Add_SlowReplies_ShouldEndPollingAfterThree(int polls)
    {
        // Arrange
        ReplyWaits waits = default;

        // Act and assert
        for (int i = 0; i < 3; i++)
        {
            waits.AreShort.ShouldBeTrue();
            waits.Add(polls * ReplyWaits.PollTicks);
        }

        waits.AreShort.ShouldBeFalse();
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - One slow reply among ten quick ones does not end the polling")]
    public void Add_OneSlowReplyInTen_ShouldKeepPolling()
    {
        // Arrange
        ReplyWaits waits = default;

        // Act and assert
        for (int i = 0; i < 1000; i++)
        {
            waits.Add(i % 10 == 0 ? 50 * ReplyWaits.PollTicks : ReplyWaits.PollTicks / 10);
            waits.AreShort.ShouldBeTrue();
        }
    }

    [Theory(DisplayName = "Cohesion Test [Connections.Tcp] - Replies that take most of a poll keep the polling, slower ones end it")]
    [InlineData(90, true)]
    [InlineData(110, false)]
    public void Add_RepliesNearThePoll_ShouldDecideByTheirMean(int percent, bool expected)
    {
        // Arrange
        ReplyWaits waits = default;

        // Act
        for (int i = 0; i < 100; i++)
        {
            waits.Add(percent * ReplyWaits.PollTicks / 100);
        }

        // Assert
        waits.AreShort.ShouldBe(expected);
    }

    [Fact(DisplayName = "Cohesion Test [Connections.Tcp] - About ten quick replies start the polling again")]
    public void Add_QuickReplies_ShouldStartPollingAgain()
    {
        // Arrange
        ReplyWaits waits = default;
        for (int i = 0; i < 1000; i++)
        {
            waits.Add(50 * ReplyWaits.PollTicks);
        }

        // Act
        int replies = 0;
        while (!waits.AreShort)
        {
            waits.Add(ReplyWaits.PollTicks / 10);
            replies++;
        }

        // Assert
        replies.ShouldBeInRange(9, 13);
    }
}
