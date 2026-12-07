using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.System;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Persistence;

public sealed partial class DemoDbSeeder
{
    private PhonePrefix[] prefixes = [];
    private Guid[] categories = [];

    private async Task SeedMarketplaceAsync()
    {
        prefixes = await db.PhonePrefixes.Include(prefix => prefix.SimCarrier)
            .OrderBy(prefix => prefix.PrefixValue).ToArrayAsync();
        categories = await db.SimCategories.OrderBy(category => category.Id).Select(category => category.Id).ToArrayAsync();

        for (var index = 0; index < 150; index++)
        {
            var seller = MarketUser(index % 14);
            var code = $"DEMO-M{index + 1:D3}";
            var price = 1_000_000 + index % 20 * 300_000;
            var sim = AddSim(code, index, seller, price);
            if (index >= 72)
                continue;

            var dutch = index % 3 == 2;
            var status = index < 20 ? AuctionStatus.ACTIVE
                : index < 36 ? AuctionStatus.SCHEDULE
                : index < 64 ? AuctionStatus.END : AuctionStatus.CANCELLED;
            var start = status switch
            {
                AuctionStatus.ACTIVE => now.AddMinutes(-3 - index),
                AuctionStatus.SCHEDULE => now.AddMinutes(8 + (index - 20) * 4),
                _ => now.AddDays(-2 - index % 25)
            };
            var end = status == AuctionStatus.ACTIVE ? now.AddMinutes(75 + index * 3) : start.AddHours(2);
            var auction = AddAuction(code, sim, seller, dutch ? AuctionType.DUTCH : AuctionType.ENGLISH,
                status, price, dutch ? price * 0.7m : price, start, end);

            if (status == AuctionStatus.CANCELLED)
            {
                AddResult(auction, null, null, 0, 0, AuctionResultStatus.NO_WINNER);
                continue;
            }

            await SaveAndLockSellerAsync(auction, seller);
            var participants = status == AuctionStatus.SCHEDULE
                ? index switch { < 26 => 1, < 30 => 2, < 32 => 3, _ => 0 }
                : 4 + index % 3;
            var bidders = new List<(string User, AuctionParticipant Participant)>();
            for (var n = 0; n < participants; n++)
            {
                var user = MarketUser(14 + (index + n) % 32);
                var participant = await JoinAsync(auction, user);
                bidders.Add((user, participant));
            }

            if (status != AuctionStatus.SCHEDULE && !dutch)
            {
                var count = 16 + index % 7;
                for (var bid = 0; bid < count; bid++)
                    AddBid(auction, bidders[bid % bidders.Count].Participant, price + (bid + 1) * 100_000,
                        start.AddSeconds(bid * 3 + 1));
                if (status == AuctionStatus.END)
                    await CloseMarketplaceAsync(auction, bidders, count, index);
            }
            else if (status == AuctionStatus.END)
            {
                AddBid(auction, bidders[0].Participant, price - 100_000, end.AddMinutes(-1));
                await CloseMarketplaceAsync(auction, bidders, 1, index);
            }

            await db.SaveChangesAsync();
        }
        await db.SaveChangesAsync();
    }

    private SimNumber AddSim(string code, int index, string seller, decimal price)
    {
        var prefix = prefixes[index % prefixes.Length];
        string[] suffixes = ["6868", "8888", "7979", "9999", "5678", "8386", "2626", "6688", "1234", "3636"];
        var sim = new SimNumber
        {
            Id = Id($"sim:{code}"), PhonePrefixId = prefix.Id,
            PhoneNumber = $"{prefix.PrefixValue}{index:D3}{suffixes[index % suffixes.Length]}",
            Price = price
        };
        db.SimNumbers.Add(sim);
        AddOwnership(sim, seller, $"initial:{code}");
        if (categories.Length > 0)
            sim.SimCategoryMappings.Add(new SimCategoryMapping
            {
                SimNumberId = sim.Id, SimCategoryId = categories[index % categories.Length]
            });
        return sim;
    }

    private SimOwnership AddOwnership(SimNumber sim, string user, string key)
    {
        var ownership = new SimOwnership
        {
            Id = Id($"ownership:{key}"), UserAccountId = Id($"user:{user}"),
            SimNumber = sim, OwnershipStatus = OwnershipStatus.ACTIVE
        };
        ownership.SimVerifications.Add(new SimVerification
        {
            Id = Id($"verification:{key}"), VerificationStatus = VerificationStatus.VERIFIED,
            VerifiedAt = now, VerificationMethod = "DEMO"
        });
        db.SimOwnerships.Add(ownership);
        return ownership;
    }

