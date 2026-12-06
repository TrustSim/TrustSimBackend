using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.API.Hubs;
using TrustSimBackend.Application.Features.System.DTOs.Responses;

namespace TrustSimBackend.ApiTests;

public class RealtimeBusinessTests(ApiHost host) : IClassFixture<ApiHost>
{
    private HubConnection Connection(string hub, string? token = null) => new HubConnectionBuilder().WithUrl("https://localhost/hubs/" + hub, o => {
        o.Transports = HttpTransportType.LongPolling;
        o.HttpMessageHandlerFactory = _ => host.Server.CreateHandler();
        if (token != null) o.AccessTokenProvider = () => Task.FromResult<string?>(token);
    }).Build();

    [Fact]
    public async Task AuctionHub_RealHandshake_PublicFeedAndPrivateMailboxIsolation()
    {
        using var login = await host.Login("buyer"); var token = login.DefaultRequestHeaders.Authorization!.Parameter;
        await using var buyer = Connection("auction", token); await using var anonymous = Connection("auction");
        await buyer.StartAsync(); await anonymous.StartAsync();
        await anonymous.InvokeAsync("JoinListingFeed");
        await buyer.InvokeAsync("JoinPersonalNotificationFeed", host.Users["buyer"].ToString());
        await Assert.ThrowsAsync<HubException>(() => buyer.InvokeAsync("JoinPersonalNotificationFeed", host.Users["outsider"].ToString()));
        await Assert.ThrowsAsync<HubException>(() => anonymous.InvokeAsync("JoinPersonalNotificationFeed", host.Users["buyer"].ToString()));
        await buyer.InvokeAsync("LeavePersonalNotificationFeed", host.Users["buyer"].ToString());
        await anonymous.InvokeAsync("LeaveListingFeed");
        await buyer.StopAsync(); await buyer.StartAsync();
        await buyer.InvokeAsync("JoinAuctionGroup", Guid.NewGuid().ToString());
    }

    [Fact]
    public async Task ChatHub_RequiresJwtAndRejectsForeignConversationOverTransport()
    {
        using var scope = host.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<TrustSimDbContext>();
        await db.UserProfiles.ExecuteUpdateAsync(s => s.SetProperty(x => x.VerificationStatus, VerificationStatus.VERIFIED));
        using var buyerApi = await host.Login("buyer"); using var outsiderApi = await host.Login("outsider");
        var opened = await buyerApi.PostAsJsonAsync("/api/Chat/conversations/direct", new { targetUserId = host.Users["seller"] }); Assert.True(opened.IsSuccessStatusCode);
        var body = await opened.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(); var id = body.GetProperty("data").GetProperty("id").GetGuid().ToString();
        await using var anonymous = Connection("chat");
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => anonymous.StartAsync());
        await using var buyer = Connection("chat", buyerApi.DefaultRequestHeaders.Authorization!.Parameter);
        await using var outsider = Connection("chat", outsiderApi.DefaultRequestHeaders.Authorization!.Parameter);
        await buyer.StartAsync(); await outsider.StartAsync();
        await buyer.InvokeAsync("JoinConversation", id);
        await Assert.ThrowsAsync<HubException>(() => outsider.InvokeAsync("JoinConversation", id));
        await buyer.InvokeAsync("LeaveConversation", id);
    }

    [Fact]
    public async Task AuctionPrivateFeed_LogoutMustRevokeExistingConnection()
    {
        using var api = await host.Login("seller");
        await using var connection = Connection("auction", api.DefaultRequestHeaders.Authorization!.Parameter);
        await connection.StartAsync(); await connection.InvokeAsync("JoinPersonalNotificationFeed", host.Users["seller"].ToString());
        Assert.True((await api.PostAsync("/api/Auth/logout", null)).IsSuccessStatusCode);
        var error = await Record.ExceptionAsync(() => connection.InvokeAsync("JoinPersonalNotificationFeed", host.Users["seller"].ToString()));
        Assert.True(error is HubException || error is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized },
            $"Revoked connection must be denied by hub policy or HTTP 401; actual: {error?.GetType().Name ?? "invocation succeeded"}.");
    }

    [Fact]
    public async Task AuctionPrivateFeed_SecondInstanceMustReachSubscribedClient()
    {
        using var api = await host.Login("buyer");
        await using var connection = Connection("auction", api.DefaultRequestHeaders.Authorization!.Parameter);
        var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.On<NotificationDto>("ReceivePersonalNotification", _ => received.TrySetResult(true));
        await connection.StartAsync(); await connection.InvokeAsync("JoinPersonalNotificationFeed", host.Users["buyer"].ToString());
        var localHub = host.Services.GetRequiredService<IHubContext<AuctionHub, IAuctionHubClient>>();
        await localHub.Clients.Group("user_" + host.Users["buyer"].ToString("D")).ReceivePersonalNotification(new NotificationDto { Id = Guid.NewGuid(), UserId = host.Users["buyer"], Title = "Local transport baseline" });
        await received.Task.WaitAsync(TimeSpan.FromSeconds(5));
        received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var second = host.WithWebHostBuilder(_ => { });
        using var secondClient = second.CreateClient(); Assert.True((await secondClient.GetAsync("/api/Carriers")).IsSuccessStatusCode);
        var hub = second.Services.GetRequiredService<IHubContext<AuctionHub, IAuctionHubClient>>();
        await hub.Clients.Group("user_" + host.Users["buyer"].ToString("D")).ReceivePersonalNotification(new NotificationDto { Id = Guid.NewGuid(), UserId = host.Users["buyer"], Title = "Cross-instance test" });
        var completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(2)));
        Assert.True(completed == received.Task, "REALTIME-CROSS-INSTANCE: notification published on instance B did not reach a client subscribed on instance A.");
    }
}
