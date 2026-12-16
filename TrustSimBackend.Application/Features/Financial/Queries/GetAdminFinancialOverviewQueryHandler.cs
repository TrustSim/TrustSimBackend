using MediatR;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Financial.DTOs.Requests;
using TrustSimBackend.Application.Features.Financial.DTOs.Responses;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Financial.Queries;

/// <summary>
/// Handler xử lý truy vấn báo cáo tổng quan tài chính sàn dành cho Admin Dashboard.
/// </summary>
public class GetAdminFinancialOverviewQueryHandler : IRequestHandler<GetAdminFinancialOverviewQuery, AdminFinancialOverviewDto>
{
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILedgerIntegrityVerifier _ledgerIntegrityVerifier;
    private readonly QueryLimitSettings _queryLimits;

    public GetAdminFinancialOverviewQueryHandler(
        IUnitOfWork unitOfWork,
        ILedgerIntegrityVerifier ledgerIntegrityVerifier,
        IOptions<QueryLimitSettings> queryLimitsOptions)
    {
        _unitOfWork = unitOfWork;
        _ledgerIntegrityVerifier = ledgerIntegrityVerifier;
        _queryLimits = queryLimitsOptions.Value;
    }

    public async Task<AdminFinancialOverviewDto> Handle(GetAdminFinancialOverviewQuery request, CancellationToken cancellationToken)
    {
        decimal totalBankBalance = 0;
        decimal userAvailable = 0;
        decimal userLocked = 0;
        decimal platformEscrow = 0;
        decimal totalAdminAdjustment5010 = 0;

        decimal totalFeeRevenueCollected = 0;
        decimal totalPenaltyRevenueCollected = 0;
        decimal totalProfitWithdrawn = 0;

        var batchSize = _queryLimits.LedgerAuditEntryBatchSize;
        long lastSequence = 0;

        while (true)
        {
            var batch = await _unitOfWork.LedgerEntries.GetBatchAfterSequenceAsync(lastSequence, batchSize, cancellationToken);
            if (batch.Count == 0) break;

            foreach (var entry in batch)
            {
                var delta = entry.EntryType == LedgerEntryType.CREDIT ? entry.Amount : -entry.Amount;

                switch (entry.AccountType)
                {
                    case FinancialAccountType.EXTERNAL_GATEWAY_CLEARING:
                        totalBankBalance += entry.EntryType == LedgerEntryType.DEBIT ? entry.Amount : -entry.Amount;
                        break;

                    case FinancialAccountType.USER_AVAILABLE:
                        userAvailable += delta;
                        break;

                    case FinancialAccountType.USER_LOCKED:
                        userLocked += delta;
                        break;

                    case FinancialAccountType.PLATFORM_ESCROW:
                        platformEscrow += delta;
                        break;

                    case FinancialAccountType.PLATFORM_FEE_REVENUE:
                        if (entry.EntryType == LedgerEntryType.CREDIT)
                        {
                            totalFeeRevenueCollected += entry.Amount;
                        }
                        else if (entry.EntryType == LedgerEntryType.DEBIT)
                        {
                            totalProfitWithdrawn += entry.Amount;
                        }
                        break;

                    case FinancialAccountType.PLATFORM_PENALTY_REVENUE:
                        if (entry.EntryType == LedgerEntryType.CREDIT)
                        {
                            totalPenaltyRevenueCollected += entry.Amount;
                        }
                        else if (entry.EntryType == LedgerEntryType.DEBIT)
                        {
                            totalProfitWithdrawn += entry.Amount;
                        }
                        break;

                    case FinancialAccountType.ADMIN_ADJUSTMENT:
                        totalAdminAdjustment5010 += entry.EntryType == LedgerEntryType.DEBIT ? entry.Amount : -entry.Amount;
                        break;
                }
            }

            lastSequence = batch[^1].SequenceNumber;
            if (batch.Count < batchSize) break;
        }

        var totalCustomerFunds = userAvailable + userLocked + platformEscrow;
        var totalGrossRevenue = totalFeeRevenueCollected + totalPenaltyRevenueCollected;
        var availableProfit = totalGrossRevenue - totalProfitWithdrawn;

        // Kiểm tra nhanh tính toàn vẹn chuỗi khối
        var chainVerifyResult = await _ledgerIntegrityVerifier.VerifyChainAsync(1, 10000, cancellationToken);

        // Phương trình kế toán: (Tiền Bank 1010 + Điều chỉnh 5010) == Tiền nợ khách hàng + Lợi nhuận sàn còn lại
        var isBalanced = Math.Abs((totalBankBalance + totalAdminAdjustment5010) - (totalCustomerFunds + availableProfit)) < 0.01m;

        return new AdminFinancialOverviewDto
        {
            TotalBankBalance = totalBankBalance,
            UserObligations = new CustomerFundsBreakdownDto
            {
                UserAvailableBalance = userAvailable,
                UserLockedBalance = userLocked,
                PlatformEscrowBalance = platformEscrow,
                TotalCustomerFunds = totalCustomerFunds
            },
            PlatformRevenue = new PlatformRevenueBreakdownDto
            {
                TotalFeeRevenueCollected = totalFeeRevenueCollected,
                TotalPenaltyRevenueCollected = totalPenaltyRevenueCollected,
                TotalGrossRevenue = totalGrossRevenue,
                TotalProfitWithdrawn = totalProfitWithdrawn,
                AvailableProfitForWithdrawal = availableProfit
            },
            TotalAdminAdjustment = totalAdminAdjustment5010,
            Integrity = new FinancialIntegritySummaryDto
            {
                IsAccountingEquationBalanced = isBalanced,
                IsChainValid = chainVerifyResult.IsChainValid && chainVerifyResult.IsSignatureValid,
                LastAuditedAt = DateTime.UtcNow
            }
        };
    }
}
