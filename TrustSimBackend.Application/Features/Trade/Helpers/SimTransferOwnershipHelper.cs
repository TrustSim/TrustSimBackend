using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Trade.Helpers;

/// <summary>
/// Chuẩn hóa nghiệp vụ chuyển quyền sở hữu SIM, xác minh idempotent khi tái kích hoạt/retry
/// và điều kiện đưa SIM về trạng thái AVAILABLE sau khi hoàn tất giao dịch chuyển nhượng.
/// </summary>
public static class SimTransferOwnershipHelper
{
    public static async Task<SimOwnership> TransferOwnershipToBuyerAsync(
        IUnitOfWork unitOfWork,
        Guid simNumberId,
        Guid buyerId,
        string verificationMethod,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var activeOwnerships = (await unitOfWork.SimOwnerships.GetActiveOwnershipsBySimNumberIdAsync(simNumberId, cancellationToken))?.ToList()
            ?? new List<SimOwnership>();

        if (activeOwnerships.Count == 0)
        {
            var singleActive = await unitOfWork.SimOwnerships.GetActiveOwnershipBySimNumberIdAsync(simNumberId, cancellationToken);
            if (singleActive != null)
            {
                activeOwnerships.Add(singleActive);
            }
        }

        // 1. Kết thúc quyền sở hữu đang hoạt động của các chủ cũ (chỉ giữ duy nhất 1 chủ ACTIVE là người mua)
        foreach (var oldOwnership in activeOwnerships.Where(o => o.UserAccountId != buyerId))
        {
            oldOwnership.OwnershipStatus = OwnershipStatus.ENDED;
            unitOfWork.SimOwnerships.Update(oldOwnership);
        }

        var existingActiveBuyerOwnership = activeOwnerships.FirstOrDefault(o => o.UserAccountId == buyerId);
        if (existingActiveBuyerOwnership != null)
        {
            existingActiveBuyerOwnership.OwnershipStatus = OwnershipStatus.ACTIVE;
            existingActiveBuyerOwnership.AcquistionType = AcquistionType.AUCTION_TRANSFER;
            unitOfWork.SimOwnerships.Update(existingActiveBuyerOwnership);

            await EnsureVerifiedForOwnershipIdempotentAsync(
                unitOfWork,
                existingActiveBuyerOwnership.Id,
                verificationMethod,
                now,
                cancellationToken);

            return existingActiveBuyerOwnership;
        }

        // 2. Tạo bản ghi sở hữu mới ACTIVE cho người mua (bảo toàn lịch sử ENDED nếu người mua từng sở hữu SIM này trước đây)
        var newBuyerOwnership = new SimOwnership
        {
            Id = Guid.NewGuid(),
            SimNumberId = simNumberId,
            UserAccountId = buyerId,
            OwnershipStatus = OwnershipStatus.ACTIVE,
            AcquistionType = AcquistionType.AUCTION_TRANSFER
        };
        await unitOfWork.SimOwnerships.AddAsync(newBuyerOwnership, cancellationToken);

        await unitOfWork.SimVerifications.AddAsync(new SimVerification
        {
            Id = Guid.NewGuid(),
            SimOwnershipId = newBuyerOwnership.Id,
            VerificationStatus = VerificationStatus.VERIFIED,
            VerificationMethod = verificationMethod,
            RequestedAt = now,
            VerifiedAt = now
        }, cancellationToken);

        return newBuyerOwnership;
    }

    public static async Task EnsureVerifiedForOwnershipIdempotentAsync(
        IUnitOfWork unitOfWork,
        Guid simOwnershipId,
        string verificationMethod,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var existingVerifications = await unitOfWork.SimVerifications.GetByOwnershipIdAsync(simOwnershipId, cancellationToken);
        if (existingVerifications != null && existingVerifications.Any(v => v.VerificationStatus == VerificationStatus.VERIFIED))
        {
            return;
        }

        await unitOfWork.SimVerifications.AddAsync(new SimVerification
        {
            Id = Guid.NewGuid(),
            SimOwnershipId = simOwnershipId,
            VerificationStatus = VerificationStatus.VERIFIED,
            VerificationMethod = verificationMethod,
            RequestedAt = now,
            VerifiedAt = now
        }, cancellationToken);
    }

    /// <summary>
    /// Đưa SIM về trạng thái AVAILABLE sau chuyển nhượng nếu không bị đình chỉ và không còn phiên/giao dịch/tranh chấp nào khác giữ SIM.
    /// </summary>
    public static async Task<SimStatus> ResolvePostTransferSimStatusAsync(
        IUnitOfWork unitOfWork,
        SimNumber? simNumber,
        Guid completedTradeId,
        CancellationToken cancellationToken)
    {
        if (simNumber == null)
        {
            return SimStatus.AVAILABLE;
        }

        if (simNumber.SimStatus == SimStatus.SUSPENDED)
        {
            return SimStatus.SUSPENDED;
        }

        var hasOtherActiveAuction = unitOfWork.Auctions != null
            && await unitOfWork.Auctions.ExistsActiveAuctionForSimAsync(simNumber.Id, cancellationToken);

        var hasOtherActiveTradeOrHold = unitOfWork.TradeTransactions != null
            && await unitOfWork.TradeTransactions.HasActiveTradeOrDisputeHoldForSimAsync(simNumber.Id, completedTradeId, cancellationToken);

        if (!hasOtherActiveAuction && !hasOtherActiveTradeOrHold)
        {
            simNumber.SimStatus = SimStatus.AVAILABLE;
            unitOfWork.SimNumbers.Update(simNumber);
            return SimStatus.AVAILABLE;
        }

        return simNumber.SimStatus;
    }
}
