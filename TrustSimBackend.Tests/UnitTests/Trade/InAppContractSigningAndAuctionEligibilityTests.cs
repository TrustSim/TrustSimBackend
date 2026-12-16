using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Trade.Commands;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Services;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class InAppContractSigningAndAuctionEligibilityTests
{
    private readonly Mock<IUnitOfWork> _uow = new();
    private readonly Mock<IUserAccountRepository> _userRepo = new();
    private readonly Mock<ITradeTransactionRepository> _tradeRepo = new();
    private readonly Mock<IUserMobileSigningService> _mobileSigning = new();
    private readonly Mock<IPdfContractService> _pdfContractService = new();
    private readonly Mock<IContractSigningQueueService> _signingQueue = new();
    private readonly Mock<IAuctionDelayQueueService> _delayQueue = new();
    private readonly HandwrittenSignatureMatcher _matcher = new();
    private readonly UserPinService _pinService;
    private readonly UserSigningEligibilityService _eligibilityService;

    public InAppContractSigningAndAuctionEligibilityTests()
    {
        _uow.Setup(u => u.Users).Returns(_userRepo.Object);
        _uow.Setup(u => u.TradeTransactions).Returns(_tradeRepo.Object);
        _pinService = new UserPinService(_uow.Object, Options.Create(new SecurityPolicySettings()));
        _eligibilityService = new UserSigningEligibilityService(_uow.Object);
    }

    [Fact]
    public async Task AUC_01_02_ShouldRejectAuctionParticipation_WhenMissingPinOrActiveSignature()
    {
        var userNoPin = new UserAccount { Id = Guid.NewGuid() };
        _userRepo.Setup(r => r.GetByIdAsync(userNoPin.Id, It.IsAny<CancellationToken>())).ReturnsAsync(userNoPin);

        await Assert.ThrowsAsync<BadRequestException>(() =>
            _eligibilityService.EnsureCanParticipateInAuctionAsync(userNoPin.Id));

        var userNoActiveSig = new UserAccount
        {
            Id = Guid.NewGuid(),
            TransactionPinHash = _pinService.HashPin("123456"),
            UserSecurityProfiles = new List<UserSecurityProfile>
            {
                new() { Id = Guid.NewGuid(), IsActive = false, UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE }
            }
        };
        _userRepo.Setup(r => r.GetByIdAsync(userNoActiveSig.Id, It.IsAny<CancellationToken>())).ReturnsAsync(userNoActiveSig);

        await Assert.ThrowsAsync<BadRequestException>(() =>
            _eligibilityService.EnsureCanParticipateInAuctionAsync(userNoActiveSig.Id));
    }

    [Fact]
    public async Task AUC_03_ShouldAllowAuctionParticipation_WhenUserHasPinAndActiveSignature()
    {
        var user = new UserAccount
        {
            Id = Guid.NewGuid(),
            TransactionPinHash = _pinService.HashPin("123456"),
            UserSecurityProfiles = new List<UserSecurityProfile>
            {
                new() { Id = Guid.NewGuid(), IsActive = true, UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE }
            }
        };
        _userRepo.Setup(r => r.GetByIdAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);

        await _eligibilityService.EnsureCanParticipateInAuctionAsync(user.Id);
    }

    [Fact]
    public async Task SIGN_01_02_InAppSign_ShouldVerifyPinAndHandwrittenSignatureAndSignViaSoftHsm()
    {
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var tradeId = Guid.NewGuid();

        IReadOnlyList<IReadOnlyList<SignaturePointDto>> baselineStrokes =
        [
            new List<SignaturePointDto> { new(10, 10), new(50, 10), new(50, 50) }
        ];

        var buyerProfile = new UserSecurityProfile
        {
            Id = Guid.NewGuid(),
            UserAccountId = buyerId,
            IsActive = true,
            HsmKeyLabel = $"trustsim:user:{buyerId:N}:1",
            PublicKey = "PEM_BUYER",
            RequireHandwrittenMatch = true,
            BaselineSignatureStrokesJson = _matcher.SerializeStrokes(baselineStrokes),
            UserSecurityProfileStatus = UserSecurityProfileStatus.ACTIVE
        };

        var buyer = new UserAccount
        {
            Id = buyerId,
            TransactionPinHash = _pinService.HashPin("123456"),
            UserSecurityProfiles = new List<UserSecurityProfile> { buyerProfile }
        };

        var contract = new TransferContract
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = tradeId,
            ContractStatus = ContractStatus.DRAFT
        };

        var trade = new TradeTransaction
        {
            Id = tradeId,
            AuctionId = Guid.NewGuid(),
            BuyerId = buyerId,
            SellerId = sellerId,
            TradeTransactionCode = "TRD-TEST-001",
            TradeTransactionStatus = TradeTransactionStatus.PendingSignature,
            TransferContract = contract
        };

        _tradeRepo.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);
        _userRepo.Setup(r => r.GetByIdAsync(buyerId, It.IsAny<CancellationToken>())).ReturnsAsync(buyer);

        var rawPdf = Encoding.UTF8.GetBytes("%PDF-1.4-TEST-CONTRACT");
        var expectedHash = Convert.ToHexString(SHA256.HashData(rawPdf)).ToLowerInvariant();
        _pdfContractService.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(rawPdf);
        _mobileSigning.Setup(m => m.SignDocumentHashAsync(buyerProfile.HsmKeyLabel!, expectedHash, It.IsAny<CancellationToken>()))
            .ReturnsAsync("BASE64_HSM_SIG");

        var handler = new SignContractInAppCommandHandler(
            _uow.Object,
            _pinService,
            _mobileSigning.Object,
            _matcher,
            _pdfContractService.Object,
            _signingQueue.Object,
            _delayQueue.Object,
            Options.Create(new TradeDeadlineSettings()),
            NullLogger<SignContractInAppCommandHandler>.Instance);

        // 1. Vẽ chữ ký sai -> bị từ chối
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> wrongStrokes =
        [
            new List<SignaturePointDto> { new(0, 100), new(100, 0) }
        ];
        await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(
            new SignContractInAppCommand(tradeId, buyerId, "123456", null, wrongStrokes, "127.0.0.1", "Mobile"),
            CancellationToken.None));

        // 2. Vẽ chữ ký khớp + đúng PIN -> ký thành công qua SoftHSMv2
        var result = await handler.Handle(
            new SignContractInAppCommand(tradeId, buyerId, "123456", "data:image/svg+xml;utf8,<svg/>", baselineStrokes, "127.0.0.1", "Mobile"),
            CancellationToken.None);

        result.IsFullySigned.Should().BeFalse();
        contract.ContractStatus.Should().Be(ContractStatus.PARTIALLY_SIGNED);
        contract.DigitalSignatures.Should().ContainSingle(s =>
            s.UserId == buyerId &&
            s.AuthMethod == SignContractInAppCommandHandler.AuthMethodName &&
            s.CryptographicSignature == "BASE64_HSM_SIG");
    }
}
