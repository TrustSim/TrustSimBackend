using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Domain.Entities.Auctions;
using TrustSimBackend.Domain.Entities.Dispute;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;

namespace TrustSimBackend.Infrastructure.Persistence;

public sealed partial class DemoDbSeeder
{
    private async Task CloseMarketplaceAsync(Auction auction,
        List<(string User, AuctionParticipant Participant)> bidders, int count, int index)
    {
        var winner = bidders[(count - 1) % bidders.Count];
        var runner = count > 1 ? bidders[(count - 2) % bidders.Count] : default;
        var group = index - 36;
        var awaitingPayment = group >= 24;
        var result = AddResult(auction, winner.Participant, runner.Participant, auction.CurrentPrice,
            count > 1 ? auction.CurrentPrice - 100_000 : 0,
            awaitingPayment ? AuctionResultStatus.PENDING_PAYMENT : AuctionResultStatus.CONFIRMED,
            awaitingPayment ? now.AddHours(6 + group - 24) : null);
        foreach (var other in bidders.Where(entry => entry.Participant != winner.Participant))
        {
            if (awaitingPayment && other.Participant == runner.Participant)
                continue;
            other.Participant.Status = ParticipantStatus.LOST;
            await ReleaseAsync(auction, other.User, other.Participant);
        }
        if (awaitingPayment)
        {
            var additional = auction.CurrentPrice * 0.1m - auction.AuctionRule!.DepositAmount;
            if (additional > 0)
                await LockDepositAsync(auction, winner.Participant, winner.User, additional, true);
            return;
        }

        var status = group switch
        {
            < 6 => TradeTransactionStatus.PendingSignature,
            < 12 => TradeTransactionStatus.PendingTransfer,
            < 20 => TradeTransactionStatus.Completed,
            < 22 => TradeTransactionStatus.Disputed,
            _ => TradeTransactionStatus.Cancelled_SigningTimeout
        };
        var transfer = group switch
        {
            7 => SimTransferStatus.SELLER_PROOF_SUBMITTED,
            8 => SimTransferStatus.PENDING_BUYER_ACTION,
            9 or 10 or 11 => SimTransferStatus.BUYER_PROOF_SUBMITTED,
            _ => SimTransferStatus.PENDING_SELLER_ACTION
        };
        await AddTradeAsync(auction, result, MarketUser(index % 14), winner.User, winner.Participant, status,
            transfer, buyerSigned: group is 4 or 5);
    }