    private Auction AddAuction(string code, SimNumber sim, string seller, AuctionType type, AuctionStatus status,
        decimal startPrice, decimal reserve, DateTime start, DateTime end)
    {
        sim.SimStatus = status == AuctionStatus.CANCELLED ? SimStatus.AVAILABLE : SimStatus.IN_AUCTION;
        var auction = new Auction
        {
            Id = Id($"auction:{code}"), AuctionCode = code, AuctionType = type, AuctionStatus = status,
            SimNumber = sim, AuthorId = Id($"user:{seller}"), StartingPrice = startPrice,
            CurrentPrice = startPrice, ReservePrice = reserve, LockVersion = 1,
            RegistrationStartAt = start.AddDays(-2), RegistrationEndAt = start, StartAt = start, EndAt = end,
            AuctionRule = new AuctionRule
            {
                Id = Id($"rules:{code}"), DepositAmount = 200_000, SellerDepositAmount = 300_000,
                MinimumBidIncrement = 100_000, MarginPercentage = 0.1m, MaxStepMultiplier = 10,
                DutchDecreaseAmount = 10_000, DutchDecreaseIntervalSeconds = 90,
                ExtensionThresholdSeconds = 30, ExtensionDurationSeconds = 30,
                MaximumBidCountPerMinute = 10, MaximumBidCountPerParticipant = 100,
                MinimumUniqueBiddersForRunnerUp = 2, RequireSellerApprovalForRunnerUp = true
            }
        };
        db.Auctions.Add(auction);
        return auction;
    }

    private async Task SaveAndLockSellerAsync(Auction auction, string seller)
    {
        await db.SaveChangesAsync();
        var wallet = wallets[seller];
        var amount = auction.AuctionRule!.SellerDepositAmount;
        await RecordAsync(wallet, amount, AuctionTransactionType.AUCTION_DEPOSIT_LOCK,
            () => ledger.PostSellerListingDepositLockAsync(wallet.Id, amount, auction.Id), auction.Id);
    }

    private async Task<AuctionParticipant> JoinAsync(Auction auction, string user)
    {
        var participant = new AuctionParticipant
        {
            Id = Id($"participant:{auction.AuctionCode}:{user}"), Auction = auction, UserAccountId = Id($"user:{user}"),
            JoinedAt = auction.StartAt.AddMinutes(-2) < now ? auction.StartAt.AddMinutes(-2) : now,
            Status = ParticipantStatus.DEPOSIT_PAID
        };
        db.AuctionParticipants.Add(participant);
        await db.SaveChangesAsync();
        await LockDepositAsync(auction, participant, user, auction.AuctionRule!.DepositAmount, false);
        return participant;
    }

    private async Task LockDepositAsync(Auction auction, AuctionParticipant participant, string user, decimal amount, bool progressive)
    {
        var wallet = wallets[user];
        var id = Id($"deposit:{participant.Id}:{progressive}");
        var transactionId = Id($"lock:{id}");
        var deposit = new AuctionDeposit
        {
            Id = id, AuctionParticipant = participant, AuctionTransactionId = transactionId,
            DepositCode = $"DP-{id:N}", DepositAmount = amount,
            DepositType = progressive ? DepositType.PROGRESSIVE_ADDITIONAL : DepositType.INITIAL,
            DepositStatus = DepositStatus.LOCKED
        };
        db.AuctionDeposits.Add(deposit);
        await RecordAsync(wallet, amount,
            progressive ? AuctionTransactionType.AUCTION_PROGRESSIVE_DEPOSIT_LOCK : AuctionTransactionType.AUCTION_DEPOSIT_LOCK,
            () => progressive
                ? ledger.PostAuctionProgressiveDepositLockAsync(wallet.Id, amount, id, auction.Id)
                : ledger.PostAuctionDepositLockAsync(wallet.Id, amount, id), auction.Id, transactionId: transactionId);
    }

    private void AddBid(Auction auction, AuctionParticipant bidder, decimal amount, DateTime at)
    {
        var previous = db.Bids.Local.LastOrDefault(bid => bid.AuctionId == auction.Id && bid.Status == BidStatus.ACCEPTED);
        if (previous != null)
            previous.Status = BidStatus.OUTBIB;
        db.Bids.Add(new Bid
        {
            Id = Id($"bid:{auction.AuctionCode}:{amount}"), Auction = auction, Participant = bidder,
            BidAmount = amount, Status = BidStatus.ACCEPTED, PlacedAt = at
        });
        auction.CurrentPrice = amount;
        auction.LockVersion++;
        bidder.AcceptedBidCount++;
    }

