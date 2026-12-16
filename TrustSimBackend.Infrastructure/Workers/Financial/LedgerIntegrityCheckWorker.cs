using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Infrastructure.Workers.Financial;

/// <summary>
/// Background Service tự động quét kiểm toán toàn vẹn Sổ cái kép &amp; Hash Chain định kỳ.
/// </summary>
public class LedgerIntegrityCheckWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<LedgerIntegrityCheckWorker> _logger;
    private readonly WorkerScheduleSettings _schedules;

    public LedgerIntegrityCheckWorker(
        IServiceScopeFactory scopeFactory,
        ILogger<LedgerIntegrityCheckWorker> logger,
        IOptions<WorkerScheduleSettings> scheduleOptions)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _schedules = scheduleOptions.Value;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "[Ledger Integrity Worker] Background verifier started. Auditing every {interval} minutes.",
            _schedules.LedgerAuditIntervalMinutes);

        await Task.Delay(TimeSpan.FromSeconds(_schedules.LedgerAuditInitialDelaySeconds), stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = _scopeFactory.CreateScope();
                var verifier = scope.ServiceProvider.GetRequiredService<ILedgerIntegrityVerifier>();
                var report = await verifier.GenerateFullAuditReportAsync(stoppingToken);

                if (!report.IsChainValid || !report.IsSignatureValid || !report.IsBalanceReconciled)
                {
                    _logger.LogCritical(
                        "[Ledger Integrity Worker] 🚨 BÁO ĐỘNG ĐỎ: Phát hiện bất thường toàn vẹn tài chính! ChainValid={Chain}, SigValid={Sig}, BalanceReconciled={Bal}, Anomalies={Count}",
                        report.IsChainValid, report.IsSignatureValid, report.IsBalanceReconciled, report.Anomalies.Count);
                }
                else
                {
                    _logger.LogInformation(
                        "[Ledger Integrity Worker] ✅ Kiểm toán tài chính HOÀN HẢO: {Total} mắt xích toàn vẹn, số dư toàn sàn khớp 100% ({Time}ms).",
                        report.TotalEntriesScanned, report.ExecutionTimeMs);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "[Ledger Integrity Worker] Lỗi xảy ra trong quá trình quét kiểm toán sổ cái định kỳ.");
            }

            await Task.Delay(TimeSpan.FromMinutes(_schedules.LedgerAuditIntervalMinutes), stoppingToken);
        }

        _logger.LogInformation("[Ledger Integrity Worker] Background verifier stopped.");
    }
}