    private async Task AddTradeAsync(Auction auction, AuctionResult result, string seller, string buyer,
        AuctionParticipant winner, TradeTransactionStatus status,
        SimTransferStatus transferStatus = SimTransferStatus.PENDING_SELLER_ACTION, bool buyerSigned = false)
    {
        var code = auction.AuctionCode;
        var complete = status == TradeTransactionStatus.Completed;
        var disputed = status == TradeTransactionStatus.Disputed;
        var cancelled = status == TradeTransactionStatus.Cancelled_SigningTimeout;
        var transferring = status == TradeTransactionStatus.PendingTransfer || complete || disputed;
        var trade = new TradeTransaction
        {
            Id = Id($"trade:{code}"), TradeTransactionCode = $"TRD-{code}", Auction = auction,
            BuyerId = Id($"user:{buyer}"), SellerId = Id($"user:{seller}"), SimNumber = auction.SimNumber,
            EscrowDeadline = auction.EndAt.AddHours(24), SigningDeadline = cancelled ? now.AddHours(-1) : now.AddDays(2),
            TransferDeadline = transferring ? now.AddDays(4) : null,
            TradeTransactionStatus = disputed ? TradeTransactionStatus.PendingTransfer : status,
            CompletedAt = complete ? now.AddMinutes(-15) : null,
            CancelledAt = cancelled ? now.AddHours(-1) : null,
            CancelledReason = cancelled ? "Hết hạn ký hợp đồng trong dữ liệu demo." : null
        };
        var contract = new TransferContract
        {
            Id = Id($"contract:{code}"), TradeTransaction = trade,
            ContractStatus = complete ? ContractStatus.COMPLETED
                : transferring ? ContractStatus.FULLY_SIGNED : buyerSigned ? ContractStatus.PARTIALLY_SIGNED : ContractStatus.DRAFT
        };
        var escrow = new Escrow
        {
            Id = Id($"escrow:{code}"), TradeTransaction = trade, EscrowAmount = result.FinalPrice,
            EscrowStatus = EscrowStatus.HELD, HeldAt = auction.EndAt
        };
        var deposit = winner.Deposits.Single(entry => entry.DepositType == DepositType.INITIAL);
        escrow.AuctionDeposit = deposit;
        deposit.DepositStatus = DepositStatus.APPLIED_TO_ESCROW;
        deposit.AppliedtoEscrowedAt = auction.EndAt;
        db.TradeTransactions.Add(trade);
        db.TransferContracts.Add(contract);
        db.Escrows.Add(escrow);

        if (transferring)
        {
            var transfer = new SimTransfer
            {
                Id = Id($"transfer:{code}"), TradeTransaction = trade, StartAt = auction.EndAt,
                Deadline = trade.TransferDeadline!.Value, SimTransferStatus = complete ? SimTransferStatus.COMPLETED : transferStatus
            };
            db.SimTransfers.Add(transfer);
            if (!disputed && (complete || transferStatus != SimTransferStatus.PENDING_SELLER_ACTION))
            {
                await AddProofAsync(auction, transfer, seller, TransferProofType.SELLER_HANDOVER,
                    transferStatus == SimTransferStatus.SELLER_PROOF_SUBMITTED ? ProofStatus.PENDING : ProofStatus.APPROVED);
                if (complete || transferStatus == SimTransferStatus.BUYER_PROOF_SUBMITTED)
                    await AddProofAsync(auction, transfer, buyer, TransferProofType.BUYER_RECEIPT,
                        complete ? ProofStatus.APPROVED : ProofStatus.PENDING);
            }
        }
        await db.SaveChangesAsync();

        var buyerWallet = wallets[buyer];
        await RecordAsync(buyerWallet, result.FinalPrice, AuctionTransactionType.ESCROW_HOLD,
            () => ledger.PostEscrowHoldAsync(buyerWallet.Id, result.FinalPrice, deposit.DepositAmount, escrow.Id),
            auction.Id, escrow.Id);

        if (transferring || buyerSigned)
            await SeedSignaturesAsync(trade, contract, buyer, seller, transferring);

        auction.SimNumber!.SimStatus = SimStatus.TRANSFERRING;
        if (complete || cancelled)
        {
            var sellerWallet = wallets[seller];
            if (complete)
            {
                var fee = result.FinalPrice * 0.05m;
                await RecordAsync(sellerWallet, result.FinalPrice - fee, AuctionTransactionType.SELLER_PAYOUT,
                    () => ledger.PostEscrowReleaseAsync(sellerWallet.Id, result.FinalPrice, fee, escrow.Id), auction.Id, escrow.Id);
                escrow.EscrowStatus = EscrowStatus.RELEASED;
                escrow.ReleasedAt = trade.CompletedAt;
                auction.SimNumber.SimStatus = SimStatus.TRANSFERRED;
                auction.SimNumber.SimOwnerships.Single(ownership => ownership.OwnershipStatus == OwnershipStatus.ACTIVE)
                    .OwnershipStatus = OwnershipStatus.ENDED;
                AddOwnership(auction.SimNumber, buyer, $"transfer:{code}");
                result.AuctionResultStatus = AuctionResultStatus.SETTLED;
                result.SettledAt = trade.CompletedAt;
            }
            else
            {
                await RecordAsync(buyerWallet, result.FinalPrice, AuctionTransactionType.ESCROW_REFUNDED,
                    () => ledger.PostEscrowRefundAsync(buyerWallet.Id, result.FinalPrice, escrow.Id), auction.Id, escrow.Id);
                escrow.EscrowStatus = EscrowStatus.REFUNDED;
                escrow.RefundedAt = trade.CancelledAt;
                auction.SimNumber.SimStatus = SimStatus.AVAILABLE;
                result.AuctionResultStatus = AuctionResultStatus.FAILED;
            }
            await ReleaseSellerAsync(auction, seller);
        }
        else if (disputed)
        {
            var ticket = new DisputeTicket
            {
                Id = Id($"dispute:{code}"), TradeTransaction = trade, ComplainantId = trade.BuyerId,
                Category = "OTHER", Reason = "Người mua đề nghị đối chiếu lại biên nhận chuyển nhượng."
            };
            db.Set<DisputeTicket>().Add(ticket);
            db.TradeDisputeHolds.Add(new TradeDisputeHold
            {
                Id = Id($"dispute-hold:{code}"), TradeId = trade.Id, TicketId = ticket.Id,
                HeldAtUtc = now, TransferSecondsRemaining = TimeSpan.FromDays(4).TotalSeconds
            });
            db.Set<DisputeEvent>().Add(new DisputeEvent
            {
                Id = Id($"dispute-event:{code}"), TicketId = ticket.Id, ActorUserId = trade.BuyerId,
                Action = "CREATED", ToStatus = DisputeStatus.OPEN.ToString(), OccurredAtUtc = now, TicketVersion = 1
            });
        }
        await db.SaveChangesAsync();
    }