    private AuctionResult AddResult(Auction auction, AuctionParticipant? winner, AuctionParticipant? runner,
        decimal price, decimal runnerPrice, AuctionResultStatus status, DateTime? deadline = null)
    {
        var result = new AuctionResult
        {
            Id = Id($"result:{auction.AuctionCode}"), Auction = auction, Winner = winner,
            InitialWinner = winner, InitialWinningPrice = winner == null ? null : price,
            RunnerUpParticipant = runner, RunnerUpFinalPrice = runner == null ? null : runnerPrice,
            PriceGapRatio = runnerPrice > 0 ? price / runnerPrice : null,
            UniqueBiddersCount = auction.Participants.Count(participant => participant.AcceptedBidCount > 0),
            FinalPrice = price, AuctionResultStatus = status, PaymentDeadline = deadline,
            DeterminedAt = auction.EndAt, ConfirmedAt = auction.EndAt,
            WinType = winner == null ? AuctionWinType.NONE
                : auction.AuctionType == AuctionType.DUTCH ? AuctionWinType.DUTCH_BUY_NOW : AuctionWinType.ORIGINAL_WINNER
        };
        db.AuctionResults.Add(result);
        if (winner != null)
        {
            db.Notifications.Add(new Notification
            {
                Id = Id($"notification:{auction.AuctionCode}"), UserId = winner.UserAccountId,
                Title = "Kết quả đấu giá", Content = $"Phiên {auction.AuctionCode} đã kết thúc với giá {price:N0} VNĐ.",
                ReferenceType = "AUCTION", ReferenceId = auction.Id, ActionUrl = $"/auctions/{auction.Id}"
            });
        }
        if (winner != null)
        {
            winner.Status = ParticipantStatus.WON;
            var highest = db.Bids.Local.LastOrDefault(bid => bid.AuctionId == auction.Id);
            if (highest != null)
                highest.Status = BidStatus.WINNING;
        }
        if (runner != null)
            runner.Status = ParticipantStatus.RUNNER_UP;
        return result;
    }

    private async Task ReleaseAsync(Auction auction, string user, AuctionParticipant participant)
    {
        var wallet = wallets[user];
        foreach (var deposit in participant.Deposits.Where(deposit => deposit.DepositStatus == DepositStatus.LOCKED))
        {
            deposit.DepositStatus = DepositStatus.RELEASED;
            deposit.ReleasedAT = auction.EndAt;
            await RecordAsync(wallet, deposit.DepositAmount, AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
                () => ledger.PostAuctionDepositReleaseAsync(wallet.Id, deposit.DepositAmount, deposit.Id), auction.Id);
        }
    }

    private async Task ScheduleAsync()
    {
        var queue = services.GetRequiredService<IAuctionDelayQueueService>();
        var auctions = await db.Auctions.AsNoTracking().Where(auction => auction.AuctionCode.StartsWith("DEMO-") &&
            (auction.AuctionStatus == AuctionStatus.SCHEDULE || auction.AuctionStatus == AuctionStatus.ACTIVE))
            .Include(auction => auction.AuctionRule).ToArrayAsync();
        foreach (var auction in auctions)
        {
            if (auction.AuctionStatus == AuctionStatus.SCHEDULE)
            {
                await EnqueueAsync(queue, auction.Id, AuctionDelayJobTypes.AUCTION_PRE_WARM, auction.StartAt.AddSeconds(-5));
                await EnqueueAsync(queue, auction.Id, AuctionDelayJobTypes.AUCTION_START, auction.StartAt);
            }
            else if (auction.AuctionType == AuctionType.DUTCH && auction.EndAt > now)
                await EnqueueAsync(queue, auction.Id, AuctionDelayJobTypes.DUTCH_PRICE_DROP,
                    now.AddSeconds(auction.AuctionRule!.DutchDecreaseIntervalSeconds));
            await EnqueueAsync(queue, auction.Id, AuctionDelayJobTypes.AUCTION_END, auction.EndAt);
        }

        var results = await db.AuctionResults.AsNoTracking().Where(result => result.Auction!.AuctionCode.StartsWith("DEMO-") &&
            (result.AuctionResultStatus == AuctionResultStatus.PENDING_PAYMENT
             || result.AuctionResultStatus == AuctionResultStatus.PENDING_SELLER_CONFIRMATION
             || result.AuctionResultStatus == AuctionResultStatus.RUNNER_UP_PENDING)).ToArrayAsync();
        foreach (var result in results)
        {
            var (type, deadline) = result.AuctionResultStatus switch
            {
                AuctionResultStatus.PENDING_SELLER_CONFIRMATION =>
                    (AuctionDelayJobTypes.SELLER_DECISION_DEADLINE, result.SellerDecisionDeadline),
                AuctionResultStatus.RUNNER_UP_PENDING =>
                    (AuctionDelayJobTypes.RUNNER_UP_DEADLINE, result.RunnerUpPaymentDeadline),
                _ => (AuctionDelayJobTypes.PAYMENT_DEADLINE, result.PaymentDeadline)
            };
            if (deadline.HasValue)
                await EnqueueAsync(queue, result.AuctionId, type, deadline.Value);
        }
    }

    private static Task EnqueueAsync(IAuctionDelayQueueService queue, Guid auctionId, string type, DateTime execution) =>
        queue.EnqueueJobPreservingLaterAsync(new AuctionDelayJob
        {
            JobId = Id($"job:{auctionId}:{type}"), AuctionId = auctionId, JobType = type, ExecuteAt = execution
        });
}
