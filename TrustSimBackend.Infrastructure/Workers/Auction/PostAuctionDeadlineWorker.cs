using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;

namespace TrustSimBackend.Infrastructure.Workers.Auction;

/// <summary>
/// Worker điều phối các mốc quá hạn hậu đấu giá (Thanh toán, Á quân, Duyệt bán, Ký hợp đồng, Chuyển nhượng, Thanh lý).
/// </summary>
public sealed class PostAuctionDeadlineWorker : DelayQueueWorkerBase
{
    private readonly WorkerScheduleSettings _schedules;

    public PostAuctionDeadlineWorker(
        IServiceScopeFactory scopeFactory,
        IAuctionDelayQueueService delayQueue,
        ILogger<PostAuctionDeadlineWorker> logger,
        IOptions<WorkerScheduleSettings> scheduleOptions)
        : base(scopeFactory, delayQueue, logger)
    {
        _schedules = scheduleOptions.Value;
    }

    protected override AuctionDelayQueueLane Lane => AuctionDelayQueueLane.PostAuction;
    protected override string WorkerName => "PostAuctionDeadlineWorker";
    protected override TimeSpan IdleWaitCap => TimeSpan.FromSeconds(_schedules.PostAuctionIdleWaitSeconds);
    protected override int MaxConcurrency => 4;
}