    private async Task ReleaseSellerAsync(Auction auction, string seller)
    {
        var wallet = wallets[seller];
        var amount = auction.AuctionRule!.SellerDepositAmount;
        await RecordAsync(wallet, amount, AuctionTransactionType.AUCTION_DEPOSIT_RELEASED,
            () => ledger.PostSellerListingDepositReleaseAsync(wallet.Id, amount, auction.Id), auction.Id);
    }

    private async Task AddProofAsync(Auction auction, SimTransfer transfer, string user, TransferProofType type, ProofStatus status)
    {
        var key = $"{auction.AuctionCode}-{type}";
        var image = Encoding.UTF8.GetBytes($"""
            <svg xmlns="http://www.w3.org/2000/svg" width="900" height="410" viewBox="0 0 900 410">
              <rect width="900" height="410" fill="#f4f6f8"/>
              <rect x="35" y="35" width="830" height="340" rx="14" fill="white" stroke="#24354a"/>
              <text x="76" y="118" font-family="sans-serif" font-size="38" fill="#24354a">BIÊN NHẬN CHUYỂN NHƯỢNG SIM</text>
              <text x="76" y="181" font-family="sans-serif" font-size="25">Phiên {auction.AuctionCode}</text>
              <text x="76" y="230" font-family="sans-serif" font-size="25">SIM {auction.SimNumber!.PhoneNumber}</text>
              <text x="76" y="300" font-family="sans-serif" font-size="22" fill="#176c72">DỮ LIỆU MINH HỌA · TRUSTSIM DEMO</text>
            </svg>
            """);
        var fileName = $"{key}.svg";
        var url = await services.GetRequiredService<ICloudStorageService>()
            .UploadImageBytesAsync(image, fileName, "sim-transfer/demo", "image/svg+xml");
        var proof = new TransferProof
        {
            Id = Id($"proof:{key}"), AuctionId = auction.Id, SimTransferId = transfer.Id,
            SubmittedByUserId = Id($"user:{user}"), ProofType = type, ProofStatus = status,
            Description = type == TransferProofType.SELLER_HANDOVER ? "Biên nhận chuyển SIM mẫu." : "Biên nhận nhận SIM mẫu.",
            VerifiedAt = status == ProofStatus.APPROVED ? now : null,
            VerifiedByAdminId = status == ProofStatus.APPROVED ? Id("user:demo_staff") : null
        };
        proof.AddImage(new TransferProofImage
        {
            Id = Id($"proof-image:{key}"), TransferProofId = proof.Id, ImageUrl = url, FileName = fileName,
            ContentType = "image/svg+xml", FileSizeBytes = image.Length
        });
        db.TransferProofs.Add(proof);
    }

