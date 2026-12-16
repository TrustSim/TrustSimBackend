using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Filters;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence.Extensions;
using TrustSimBackend.Infrastructure.Persistence.SortMappings;

namespace TrustSimBackend.Infrastructure.Persistence.Repositories;

public class AuctionRepository : IAuctionRepository
{

    private readonly TrustSimDbContext _context;

    public AuctionRepository(TrustSimDbContext context)
    {
        _context = context;
    }

    public async Task<Auction?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.Auctions
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.PhonePrefix)
                    .ThenInclude(p => p!.SimCarrier)
            .Include(a => a.Author)
                .ThenInclude(u => u!.UserProfile)
            .Include(a => a.Author)
                .ThenInclude(u => u!.Wallet)
            .Include(a => a.AuctionRule)
            .Include(a => a.Participants)
                .ThenInclude(p => p.Deposits)
            .Include(a => a.Participants)
                .ThenInclude(p => p.UserAccount)
                    .ThenInclude(u => u!.Wallet)
            .Include(a => a.Bids)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted, cancellationToken);
    }

    public async Task<Auction?> GetFreshByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        _context.ChangeTracker.Clear();
        return await GetByIdAsync(id, cancellationToken);
    }

    public async Task<Auction?> GetDetailByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return await _context.Auctions
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.PhonePrefix)
                    .ThenInclude(p => p!.SimCarrier)
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.FormatRhythm)
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.SimCategoryMappings)
                    .ThenInclude(m => m.SimCategory)
            .Include(a => a.Author)
                .ThenInclude(u => u!.UserProfile)
            .Include(a => a.Author)
                .ThenInclude(u => u!.Wallet)
            .Include(a => a.AuctionRule)
            .Include(a => a.Participants)
                .ThenInclude(p => p.Deposits)
            .Include(a => a.Participants)
                .ThenInclude(p => p.UserAccount)
                    .ThenInclude(u => u!.Wallet)
            .Include(a => a.Bids)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted, cancellationToken);
    }

    public async Task<Auction?> GetByCodeAsync(string auctionCode, CancellationToken cancellationToken = default)
    {
        return await _context.Auctions
            .Include(a => a.SimNumber)
            .Include(a => a.Author)
            .Include(a => a.AuctionRule)
            .Include(a => a.Participants)
            .Include(a => a.Bids)
            .AsSplitQuery()
            .FirstOrDefaultAsync(a => a.AuctionCode == auctionCode && !a.IsDeleted, cancellationToken);
    }

    public async Task<(IReadOnlyList<Auction> Items, int TotalCount)> GetPagedAsync(
        AuctionQueryFilter filter,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Auctions
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.PhonePrefix)
                    .ThenInclude(p => p!.SimCarrier)
            .Include(a => a.Author)
                .ThenInclude(u => u!.UserProfile)
            .Include(a => a.AuctionRule)
            .Include(a => a.Participants)
            .Include(a => a.Bids)
            .AsSplitQuery()
            .Where(a => !a.IsDeleted);

        if (!string.IsNullOrWhiteSpace(filter.Keyword))
        {
            var clean = filter.Keyword.Trim();
            query = query.Where(a => a.AuctionCode.Contains(clean) || (a.SimNumber != null && a.SimNumber.PhoneNumber.Contains(clean)));
        }

        if (filter.Status.HasValue)
        {
            query = query.Where(a => a.AuctionStatus == filter.Status.Value);
        }

        if (filter.Type.HasValue)
        {
            query = query.Where(a => a.AuctionType == filter.Type.Value);
        }

        if (filter.AuthorId.HasValue)
        {
            query = query.Where(a => a.AuthorId == filter.AuthorId.Value);
        }

        if (filter.ParticipantId.HasValue)
        {
            query = query.Where(a => a.Participants.Any(p => p.UserAccountId == filter.ParticipantId.Value));
        }

        if (filter.CarrierId.HasValue)
        {
            query = query.Where(a => a.SimNumber != null && a.SimNumber.PhonePrefix != null && a.SimNumber.PhonePrefix.SimCarrierId == filter.CarrierId.Value);
        }

        if (filter.CategoryId.HasValue)
        {
            query = query.Where(a => a.SimNumber != null && a.SimNumber.SimCategoryMappings.Any(m => m.SimCategoryId == filter.CategoryId.Value));
        }

        if (filter.MinPrice.HasValue)
        {
            query = query.Where(a => a.CurrentPrice >= filter.MinPrice.Value);
        }

        if (filter.MaxPrice.HasValue)
        {
            query = query.Where(a => a.CurrentPrice <= filter.MaxPrice.Value);
        }

        query = query.ApplyDateRange(a => a.StartAt, filter.FromDate, filter.ToDate);
        query = query.ApplySafeSorting(AuctionSortMappings.Mappings, filter.SortBy, filter.SortOrder, defaultSortExpression: a => a.StartAt, defaultSortOrder: SortOrder.Desc);

        return await query.ToPagedTupleAsync(filter.PageIndex, filter.PageSize, cancellationToken);
    }

    public async Task<(IReadOnlyList<Auction> Items, int TotalCount)> GetPublicPagedAsync(
        int pageIndex,
        int pageSize,
        AuctionType? auctionType = null,
        AuctionStatus? status = null,
        Guid? carrierId = null,
        Guid? categoryId = null,
        string? search = null,
        decimal? minPrice = null,
        decimal? maxPrice = null,
        DateTime? startFrom = null,
        DateTime? startTo = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Auctions
            .Include(a => a.AuctionRule)
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.PhonePrefix)
                    .ThenInclude(p => p!.SimCarrier)
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.FormatRhythm)
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.SimCategoryMappings)
            .Where(a => !a.IsDeleted);

        if (status.HasValue)
        {
            query = query.Where(a => a.AuctionStatus == status.Value);
        }
        else
        {
            query = query.Where(a => a.AuctionStatus == AuctionStatus.SCHEDULE || a.AuctionStatus == AuctionStatus.ACTIVE);
        }

        if (auctionType.HasValue)
            query = query.Where(a => a.AuctionType == auctionType.Value);

        if (carrierId.HasValue)
            query = query.Where(a => a.SimNumber != null && a.SimNumber.PhonePrefix != null && a.SimNumber.PhonePrefix.SimCarrierId == carrierId.Value);

        if (categoryId.HasValue)
            query = query.Where(a => a.SimNumber != null && a.SimNumber.SimCategoryMappings.Any(m => m.SimCategoryId == categoryId.Value));

        if (!string.IsNullOrWhiteSpace(search))
        {
            var clean = search.Trim();
            query = query.Where(a => a.AuctionCode.Contains(clean) || (a.SimNumber != null && a.SimNumber.PhoneNumber.Contains(clean)));
        }

        if (minPrice.HasValue)
            query = query.Where(a => a.CurrentPrice >= minPrice.Value);

        if (maxPrice.HasValue)
            query = query.Where(a => a.CurrentPrice <= maxPrice.Value);

        if (startFrom.HasValue)
            query = query.Where(a => a.StartAt >= startFrom.Value);

        if (startTo.HasValue)
            query = query.Where(a => a.StartAt <= startTo.Value);

        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(a => a.StartAt)
            .Skip((pageIndex - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, totalCount);
    }

    public async Task<(IReadOnlyList<Auction> Items, int TotalCount)> GetMyAuctionsPagedAsync(
        Guid authorId,
        int pageIndex,
        int pageSize,
        AuctionStatus? status = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Auctions
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.PhonePrefix)
                    .ThenInclude(p => p!.SimCarrier)
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.FormatRhythm)
            .Where(a => !a.IsDeleted && a.AuthorId == authorId);

        if (status.HasValue)
            query = query.Where(a => a.AuctionStatus == status.Value);

        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(a => a.CreatedDate)
            .Skip((pageIndex - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, totalCount);
    }

    public async Task<(IReadOnlyList<Auction> Items, int TotalCount)> GetAdminPagedAsync(
        int pageIndex,
        int pageSize,
        AuctionType? auctionType = null,
        AuctionStatus? status = null,
        Guid? authorId = null,
        string? search = null,
        DateTime? startFrom = null,
        DateTime? startTo = null,
        CancellationToken cancellationToken = default)
    {
        var query = _context.Auctions
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.PhonePrefix)
                    .ThenInclude(p => p!.SimCarrier)
            .Include(a => a.SimNumber)
                .ThenInclude(s => s!.FormatRhythm)
            .Include(a => a.Author)
                .ThenInclude(u => u!.UserProfile)
            .Where(a => !a.IsDeleted);

        if (auctionType.HasValue)
            query = query.Where(a => a.AuctionType == auctionType.Value);

        if (status.HasValue)
            query = query.Where(a => a.AuctionStatus == status.Value);

        if (authorId.HasValue)
            query = query.Where(a => a.AuthorId == authorId.Value);

        if (!string.IsNullOrWhiteSpace(search))
        {
            var clean = search.Trim();
            query = query.Where(a => a.AuctionCode.Contains(clean) || (a.SimNumber != null && a.SimNumber.PhoneNumber.Contains(clean)));
        }

        if (startFrom.HasValue)
            query = query.Where(a => a.StartAt >= startFrom.Value);

        if (startTo.HasValue)
            query = query.Where(a => a.StartAt <= startTo.Value);

        var totalCount = await query.CountAsync(cancellationToken);
        var items = await query
            .OrderByDescending(a => a.CreatedDate)
            .Skip((pageIndex - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(cancellationToken);

        return (items, totalCount);
    }

    public async Task<bool> ExistsByCodeAsync(string auctionCode, CancellationToken cancellationToken = default)
    {
        return await _context.Auctions.AnyAsync(a => a.AuctionCode == auctionCode && !a.IsDeleted, cancellationToken);
    }

    public async Task<bool> ExistsActiveAuctionForSimAsync(Guid simNumberId, CancellationToken cancellationToken = default)
    {
        return await _context.Auctions.AnyAsync(a =>
            a.SimNumberId == simNumberId &&
            !a.IsDeleted &&
            (a.AuctionStatus == AuctionStatus.SCHEDULE || a.AuctionStatus == AuctionStatus.ACTIVE),
            cancellationToken);
    }

    public async Task<string> GenerateUniqueAuctionCodeAsync(CancellationToken cancellationToken = default)
    {
        string code;
        do
        {
            code = "AUC" + Random.Shared.Next(100000, 999999);
        } while (await ExistsByCodeAsync(code, cancellationToken));

        return code;
    }

    public async Task AddAsync(Auction auction, CancellationToken cancellationToken = default)
    {
        await _context.Auctions.AddAsync(auction, cancellationToken);
    }

    public void Update(Auction auction)
    {
        _context.Auctions.Update(auction);
    }

    public async Task<AuctionParticipant?> GetParticipantAsync(Guid auctionId, Guid userId, CancellationToken cancellationToken = default)
    {
        return await _context.AuctionParticipants
            .Include(p => p.Deposits)
            .Include(p => p.UserAccount)
            .FirstOrDefaultAsync(p => p.AuctionId == auctionId && p.UserAccountId == userId, cancellationToken);
    }

    public async Task<AuctionParticipant?> GetParticipantByIdAsync(Guid participantId, CancellationToken cancellationToken = default)
    {
        return await _context.AuctionParticipants
            .Include(p => p.Deposits)
            .Include(p => p.UserAccount)
            .FirstOrDefaultAsync(p => p.Id == participantId, cancellationToken);
    }

    public async Task<bool> HasOverlappingRegisteredAuctionAsync(Guid userId, DateTime startAt, DateTime endAt, Guid? excludeAuctionId = null, CancellationToken cancellationToken = default)
    {
        return await _context.AuctionParticipants
            .Include(p => p.Auction)
            .Where(p => p.UserAccountId == userId && (p.Status == ParticipantStatus.REGISTERED || p.Status == ParticipantStatus.DEPOSIT_PAID))
            .Where(p => p.Auction != null && p.AuctionId != excludeAuctionId && (p.Auction.AuctionStatus == AuctionStatus.SCHEDULE || p.Auction.AuctionStatus == AuctionStatus.ACTIVE))
            .AnyAsync(p => p.Auction!.StartAt < endAt && p.Auction.EndAt > startAt, cancellationToken);
    }

    public async Task<bool> HasActiveBuyerCommitmentAsync(Guid userId, Guid? excludeAuctionId = null, CancellationToken cancellationToken = default)
    {
        var hasActiveOrScheduledParticipation = await _context.AuctionParticipants
            .AnyAsync(p => p.UserAccountId == userId
                && (p.Status == ParticipantStatus.REGISTERED || p.Status == ParticipantStatus.DEPOSIT_PAID)
                && p.Auction != null
                && (!excludeAuctionId.HasValue || p.AuctionId != excludeAuctionId.Value)
                && (p.Auction.AuctionStatus == AuctionStatus.SCHEDULE || p.Auction.AuctionStatus == AuctionStatus.ACTIVE),
                cancellationToken);
        if (hasActiveOrScheduledParticipation) return true;

        return await _context.AuctionResults
            .AnyAsync(r => (!excludeAuctionId.HasValue || r.AuctionId != excludeAuctionId.Value)
                && (
                    (r.AuctionResultStatus == AuctionResultStatus.PENDING_PAYMENT
                        && r.Winner != null
                        && r.Winner.UserAccountId == userId)
                    || (r.AuctionResultStatus == AuctionResultStatus.RUNNER_UP_PENDING
                        && r.RunnerUpParticipant != null
                        && r.RunnerUpParticipant.UserAccountId == userId)
                ),
                cancellationToken);
    }

    public async Task AddParticipantAsync(AuctionParticipant participant, CancellationToken cancellationToken = default)
    {
        await _context.AuctionParticipants.AddAsync(participant, cancellationToken);
    }

    public void UpdateParticipant(AuctionParticipant participant)
    {
        _context.AuctionParticipants.Update(participant);
    }

    public async Task AddDepositAsync(AuctionDeposit deposit, CancellationToken cancellationToken = default)
    {
        await _context.AuctionDeposits.AddAsync(deposit, cancellationToken);
    }

    public async Task<AuctionResult?> GetResultByAuctionIdAsync(Guid auctionId, CancellationToken cancellationToken = default)
    {
        return await _context.AuctionResults
            .Include(r => r.Winner)
                .ThenInclude(w => w!.UserAccount)
            .Include(r => r.RunnerUpParticipant)
                .ThenInclude(p => p!.UserAccount)
            .Include(r => r.InitialWinner)
                .ThenInclude(w => w!.UserAccount)
            .FirstOrDefaultAsync(r => r.AuctionId == auctionId, cancellationToken);
    }

    public async Task<IReadOnlyList<AuctionResult>> GetPendingSettlementsForUserAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        return await _context.AuctionResults
            .Include(r => r.Auction)
                .ThenInclude(a => a!.SimNumber)
                    .ThenInclude(s => s!.PhonePrefix)
                        .ThenInclude(p => p!.SimCarrier)
            .Include(r => r.Auction)
                .ThenInclude(a => a!.AuctionRule)
            .Include(r => r.Winner)
                .ThenInclude(w => w!.Deposits)
            .Include(r => r.RunnerUpParticipant)
                .ThenInclude(p => p!.Deposits)
            .AsSplitQuery()
            .Where(r => 
                (r.AuctionResultStatus == AuctionResultStatus.PENDING_PAYMENT && r.Winner != null && r.Winner.UserAccountId == userId) ||
                (r.AuctionResultStatus == AuctionResultStatus.RUNNER_UP_PENDING && r.RunnerUpParticipant != null && r.RunnerUpParticipant.UserAccountId == userId) ||
                (r.AuctionResultStatus == AuctionResultStatus.PENDING_SELLER_CONFIRMATION && r.Auction != null && r.Auction.AuthorId == userId)
            )
            .OrderByDescending(r => r.CreatedDate)
            .ToListAsync(cancellationToken);
    }

    public async Task AddResultAsync(AuctionResult result, CancellationToken cancellationToken = default)
    {
        await _context.AuctionResults.AddAsync(result, cancellationToken);
    }

    public void UpdateResult(AuctionResult result)
    {
        _context.AuctionResults.Update(result);
    }
}

