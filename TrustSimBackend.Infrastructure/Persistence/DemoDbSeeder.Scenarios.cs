using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Persistence;

public sealed partial class DemoDbSeeder
{
    private async Task SeedScenariosAsync()
    {
        AddSim("DEMO-P01-LIVE", 150, "demo_seller", 1_500_000);
        var scheduled = await ScenarioAuctionAsync("P01-READY", 151, AuctionStatus.SCHEDULE, 1_500_000, 1_800_000);
        await JoinAsync(scheduled, "demo_bidder");
        await AddUserAsync("demo_buyer_ready", "Lê Gia Bảo", 700_000, signing: true);
        await JoinAsync(scheduled, "demo_buyer_ready");

        await AddUserAsync("demo_buyer_payment", "Lê Gia Bảo", 700_000, signing: true);
        var payment = await ScenarioAuctionAsync("P01-PAY", 152, AuctionStatus.END, 1_500_000, 1_800_000);
        await WinAsync(payment, "demo_buyer_payment", 2_000_000);

        var stages = new (string Code, TradeTransactionStatus Trade, SimTransferStatus Transfer, bool Partial)[]
        {
            ("P01-SIGN", TradeTransactionStatus.PendingSignature, SimTransferStatus.PENDING_SELLER_ACTION, false),
            ("P01-PARTIAL", TradeTransactionStatus.PendingSignature, SimTransferStatus.PENDING_SELLER_ACTION, true),
            ("P01-TRANSFER", TradeTransactionStatus.PendingTransfer, SimTransferStatus.PENDING_SELLER_ACTION, false),
            ("P01-SELLER-PROOF", TradeTransactionStatus.PendingTransfer, SimTransferStatus.SELLER_PROOF_SUBMITTED, false),
            ("P01-BUYER-PROOF", TradeTransactionStatus.PendingTransfer, SimTransferStatus.BUYER_PROOF_SUBMITTED, false),
            ("P01-DONE", TradeTransactionStatus.Completed, SimTransferStatus.COMPLETED, false),
            ("P05", TradeTransactionStatus.PendingTransfer, SimTransferStatus.PENDING_SELLER_ACTION, false),
            ("P05-HOLD", TradeTransactionStatus.Disputed, SimTransferStatus.PENDING_SELLER_ACTION, false)
        };
        for (var index = 0; index < stages.Length; index++)
        {
            var stage = stages[index];
            var buyer = $"demo_stage_{index + 1:D2}";
            await AddUserAsync(buyer, "Lê Gia Bảo", 2_200_000, signing: true);
            var auction = await ScenarioAuctionAsync(stage.Code, 153 + index, AuctionStatus.END, 1_500_000, 1_800_000);
            var win = await WinAsync(auction, buyer, 2_000_000, AuctionResultStatus.CONFIRMED);
            await AddTradeAsync(auction, win.Result, "demo_seller", buyer, win.Winner, stage.Trade, stage.Transfer, stage.Partial);
        }

        await BidLimitScenarioAsync("P02", 161, "demo_bid_limit", "demo_bidder", false);
        await AddUserAsync("demo_bid_limit_retry", "Phạm Minh Anh", 300_000);
        await AddUserAsync("demo_bidder_retry", "Nguyễn Hoàng Nam", 5_200_000);
        await BidLimitScenarioAsync("P02-RETRY", 162, "demo_bid_limit_retry", "demo_bidder_retry", true);

        await RunnerUpScenarioAsync("P03", 163, "demo_winner", "demo_runnerup", AuctionResultStatus.PENDING_PAYMENT);
        foreach (var (code, suffix, state, index) in new[]
        {
            ("P03-SELLER", "seller", AuctionResultStatus.PENDING_SELLER_CONFIRMATION, 164),
            ("P03-RUNNER", "offer", AuctionResultStatus.RUNNER_UP_PENDING, 165)
        })
        {
            var winner = $"demo_winner_{suffix}";
            var runner = $"demo_runner_{suffix}";
            await AddUserAsync(winner, "Đặng Quốc Huy", 500_000);
            await AddUserAsync(runner, "Võ Khánh Linh", 3_200_000);
            await RunnerUpScenarioAsync(code, index, winner, runner, state);
        }
        var expiry = await ScenarioAuctionAsync("P04", 166, AuctionStatus.END, 2_500_000, 2_500_000);
        var expiryWin = await WinAsync(expiry, "demo_expiry", 3_000_000, deadline: now.AddMinutes(25));
        await LockDepositAsync(expiry, expiryWin.Winner, "demo_expiry", 100_000, true);

        await AddUserAsync("demo_expired", "Bùi Hải Đăng", 500_000);
        var expired = await ScenarioAuctionAsync("P04-EXPIRED", 167, AuctionStatus.END, 2_500_000, 2_500_000);
        var expiredWin = await WinAsync(expired, "demo_expired", 3_000_000, AuctionResultStatus.FAILED, now.AddMinutes(-5));
        await LockDepositAsync(expired, expiredWin.Winner, "demo_expired", 100_000, true);
        await ForfeitAsync(expired, expiredWin.Winner, "demo_expired");
        expiredWin.Result.CancelledAt = now;
        expiredWin.Result.CancelledReason = "Người thắng chưa hoàn tất ký quỹ khi hết hạn.";
        expired.SimNumber!.SimStatus = SimStatus.AVAILABLE;
        await ReleaseSellerAsync(expired, "demo_seller");

        var dutch = await ScenarioAuctionAsync("P06", 168, AuctionStatus.ACTIVE, 1_500_000, 1_200_000, AuctionType.DUTCH);
        await JoinAsync(dutch, "demo_dutch");

        var dutchScheduled = await ScenarioAuctionAsync("P06-READY", 169, AuctionStatus.SCHEDULE, 1_500_000, 1_200_000, AuctionType.DUTCH);
        await AddUserAsync("demo_dutch_ready", "Đỗ Thanh Vy", 1_500_000);
        await JoinAsync(dutchScheduled, "demo_dutch_ready");
    }