    private async Task<UserSecurityProfile> GetSignatureAsync(string user)
    {
        if (signatures.TryGetValue(user, out var existing))
            return existing;
        var accountId = Id($"user:{user}");
        var profileId = Id($"signature:{user}");
        var (label, publicKey) = await EnsureSigningKeyAsync(accountId, profileId);
        var profile = new UserSecurityProfile
        {
            Id = profileId, UserAccountId = accountId, SignatureName = "Chữ ký demo",
            IsActive = true, HsmKeyLabel = label, PublicKey = publicKey,
            BaselineSignatureStrokesJson = SignatureSample, RequireHandwrittenMatch = true
        };
        db.UserSecurityProfiles.Add(profile);
        signatures.Add(user, profile);
        await db.SaveChangesAsync();
        return profile;
    }

    private async Task SeedSignaturesAsync(TradeTransaction trade, TransferContract contract, string buyer, string seller, bool full)
    {
        var pdfService = services.GetRequiredService<IPdfContractService>();
        var pdf = await pdfService.GenerateRawPdfBytesAsync(trade.Id, false);
        var hash = Convert.ToHexString(SHA256.HashData(pdf)).ToLowerInvariant();
        var mobile = services.GetRequiredService<IUserMobileSigningService>();
        var signers = full ? new[] { (buyer, SignatureRole.BUYER), (seller, SignatureRole.SELLER) }
            : [(buyer, SignatureRole.BUYER)];
        foreach (var (user, role) in signers)
        {
            var profile = await GetSignatureAsync(user);
            var signature = await mobile.SignDocumentHashAsync(profile.HsmKeyLabel!, hash);
            db.DigitalSignatures.Add(new DigitalSignature
            {
                Id = Id($"digital-signature:{trade.Id}:{role}"), TransferContractId = contract.Id,
                UserId = profile.UserAccountId, SignatureRole = role, AuthMethod = "SOFTHSM_MOBILE",
                PublicKey = profile.PublicKey, CryptographicSignature = signature, SignedAt = now, OtpVerifiedAt = now,
                AuditMetadataJson = JsonSerializer.Serialize(new
                {
                    SignedDocumentHash = hash, HsmKeyLabel = profile.HsmKeyLabel,
                    SecurityProfileId = profile.Id, PinVerified = true
                })
            });
        }

        if (!full)
        {
            var snapshots = services.GetRequiredService<ISmartCaSessionStore>();
            await snapshots.SaveContractSnapshotAsync(new SmartCaContractPdfSnapshot(
                trade.Id, pdf, hash, now, now.AddHours(24)), TimeSpan.FromHours(24));
        }
        else
        {
            var stamps = await pdfService.GetStampBoxesAsync(trade.Id, false);
            var sealedPdf = await services.GetRequiredService<IPdfSigningService>()
                .SignPdfPadesAsync(pdf, $"TrustSim demo (SHA-256 tài liệu gốc: {hash})", "Việt Nam", stamps);
            contract.DocumentUrl = await services.GetRequiredService<ICloudStorageService>()
                .UploadImageBytesAsync(sealedPdf.SignedPdfBytes, $"{trade.TradeTransactionCode}-signed.pdf", "contracts/demo", "application/pdf");
            contract.DocumentHash = sealedPdf.Sha256Hash;
            contract.PadesSignatureSerial = sealedPdf.CertificateSerial;
            contract.PadesSignatureHash = sealedPdf.Sha256Hash;
            contract.SealedAt = sealedPdf.SignedAt;
            contract.TsaTimestamp = sealedPdf.TsaTimestamp;
            contract.TsaAuthority = sealedPdf.TsaAuthority;
        }
        await db.SaveChangesAsync();
    }
}
