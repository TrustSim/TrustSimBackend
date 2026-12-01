using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using TrustSimBackend.API.Hubs;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.AuctionAlerts;

public class AuctionPersonalFeedTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task PersonalFeed_ShouldRequireAuthenticatedOwner_ForJoinAndLeave(bool authenticated, bool ownRoom, bool leave)
    {
        var user = Guid.NewGuid();
        var context = new Mock<HubCallerContext>();
        var groups = new Mock<IGroupManager>();
        context.SetupGet(x => x.ConnectionId).Returns("test-connection");
        context.SetupGet(x => x.User).Returns(new ClaimsPrincipal(authenticated
            ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())], "Test") : new ClaimsIdentity()));
        var hub = new AuctionHub(NullLogger<AuctionHub>.Instance) { Context = context.Object, Groups = groups.Object };
        var requested = ownRoom ? user : Guid.NewGuid();
        Func<Task> action = () => leave ? hub.LeavePersonalNotificationFeed(requested.ToString().ToUpperInvariant())
            : hub.JoinPersonalNotificationFeed(requested.ToString().ToUpperInvariant());
        if (authenticated && ownRoom)
        {
            await action();
            if (leave) groups.Verify(x => x.RemoveFromGroupAsync("test-connection", $"user_{user:D}", It.IsAny<CancellationToken>()), Times.Once);
            else groups.Verify(x => x.AddToGroupAsync("test-connection", $"user_{user:D}", It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            await action.Should().ThrowAsync<HubException>();
            groups.VerifyNoOtherCalls();
        }
    }
}
