namespace TrustSimBackend.Application.Common.Models;

/// <summary>
/// Cấu hình kích thước trang phân trang, kích thước lô quét kiểm toán và export dữ liệu.
/// </summary>
public class QueryLimitSettings
{
    public const string SectionName = "QueryLimits";

    public int DefaultPageSize { get; set; } = 20;
    public int MaxPageSize { get; set; } = 100;
    public int ChatMessagesDefaultPageSize { get; set; } = 50;
    public int BroadcastNotificationBatchSize { get; set; } = 5000;
    public int AdminTradeExportMaxPageSize { get; set; } = 100000;
    public int LedgerAuditEntryBatchSize { get; set; } = 2000;
    public int LedgerAuditWalletBatchSize { get; set; } = 1000;
    public int LedgerAuditJournalBatchSize { get; set; } = 1000;
    public int ManualChainVerifyMaxLimit { get; set; } = 50000;
}
