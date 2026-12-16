using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Financial.DTOs.Responses;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Infrastructure.Services.Financial;

/// <summary>
/// Triển khai thuật toán kiểm toán và xác thực chuỗi khối Hash Chain 5 bước (Ledger Integrity Verifier Engine).
/// </summary>
public class LedgerIntegrityVerifier : ILedgerIntegrityVerifier
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly IFinancialSigningService _signingService;
    private readonly ILogger<LedgerIntegrityVerifier> _logger;
    private readonly QueryLimitSettings _queryLimits;

    public LedgerIntegrityVerifier(
        IUnitOfWork unitOfWork,
        IFinancialSigningService signingService,
        ILogger<LedgerIntegrityVerifier> logger,
        IOptions<QueryLimitSettings> queryLimitsOptions)
    {
        _unitOfWork = unitOfWork;
        _signingService = signingService;
        _logger = logger;
        _queryLimits = queryLimitsOptions.Value;
    }

    public async Task<LedgerIntegrityReportDto> VerifyChainAsync(
        long fromSequence = 1,
        int limit = 10000,
        CancellationToken cancellationToken = default)
    {
        var entries = await _unitOfWork.LedgerEntries.GetAllOrderedBySequenceAsync(fromSequence, limit, cancellationToken);
        return await EvaluateChainEntriesAsync(entries, cancellationToken);
    }

    public async Task<LedgerIntegrityReportDto> SimulateTamperedChainVerifyAsync(
        long targetSequence,
        decimal tamperedAmount,
        CancellationToken cancellationToken = default)
    {
        var entries = await _unitOfWork.LedgerEntries.GetAllOrderedBySequenceAsync(1, 10000, cancellationToken);
        var clonedEntries = entries.Select(entry => entry.SequenceNumber == targetSequence
            ? new LedgerEntry
            {
                Id = entry.Id,
                JournalId = entry.JournalId,
                WalletId = entry.WalletId,
                AccountType = entry.AccountType,
                EntryType = entry.EntryType,
                Amount = tamperedAmount,
                SequenceNumber = entry.SequenceNumber,
                PrevHash = entry.PrevHash,
                EntryHash = entry.EntryHash,
                Signature = entry.Signature,
                CreatedAt = entry.CreatedAt,
                Description = entry.Description
            }
            : entry).ToList();

        return await EvaluateChainEntriesAsync(clonedEntries, cancellationToken);
    }

    private async Task<LedgerIntegrityReportDto> EvaluateChainEntriesAsync(
        IReadOnlyList<LedgerEntry> entries,
        CancellationToken cancellationToken)
    {
        var sw = Stopwatch.StartNew();
        var report = new LedgerIntegrityReportDto
        {
            IsChainValid = true,
            IsSignatureValid = true
        };

        if (entries.Count == 0)
        {
            sw.Stop();
            report.ExecutionTimeMs = sw.ElapsedMilliseconds;
            return report;
        }

        long expectedSequence = entries[0].SequenceNumber;
        string expectedPrevHash = entries[0].SequenceNumber == 1
            ? LedgerHashHelper.GenesisPrevHash
            : entries[0].PrevHash;

        await EvaluateEntriesBatchAsync(entries, expectedSequence, expectedPrevHash, report, cancellationToken);

        sw.Stop();
        report.ExecutionTimeMs = sw.ElapsedMilliseconds;

        if (!report.IsChainValid || !report.IsSignatureValid)
        {
            _logger.LogWarning(
                "[Ledger Integrity] PHÁT HIỆN BẤT THƯỜNG! Chuỗi có {AnomalyCount} điểm đứt gãy trong tổng số {Total} mắt xích.",
                report.Anomalies.Count, report.TotalEntriesScanned);
        }

        return report;
    }

    private async Task<(long NextSequence, string NextPrevHash)> EvaluateEntriesBatchAsync(
        IReadOnlyList<LedgerEntry> entries,
        long expectedSequence,
        string expectedPrevHash,
        LedgerIntegrityReportDto report,
        CancellationToken cancellationToken)
    {
        foreach (var entry in entries)
        {
            report.TotalEntriesScanned++;

            // 1. Kiểm tra tính liên tục tuần tự (Sequence Number Monotonicity)
            if (entry.SequenceNumber != expectedSequence)
            {
                report.IsChainValid = false;
                report.Anomalies.Add(new ChainAnomalyDetail
                {
                    SequenceNumber = entry.SequenceNumber,
                    EntryId = entry.Id,
                    AnomalyType = "SEQUENCE_GAP",
                    Description = $"Gián đoạn số thứ tự mắt xích: Kỳ vọng {expectedSequence}, Thực tế {entry.SequenceNumber}.",
                    ExpectedValue = expectedSequence.ToString(),
                    ActualValue = entry.SequenceNumber.ToString()
                });
            }

            // 2. Kiểm tra liên kết mắt xích trước đó (Hash Chain Linkage)
            if (entry.SequenceNumber > 1 && entry.PrevHash != expectedPrevHash)
            {
                report.IsChainValid = false;
                report.Anomalies.Add(new ChainAnomalyDetail
                {
                    SequenceNumber = entry.SequenceNumber,
                    EntryId = entry.Id,
                    AnomalyType = "PREV_HASH_BROKEN",
                    Description = "Mắt xích liên kết PrevHash bị đứt gãy so với EntryHash của bản ghi trước đó.",
                    ExpectedValue = expectedPrevHash,
                    ActualValue = entry.PrevHash
                });
            }

            // 3. Tính toán lại mã băm SHA-256 để kiểm tra can thiệp sửa đổi dữ liệu (Tamper Detection)
            var rawPayload = LedgerHashHelper.BuildEntryPayload(
                entry.SequenceNumber,
                entry.JournalId,
                entry.AccountType,
                entry.EntryType,
                entry.Amount,
                entry.WalletId,
                entry.PrevHash,
                entry.CreatedAt);
            var recomputedHash = LedgerHashHelper.ComputeSha256Hex(rawPayload);

            if (!string.Equals(entry.EntryHash, recomputedHash, StringComparison.OrdinalIgnoreCase))
            {
                report.IsChainValid = false;
                report.Anomalies.Add(new ChainAnomalyDetail
                {
                    SequenceNumber = entry.SequenceNumber,
                    EntryId = entry.Id,
                    AnomalyType = "HASH_MISMATCH",
                    Description = $"Mã băm SHA-256 không khớp! Dữ liệu của bản ghi #{entry.SequenceNumber} đã bị can thiệp trái phép trực tiếp trong DB.",
                    ExpectedValue = recomputedHash,
                    ActualValue = entry.EntryHash
                });
            }

            // 4. Xác thực chữ ký số ECDsa P-256
            var isSignatureValid = await _signingService.VerifySignatureAsync(entry.EntryHash, entry.Signature, cancellationToken);
            if (!isSignatureValid)
            {
                report.IsSignatureValid = false;
                report.Anomalies.Add(new ChainAnomalyDetail
                {
                    SequenceNumber = entry.SequenceNumber,
                    EntryId = entry.Id,
                    AnomalyType = "SIGNATURE_INVALID",
                    Description = $"Chữ ký số ECDsa không hợp lệ hoặc đã bị giả mạo trên mắt xích #{entry.SequenceNumber}.",
                    ExpectedValue = "Hợp lệ theo Master Public Key",
                    ActualValue = "Không hợp lệ / Không khớp Public Key"
                });
            }

            expectedSequence = entry.SequenceNumber + 1;
            expectedPrevHash = entry.EntryHash;
        }

        return (expectedSequence, expectedPrevHash);
    }

    public async Task<LedgerIntegrityReportDto> GenerateFullAuditReportAsync(CancellationToken cancellationToken = default)
    {
        var sw = Stopwatch.StartNew();
        var report = new LedgerIntegrityReportDto
        {
            IsChainValid = true,
            IsSignatureValid = true
        };

        var entryBatchSize = _queryLimits.LedgerAuditEntryBatchSize;
        long lastSequence = 0;
        long expectedSequence = 1;
        string expectedPrevHash = LedgerHashHelper.GenesisPrevHash;

        decimal totalPlatformBank1010 = 0;
        decimal totalUserAvailable2010 = 0;
        decimal totalUserLocked2020 = 0;
        decimal totalPlatformEscrow2030 = 0;
        decimal totalPlatformFee4010 = 0;
        decimal totalPlatformPenalty4020 = 0;
        decimal totalAdminAdjustment5010 = 0;

        var walletBalances = new Dictionary<Guid, (decimal Available, decimal Locked)>();

        // 1. Quét toàn bộ LedgerEntries theo batch (không bị giới hạn 50.000 dòng)
        while (true)
        {
            var batch = await _unitOfWork.LedgerEntries.GetBatchAfterSequenceAsync(lastSequence, entryBatchSize, cancellationToken);
            if (batch.Count == 0) break;

            (expectedSequence, expectedPrevHash) = await EvaluateEntriesBatchAsync(
                batch,
                expectedSequence,
                expectedPrevHash,
                report,
                cancellationToken);

            foreach (var entry in batch)
            {
                var delta = entry.EntryType == LedgerEntryType.CREDIT ? entry.Amount : -entry.Amount;

                switch (entry.AccountType)
                {
                    case FinancialAccountType.EXTERNAL_GATEWAY_CLEARING:
                        totalPlatformBank1010 += entry.EntryType == LedgerEntryType.DEBIT ? entry.Amount : -entry.Amount;
                        break;

                    case FinancialAccountType.USER_AVAILABLE:
                        totalUserAvailable2010 += delta;
                        if (entry.WalletId.HasValue)
                        {
                            var current = walletBalances.GetValueOrDefault(entry.WalletId.Value);
                            walletBalances[entry.WalletId.Value] = (current.Available + delta, current.Locked);
                        }
                        break;

                    case FinancialAccountType.USER_LOCKED:
                        totalUserLocked2020 += delta;
                        if (entry.WalletId.HasValue)
                        {
                            var current = walletBalances.GetValueOrDefault(entry.WalletId.Value);
                            walletBalances[entry.WalletId.Value] = (current.Available, current.Locked + delta);
                        }
                        break;

                    case FinancialAccountType.PLATFORM_ESCROW:
                        totalPlatformEscrow2030 += delta;
                        break;

                    case FinancialAccountType.PLATFORM_FEE_REVENUE:
                        totalPlatformFee4010 += delta;
                        break;

                    case FinancialAccountType.PLATFORM_PENALTY_REVENUE:
                        totalPlatformPenalty4020 += delta;
                        break;

                    case FinancialAccountType.ADMIN_ADJUSTMENT:
                        totalAdminAdjustment5010 += entry.EntryType == LedgerEntryType.DEBIT ? entry.Amount : -entry.Amount;
                        break;
                }
            }

            lastSequence = batch[^1].SequenceNumber;
            if (batch.Count < entryBatchSize) break;
        }

        // 2. Kiểm tra cân bằng Nợ = Có và chữ ký số cấp chứng từ (LedgerJournals)
        await VerifyAllJournalsAsync(report, cancellationToken);

        // 3. Đối soát toàn bộ ví theo batch (không bị giới hạn 1.000 ví) và tự động LOCKED ví lệch số dư
        var walletBatchSize = _queryLimits.LedgerAuditWalletBatchSize;
        var walletSkip = 0;
        var hasLockedWallets = false;

        while (true)
        {
            var wallets = await _unitOfWork.Wallets.GetBatchAsync(walletSkip, walletBatchSize, cancellationToken);
            if (wallets.Count == 0) break;

            foreach (var wallet in wallets)
            {
                var (calculatedAvailable, calculatedLocked) = walletBalances.GetValueOrDefault(wallet.Id);

                var availDetail = new AccountReconciliationDetail
                {
                    AccountCode = "2010",
                    AccountName = $"USER_AVAILABLE (Ví #{wallet.Id.ToString()[..8]})",
                    WalletId = wallet.Id,
                    LedgerCalculatedBalance = calculatedAvailable,
                    SnapshotBalance = wallet.AvailableBalance
                };

                var lockedDetail = new AccountReconciliationDetail
                {
                    AccountCode = "2020",
                    AccountName = $"USER_LOCKED (Ví #{wallet.Id.ToString()[..8]})",
                    WalletId = wallet.Id,
                    LedgerCalculatedBalance = calculatedLocked,
                    SnapshotBalance = wallet.LockedBalance
                };

                bool isWalletUnbalanced = false;

                if (!availDetail.IsBalanced)
                {
                    report.IsBalanceReconciled = false;
                    report.Reconciliations.Add(availDetail);
                    isWalletUnbalanced = true;
                }

                if (!lockedDetail.IsBalanced)
                {
                    report.IsBalanceReconciled = false;
                    report.Reconciliations.Add(lockedDetail);
                    isWalletUnbalanced = true;
                }

                // Tự động chuyển sang LOCKED (lưu PreLockWalletStatus) để cô lập rủi ro mà không bị worker đấu giá ghi đè
                if (isWalletUnbalanced && wallet.WalletStatus != WalletStatus.LOCKED)
                {
                    wallet.Lock(
                        "[SYSTEM_AUDIT_LOCK] Phát hiện lệch số dư so với Sổ cái kép.",
                        "SYSTEM_AUDIT_AUTO_LOCK",
                        DateTime.UtcNow);
                    _unitOfWork.Wallets.Update(wallet);
                    hasLockedWallets = true;

                    _logger.LogWarning(
                        "[Ledger Audit] 🚨 PHÁT HIỆN LỆCH SỐ DƯ TÀI KHOẢN! Đã tự động KHÓA TOÀN PHẦN (LOCKED) ví '{WalletId}' (Available lệch: {AvailDiff:N0} ₫, Locked lệch: {LockedDiff:N0} ₫).",
                        wallet.Id, availDetail.Discrepancy, lockedDetail.Discrepancy);
                }
            }

            if (wallets.Count < walletBatchSize) break;
            walletSkip += wallets.Count;
        }

        if (hasLockedWallets)
        {
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        // 4. Kiểm tra phương trình kế toán toàn sàn:
        // TK 1010 (Tài sản thực tế tại Bank) + TK 5010 (Chi phí điều chỉnh quản trị) == Tổng nợ khách hàng (2010 + 2020 + 2030) + Lợi nhuận sàn còn lại (4010 + 4020)
        var totalCustomerFunds = totalUserAvailable2010 + totalUserLocked2020 + totalPlatformEscrow2030;
        var totalRetainedProfit = totalPlatformFee4010 + totalPlatformPenalty4020;
        report.IsAccountingEquationBalanced = Math.Abs((totalPlatformBank1010 + totalAdminAdjustment5010) - (totalCustomerFunds + totalRetainedProfit)) < 0.01m;

        sw.Stop();
        report.ExecutionTimeMs = sw.ElapsedMilliseconds;

        if (!report.IsChainValid || !report.IsSignatureValid)
        {
            _logger.LogWarning(
                "[Ledger Integrity] PHÁT HIỆN BẤT THƯỜNG! Chuỗi có {AnomalyCount} điểm đứt gãy trong tổng số {Total} mắt xích.",
                report.Anomalies.Count, report.TotalEntriesScanned);
        }

        return report;
    }

    private async Task VerifyAllJournalsAsync(LedgerIntegrityReportDto report, CancellationToken cancellationToken)
    {
        var journalBatchSize = _queryLimits.LedgerAuditJournalBatchSize;
        var skip = 0;

        while (true)
        {
            var journals = await _unitOfWork.LedgerJournals.GetBatchWithEntriesAsync(skip, journalBatchSize, cancellationToken);
            if (journals.Count == 0) break;

            report.TotalJournalsScanned += journals.Count;

            foreach (var journal in journals)
            {
                var orderedEntries = journal.Entries.OrderBy(e => e.SequenceNumber).ToList();
                var firstSeq = orderedEntries.FirstOrDefault()?.SequenceNumber ?? 0;

                var totalDebit = orderedEntries.Where(e => e.EntryType == LedgerEntryType.DEBIT).Sum(e => e.Amount);
                var totalCredit = orderedEntries.Where(e => e.EntryType == LedgerEntryType.CREDIT).Sum(e => e.Amount);

                if (orderedEntries.Count < 2 || totalDebit != totalCredit)
                {
                    report.IsChainValid = false;
                    report.Anomalies.Add(new ChainAnomalyDetail
                    {
                        SequenceNumber = firstSeq,
                        EntryId = journal.Id,
                        AnomalyType = "DOUBLE_ENTRY_UNBALANCED",
                        Description = $"Chứng từ '{journal.JournalCode}' mất cân bằng kế toán kép (Nợ: {totalDebit:N2}, Có: {totalCredit:N2}, Số dòng: {orderedEntries.Count}).",
                        ExpectedValue = $"Tổng Nợ == Tổng Có ({totalDebit:N2})",
                        ActualValue = $"Nợ {totalDebit:N2} / Có {totalCredit:N2}"
                    });
                }

                var journalPayload = LedgerHashHelper.BuildJournalPayload(
                    journal.JournalCode,
                    journal.TransactionType,
                    journal.TotalAmount,
                    journal.PostedAt,
                    orderedEntries.Count);
                var journalHash = LedgerHashHelper.ComputeSha256Hex(journalPayload);
                var isJournalSigValid = !string.IsNullOrWhiteSpace(journal.SignedHash)
                    && await _signingService.VerifySignatureAsync(journalHash, journal.SignedHash, cancellationToken);

                if (!isJournalSigValid)
                {
                    report.IsSignatureValid = false;
                    report.Anomalies.Add(new ChainAnomalyDetail
                    {
                        SequenceNumber = firstSeq,
                        EntryId = journal.Id,
                        AnomalyType = "JOURNAL_SIGNATURE_INVALID",
                        Description = $"Chữ ký số chứng từ '{journal.JournalCode}' không hợp lệ hoặc bị thiếu.",
                        ExpectedValue = "Hợp lệ theo Master Public Key",
                        ActualValue = string.IsNullOrWhiteSpace(journal.SignedHash) ? "Thiếu chữ ký" : "Không khớp Public Key"
                    });
                }
            }

            if (journals.Count < journalBatchSize) break;
            skip += journals.Count;
        }
    }
}
