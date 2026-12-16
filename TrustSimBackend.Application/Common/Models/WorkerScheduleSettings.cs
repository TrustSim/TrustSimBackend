namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình chu kỳ chạy, độ trễ khởi động và ngưỡng backoff của các Background Workers.
/// </summary>
public class WorkerScheduleSettings
{
    public const string SectionName = "WorkerSchedules";

    public int LedgerAuditIntervalMinutes { get; set; } = 10;
    public int LedgerAuditInitialDelaySeconds { get; set; } = 30;
    public int AuctionDbSyncIntervalSeconds { get; set; } = 15;
    public int LiveSchedulerIdleWaitSeconds { get; set; } = 15;
    public int PostAuctionIdleWaitSeconds { get; set; } = 30;
    public int AuctionAlertPollSeconds { get; set; } = 2;
    public int HsmKeepAlivePingMinutes { get; set; } = 5;
    public int TransferProofOutboxLeaseMinutes { get; set; } = 2;
    public int TransferProofOutboxMaxBackoffSeconds { get; set; } = 60;
    public int ChatCleanupInitialDelaySeconds { get; set; } = 15;
    public int TradeReminderInitialDelaySeconds { get; set; } = 20;
}