    private async Task<Auction> ScenarioAuctionAsync(string name, int index, AuctionStatus status,
        decimal price, decimal reserve, AuctionType type = AuctionType.ENGLISH)
    {
        var code = $"DEMO-{name}";
        var sim = AddSim(code, index, "demo_seller", price);
        var start = status == AuctionStatus.SCHEDULE ? now.AddMinutes(15) : now.AddHours(-2);
        var end = status == AuctionStatus.END ? now.AddMinutes(-10) : now.AddHours(2);
        var auction = AddAuction(code, sim, "demo_seller", type, status, price, reserve, start, end);
        await SaveAndLockSellerAsync(auction, "demo_seller");
        return auction;
    }

    private async Task<(AuctionParticipant Winner, AuctionResult Result)> WinAsync(Auction auction, string name, decimal amount,
        AuctionResultStatus status = AuctionResultStatus.PENDING_PAYMENT, DateTime? deadline = null)
    {
        var winner = await JoinAsync(auction, name);
        AddBid(auction, winner, amount, auction.EndAt.AddMinutes(-2));
        var result = AddResult(auction, winner, null, amount, 0, status, deadline ?? now.AddHours(8));
        return (winner, result);
    }

    private async Task BidLimitScenarioAsync(string code, int index, string bidder, string opponent, bool advanced)
    {
        var auction = await ScenarioAuctionAsync(code, index, AuctionStatus.ACTIVE, 1_900_000, 1_900_000);
        var lowWallet = await JoinAsync(auction, bidder);
        var competitor = await JoinAsync(auction, opponent);
        if (advanced)
        {
            AddBid(auction, lowWallet, 2_000_000, auction.StartAt.AddMinutes(1));
            AddBid(auction, competitor, 2_100_000, auction.StartAt.AddMinutes(2));
            AddBid(auction, lowWallet, 2_500_000, auction.StartAt.AddMinutes(3));
            AddBid(auction, competitor, 2_600_000, auction.StartAt.AddMinutes(4));
        }
    }

    private async Task RunnerUpScenarioAsync(string code, int index, string winnerUser, string runnerUser, AuctionResultStatus state)
    {
        var auction = await ScenarioAuctionAsync(code, index, AuctionStatus.END, 2_500_000, 2_500_000);
        var winner = await JoinAsync(auction, winnerUser);
        var runner = await JoinAsync(auction, runnerUser);
        AddBid(auction, runner, 2_600_000, auction.EndAt.AddMinutes(-3));
        AddBid(auction, winner, 3_000_000, auction.EndAt.AddMinutes(-2));
        var result = AddResult(auction, winner, runner, 3_000_000, 2_600_000, state, now.AddHours(8));
        await LockDepositAsync(auction, winner, winnerUser, 100_000, true);

        if (state == AuctionResultStatus.PENDING_PAYMENT)
            return;

        await ForfeitAsync(auction, winner, winnerUser);
        result.SellerCompensationAmount = 150_000;
        if (state == AuctionResultStatus.PENDING_SELLER_CONFIRMATION)
            result.SellerDecisionDeadline = now.AddHours(8);
        else
        {
            result.IsSellerApproved = true;
            result.IsRunnerUpOffered = true;
            result.RunnerUpPaymentDeadline = now.AddHours(8);
        }
    }

    private async Task ForfeitAsync(Auction auction, AuctionParticipant participant, string user)
    {
        var wallet = wallets[user];
        var seller = wallets["demo_seller"];
        var deposits = participant.Deposits.Where(deposit => deposit.DepositStatus == DepositStatus.LOCKED).ToArray();
        var amount = deposits.Sum(deposit => deposit.DepositAmount);
        participant.Status = ParticipantStatus.DEFAULTED;
        foreach (var deposit in deposits)
        {
            deposit.DepositStatus = DepositStatus.FORFEITED;
            deposit.ForfeitedAt = now;
            deposit.ForfeitedReason = "Kịch bản demo TrustSim";
        }
        var before = seller.AvailableBalance;
        var journal = await ledger.PostAuctionDepositForfeitedWithCompensationAsync(wallet.Id, seller.Id, amount,
            deposits[0].Id, auction.Id);
        db.AuctionTransactions.AddRange(
            new TrustSimBackend.Domain.Entities.Financial.AuctionTransaction
            {
                WalletId = wallet.Id, AuctionId = auction.Id, LedgerJournalId = journal.Id, JournalCode = journal.JournalCode,
                Amount = amount, AuctionTransactionType = AuctionTransactionType.AUCTION_DEPOSIT_FORFEITED,
                TransactionStatus = TransactionStatus.COMPLETED, BalanceBefore = wallet.AvailableBalance,
                BalanceAfter = wallet.AvailableBalance, CompletedAt = now
            },
            new TrustSimBackend.Domain.Entities.Financial.AuctionTransaction
            {
                WalletId = seller.Id, AuctionId = auction.Id, LedgerJournalId = journal.Id, JournalCode = journal.JournalCode,
                Amount = amount / 2, AuctionTransactionType = AuctionTransactionType.AUCTION_COMPENSATION,
                TransactionStatus = TransactionStatus.COMPLETED, BalanceBefore = before,
                BalanceAfter = seller.AvailableBalance, CompletedAt = now
            });
        await db.SaveChangesAsync();
    }
}
