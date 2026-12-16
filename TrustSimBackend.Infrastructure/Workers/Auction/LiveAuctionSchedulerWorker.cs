using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;

namespace TrustSimBackend.Infrastructure.Workers.Auction;

/// <summary>
/// Worker ưu tiên cao điều phối vòng đời phiên đấu giá trực tiếp (AUCTION_PRE_WARM, AUCTION_START, DUTCH_PRICE_DROP, AUCTION_END).
/// Tách biệt hoàn toàn khỏi DB Sync và các job hậu đấu giá để mở/đóng phiên đạt độ trễ tối thiểu.
/// </summary>
public sealed class LiveAuctionSchedulerWorker : DelayQueueWorkerBase
{
    private readonly WorkerScheduleSettings _schedules;

    public LiveAuctionSchedulerWorker(
        IServiceScopeFactory scopeFactory,
        IAuctionDelayQueueService delayQueue,
        ILogger<LiveAuctionSchedulerWorker> logger,
        IOptions<WorkerScheduleSettings> scheduleOptions)
        : base(scopeFactory, delayQueue, logger)
    {
        _schedules = scheduleOptions.Value;
    }

    protected override AuctionDelayQueueLane Lane => AuctionDelayQueueLane.Live;
    protected override string WorkerName => "LiveAuctionScheduler";
    protected override TimeSpan IdleWaitCap => TimeSpan.FromSeconds(_schedules.LiveSchedulerIdleWaitSeconds);
    protected override int MaxConcurrency => 8;
}
