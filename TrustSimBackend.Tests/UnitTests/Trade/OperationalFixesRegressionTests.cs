using System.Text;
using System.Text.Json;
using FluentAssertions;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Listener;
using PdfRectangle = iText.Kernel.Geom.Rectangle;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.API.Hubs;
using TrustSimBackend.API.Services;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.Identity.Commands;
using TrustSimBackend.Application.Features.Identity.Constants;
using TrustSimBackend.Application.Features.Identity.DTOs.Requests;
using TrustSimBackend.Application.Features.Sim.Commands;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.Commands;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.Queries;
using TrustSimBackend.Domain.Entities.Financial;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Tests.Common;
using Xunit;
using AuctionEntity = TrustSimBackend.Domain.Entities.Auctions.Auction;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class OperationalFixesRegressionTests : IDisposable
{
    private readonly string _tempCertDir = Path.Combine(Path.GetTempPath(), $"trustsim_opfixes_{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempCertDir))
            {
                Directory.Delete(_tempCertDir, recursive: true);
            }
        }
        catch
        {
            // Ignore temp directory cleanup errors
        }
    }

    /* ─── MỤC 1 (1A): Từ chối bộ bằng chứng không bắt buộc expectedVersion ─── */

    [Theory]
    [InlineData(null)]
    [InlineData(0L)]
    public async Task M1_ReviewProofReject_WhenStrictDisabledAndExpectedVersionNullOrZero_ShouldRejectSuccessfully(long? expectedVersion)
    {
        var tradeId = Guid.NewGuid();
        var auctionId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var adminId = Guid.NewGuid();

        var simTransfer = new SimTransfer
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = tradeId,
            SimTransferStatus = SimTransferStatus.SELLER_PROOF_SUBMITTED
        };
        var proof = new TransferProof
        {
            Id = Guid.NewGuid(),
            AuctionId = auctionId,
            SimTransferId = simTransfer.Id,
            SubmittedByUserId = sellerId,
            ProofType = TransferProofType.SELLER_HANDOVER,
            ProofStatus = ProofStatus.PENDING,
            Description = "Ảnh chụp giấy chuyển nhượng"
        };
        simTransfer.AddTransferProof(proof);

        var trade = new TradeTransaction
        {
            Id = tradeId,
            AuctionId = auctionId,
            SellerId = sellerId,
            BuyerId = buyerId,
            TradeTransactionCode = "TRD-OPT1A-001",
            SimTransfer = simTransfer
        };

        var mockUow = new Mock<IUnitOfWork> { DefaultValue = DefaultValue.Mock };
        mockUow.Setup(u => u.TradeTransactions.GetTransferProofByIdAsync(proof.Id, It.IsAny<CancellationToken>())).ReturnsAsync(proof);
        mockUow.Setup(u => u.TradeTransactions.GetByAuctionIdAsync(auctionId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);

        var handler = new ReviewSimTransferProofCommandHandler(
            mockUow.Object,
            Mock.Of<ILedgerService>(),
            Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(),
            Mock.Of<IPdfSigningService>(),
            Mock.Of<ICloudStorageService>(),
            Mock.Of<IAuctionDelayQueueService>(),
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            Options.Create(new TransferProofReviewSettings
            {
                SlaHours = 24,
                EnforceStrictVersionAndAssignment = false
            }));

        var result = await handler.Handle(
            new ReviewSimTransferProofCommand(proof.Id, adminId, IsApproved: false, RejectionReason: "ảnh xấu", ExpectedVersion: expectedVersion),
            CancellationToken.None);

        result.Should().NotBeNull();
        proof.ProofStatus.Should().Be(ProofStatus.REJECTED);
        proof.RejectionReason.Should().Be("ảnh xấu");
        trade.SimTransfer.SimTransferStatus.Should().Be(SimTransferStatus.PENDING_SELLER_ACTION);
    }

    [Fact]
    public async Task M1_ReviewProofReject_WhenStrictDisabledAndReasonEmpty_ShouldStillThrowBadRequest()
    {
        var handler = new ReviewSimTransferProofCommandHandler(
            new Mock<IUnitOfWork> { DefaultValue = DefaultValue.Mock }.Object,
            Mock.Of<ILedgerService>(),
            Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(),
            Mock.Of<IPdfSigningService>(),
            Mock.Of<ICloudStorageService>(),
            Mock.Of<IAuctionDelayQueueService>(),
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = false }));

        await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(
            new ReviewSimTransferProofCommand(Guid.NewGuid(), Guid.NewGuid(), IsApproved: false, RejectionReason: "   ", ExpectedVersion: null),
            CancellationToken.None));
    }

    [Fact]
    public async Task M1_ReviewProofReject_WhenStrictEnabledAndExpectedVersionZero_ShouldStillRejectInvalidVersion()
    {
        var handler = new ReviewSimTransferProofCommandHandler(
            new Mock<IUnitOfWork> { DefaultValue = DefaultValue.Mock }.Object,
            Mock.Of<ILedgerService>(),
            Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(),
            Mock.Of<IPdfSigningService>(),
            Mock.Of<ICloudStorageService>(),
            Mock.Of<IAuctionDelayQueueService>(),
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = true }));

        await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(
            new ReviewSimTransferProofCommand(Guid.NewGuid(), Guid.NewGuid(), IsApproved: false, RejectionReason: "ảnh xấu", ExpectedVersion: 0),
            CancellationToken.None));
    }

    /* ─── MỤC 2: Chèn chữ ký tay + SmartCA + Dấu sàn vào PDF & bảo toàn PAdES ─── */

    [Fact]
    public async Task M2_PdfGenerationAndSealing_PreSignSnapshotShouldNotBlockVisualStamps_AndShouldEmbedHandwrittenAndSmartCaSignatures()
    {
        var tradeId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();

        var seller = new UserAccount
        {
            Id = sellerId,
            UserName = "seller_demo",
            Email = "seller@trustsim.vn",
            UserProfile = new UserProfile
            {
                UserAccountId = sellerId,
                FullName = "Nguyễn Văn Bán",
                IdentityNumber = "001090000111",
                Address = "Quận 1, TP. HCM",
                PhoneNumber = "0909111222"
            }
        };
        var buyer = new UserAccount
        {
            Id = buyerId,
            UserName = "buyer_demo",
            Email = "buyer@trustsim.vn",
            UserProfile = new UserProfile
            {
                UserAccountId = buyerId,
                FullName = "Trần Thị Mua",
                IdentityNumber = "001095000222",
                Address = "Cầu Giấy, Hà Nội",
                PhoneNumber = "0988333444"
            }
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
            SellerId = sellerId,
            BuyerId = buyerId,
            Seller = seller,
            Buyer = buyer,
            TradeTransactionCode = "TRD-PDFSIG-001",
            CreatedDate = DateTime.UtcNow,
            SimNumber = new SimNumber { Id = Guid.NewGuid(), PhoneNumber = "0988888888" },
            Escrow = new Escrow { Id = Guid.NewGuid(), TradeTransactionId = tradeId, EscrowAmount = 25_000_000m },
            TransferContract = contract
        };

        var mockUow = new Mock<IUnitOfWork> { DefaultValue = DefaultValue.Mock };
        mockUow.Setup(u => u.TradeTransactions.GetByIdAsync(tradeId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);

        var pdfContractService = new PdfContractService(mockUow.Object, Mock.Of<ICloudStorageService>(), Options.Create(new PlatformFeeSettings()));

        // 1. Tạo snapshot gốc trước khi các bên ký -> KHÔNG được gắn TrustSimVisualSignaturesEmbedded = true
        var rawPdfBytes = await pdfContractService.GenerateRawPdfBytesAsync(tradeId, isAutoEnforced: false, CancellationToken.None);
        string? embeddedFlagBeforeSign;
        int rawLastPageBytesLen;
        using (var rawReader = new PdfReader(new MemoryStream(rawPdfBytes)))
        using (var rawDoc = new PdfDocument(rawReader))
        {
            embeddedFlagBeforeSign = rawDoc.GetDocumentInfo().GetMoreInfo("TrustSimVisualSignaturesEmbedded");
            rawLastPageBytesLen = rawDoc.GetLastPage().GetContentBytes().Length;
        }
        embeddedFlagBeforeSign.Should().BeNull();

        // 2. Bên Bán ký SoftHSM kèm nét tay, Bên Mua ký VNPT SmartCA (không có nét tay)
        var sellerAuditJson = JsonSerializer.Serialize(new
        {
            HandwrittenStrokesJson = "[[{\"x\":10,\"y\":10},{\"x\":80,\"y\":35},{\"x\":140,\"y\":15}]]"
        });
        contract.DigitalSignatures.Add(new DigitalSignature
        {
            Id = Guid.NewGuid(),
            TransferContractId = contract.Id,
            SignatureRole = SignatureRole.SELLER,
            AuthMethod = "SOFTHSM_MOBILE",
            IpAddress = "127.0.0.1",
            OtpVerifiedAt = DateTime.UtcNow,
            AuditMetadataJson = sellerAuditJson
        });
        contract.DigitalSignatures.Add(new DigitalSignature
        {
            Id = Guid.NewGuid(),
            TransferContractId = contract.Id,
            SignatureRole = SignatureRole.BUYER,
            AuthMethod = "VNPT_SMARTCA",
            IpAddress = "127.0.0.1",
            OtpVerifiedAt = DateTime.UtcNow,
            AuditMetadataJson = "{}"
        });

        var stampBoxes = await pdfContractService.GetStampBoxesAsync(tradeId, isAutoEnforced: false, CancellationToken.None);
        stampBoxes.Should().HaveCount(2);

        Directory.CreateDirectory(_tempCertDir);
        var certPath = Path.Combine(_tempCertDir, "platform_test.pfx");
        var sigOptions = Options.Create(new DigitalSignatureSettings
        {
            CertPath = certPath,
            CertPassword = "TestPass2026!",
            TsaUrl = "http://127.0.0.1:1/unreachable-tsa"
        });

        var pdfSigner = new PdfSigningService(NullLogger<PdfSigningService>.Instance, sigOptions);
        var padesResult = await pdfSigner.SignPdfPadesAsync(
            rawPdfBytes,
            "Niêm phong PAdES hợp đồng chuyển nhượng SIM",
            "Hà Nội, Việt Nam",
            stampBoxes,
            CancellationToken.None);

        // 3. Xác minh PAdES mật mã + chữ ký & tem đã thực sự được chèn vào trang cuối + chuẩn Font Unicode
        var verifyResult = await pdfSigner.VerifyPdfPadesAsync(padesResult.SignedPdfBytes);
        verifyResult.IsValid.Should().BeTrue();
        verifyResult.SignatureCount.Should().Be(1);

        string lastPageText;
        int signedLastPageBytesLen;
        PdfRectangle? headerA;
        PdfRectangle? subnoteA;
        PdfRectangle? sigSmartCa;
        PdfRectangle? sigSoftHsm;
        PdfRectangle? sigPlatform;
        PdfRectangle? signerNameA;
        using (var signedReader = new PdfReader(new MemoryStream(padesResult.SignedPdfBytes)))
        using (var signedDoc = new PdfDocument(signedReader))
        {
            var lastPage = signedDoc.GetLastPage();
            signedLastPageBytesLen = lastPage.GetContentBytes().Length;
            lastPageText = PdfTextExtractor.GetTextFromPage(lastPage);

            headerA = FindFirstRect(lastPage, @"BÊN CHUYỂN QUYỀN");
            subnoteA = FindFirstRect(lastPage, @"Đã ký chữ ký số");
            sigSoftHsm = FindFirstRect(lastPage, @"ĐÃ KÝ \(SOFTHSM PIN\)");
            sigSmartCa = FindFirstRect(lastPage, @"ĐÃ KÝ SỐ \(VNPT SMARTCA\)");
            sigPlatform = FindFirstRect(lastPage, @"NIÊM PHONG PAdES X\.509");
            signerNameA = FindFirstRect(lastPage, @"Nguyễn Văn Bán");
        }

        signedLastPageBytesLen.Should().BeGreaterThan(rawLastPageBytesLen);
        lastPageText.Should().Contain("VNPT SMARTCA");
        lastPageText.Should().Contain("PAdES X.509");

        // Toàn bộ khối xác nhận nằm chung 1 trang và đúng thứ tự dọc từ trên xuống dưới: Tiêu đề -> Ghi chú -> Chữ ký -> Tên
        headerA.Should().NotBeNull();
        subnoteA.Should().NotBeNull();
        sigSoftHsm.Should().NotBeNull();
        sigSmartCa.Should().NotBeNull();
        sigPlatform.Should().NotBeNull();
        signerNameA.Should().NotBeNull();

        headerA!.GetY().Should().BeGreaterThan(subnoteA!.GetY());
        subnoteA.GetY().Should().BeGreaterThan(sigSoftHsm!.GetY());
        subnoteA.GetY().Should().BeGreaterThan(sigSmartCa!.GetY());
        subnoteA.GetY().Should().BeGreaterThan(sigPlatform!.GetY());
        sigSoftHsm.GetY().Should().BeGreaterThan(signerNameA!.GetY());
        sigSmartCa.GetY().Should().BeGreaterThan(signerNameA.GetY());
        sigPlatform.GetY().Should().BeGreaterThan(signerNameA.GetY());

        // Căn đúng cột ngang (Col 1: 36..208.6, Col 2: 208.6..381.2, Col 3: 381.2..559)
        sigSoftHsm.GetX().Should().BeGreaterThanOrEqualTo(36f);
        (sigSoftHsm.GetX() + sigSoftHsm.GetWidth()).Should().BeLessThanOrEqualTo(208.6f);
        sigSmartCa.GetX().Should().BeGreaterThanOrEqualTo(208.6f);
        (sigSmartCa.GetX() + sigSmartCa.GetWidth()).Should().BeLessThanOrEqualTo(381.2f);
        sigPlatform.GetX().Should().BeGreaterThanOrEqualTo(381.2f);
        (sigPlatform.GetX() + sigPlatform.GetWidth()).Should().BeLessThanOrEqualTo(559f);

        var fontValidator = new PdfFontValidatorService(NullLogger<PdfFontValidatorService>.Instance);
        var fontAudit = await fontValidator.AuditPdfStreamAsync(new MemoryStream(padesResult.SignedPdfBytes));
        fontAudit.IsCrossDeviceSafe.Should().BeTrue();
        fontAudit.UnembeddedFonts.Should().BeEmpty();
        fontAudit.LegacyNonUnicodeFonts.Should().BeEmpty();
    }

    /* ─── MỤC 4: Thông báo từ chối rõ ràng khi trùng CCCD ─── */

    [Fact]
    public async Task M4_SubmitEkyc_WhenDuplicateIdentityNumber_ShouldSaveRejectedRecordAndThrowClearMessage()
    {
        var userId = Guid.NewGuid();
        var user = new UserAccount
        {
            Id = userId,
            UserName = "user_dup",
            Email = "dup@trustsim.vn",
            UserProfile = new UserProfile
            {
                Id = Guid.NewGuid(),
                UserAccountId = userId,
                VerificationStatus = VerificationStatus.PENDING_VERIFICATION
            }
        };

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.Users.GetByIdAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        mockUow.Setup(u => u.Users.ExistsByIdentityNumberAsync("012345678901", userId, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        mockUow.Setup(u => u.IdentityVerifications.GetLatestByUserIdAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync((IdentityVerification?)null);

        IdentityVerification? savedVerification = null;
        mockUow.Setup(u => u.IdentityVerifications.AddAsync(It.IsAny<IdentityVerification>(), It.IsAny<CancellationToken>()))
            .Callback<IdentityVerification, CancellationToken>((v, _) => savedVerification = v)
            .Returns(Task.CompletedTask);

        var mockRekognition = new Mock<IAwsRekognitionService>();
        mockRekognition.Setup(r => r.ValidateSelfieFaceAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new FaceDetectionResult { IsValid = true, FaceCount = 1 });
        mockRekognition.Setup(r => r.ExtractDocumentTextAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OcrExtractionResult { IsSuccess = true, IdentityNumber = "012345678901", FullName = "Trùng CCCD", RawJson = "{}" });

        var mockStorage = new Mock<ICloudStorageService>();
        var handler = new SubmitEkycVerificationCommandHandler(
            mockRekognition.Object,
            mockStorage.Object,
            Mock.Of<IPkiKeyService>(),
            mockUow.Object,
            Options.Create(new AwsRekognitionSettings()),
            NullLogger<SubmitEkycVerificationCommandHandler>.Instance);

        var command = new SubmitEkycVerificationCommand(
            CreateImageFile("front.jpg"),
            CreateImageFile("back.jpg"),
            CreateImageFile("selfie.jpg"),
            userId);

        var ex = await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(command, CancellationToken.None));

        ex.Message.Should().Contain("bị từ chối").And.Contain("CMND/CCCD");
        savedVerification.Should().NotBeNull();
        savedVerification!.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        savedVerification.RejectionReason.Should().Be(IdentityRejectionMessages.DuplicateIdentitySubmitted);
        user.UserProfile!.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        mockStorage.Verify(s => s.UploadImageBytesAsync(It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task M4_ConfirmEkyc_WhenDuplicateIdentityNumber_ShouldPersistRejectedRecordAndThrowClearMessage()
    {
        var userId = Guid.NewGuid();
        var profile = new UserProfile
        {
            Id = Guid.NewGuid(),
            UserAccountId = userId,
            VerificationStatus = VerificationStatus.PENDING_VERIFICATION
        };
        var user = new UserAccount { Id = userId, UserName = "confirm_dup", Email = "confirm@trustsim.vn", UserProfile = profile };
        var verification = new IdentityVerification
        {
            Id = Guid.NewGuid(),
            UserProfileId = profile.Id,
            UserProfile = profile,
            VerificationStatus = VerificationStatus.PENDING_VERIFICATION,
            ReviewExpiresAt = DateTime.UtcNow.AddMinutes(30)
        };

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.Users.GetByIdAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        mockUow.Setup(u => u.IdentityVerifications.GetByIdAsync(verification.Id, It.IsAny<CancellationToken>())).ReturnsAsync(verification);
        mockUow.Setup(u => u.IdentityVerifications.GetLatestByUserIdAsync(userId, It.IsAny<CancellationToken>())).ReturnsAsync(verification);
        mockUow.Setup(u => u.Users.ExistsByIdentityNumberAsync("012345678901", userId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var handler = new ConfirmEkycCommandHandler(mockUow.Object, Options.Create(new AwsRekognitionSettings()));
        var command = new ConfirmEkycCommand(
            verification.Id,
            userId,
            new EkycReviewedData("Nguyễn Văn Trùng", "012345678901", "1995-03-25", "12 Nguyễn Huệ"),
            verification.ReviewVersion,
            Accepted: true);

        var ex = await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(command, CancellationToken.None));

        ex.Message.Should().Be(IdentityRejectionMessages.DuplicateIdentitySubmitted);
        verification.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        verification.RejectionReason.Should().Be(IdentityRejectionMessages.DuplicateIdentitySubmitted);
        profile.VerificationStatus.Should().Be(VerificationStatus.REJECTED);
        mockUow.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task M4_ReviewKyc_WhenApprovedWithDuplicateIdentityNumber_ShouldThrowClearAdminMessage()
    {
        var applicantId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var profile = new UserProfile
        {
            Id = Guid.NewGuid(),
            UserAccountId = applicantId,
            VerificationStatus = VerificationStatus.PENDING_VERIFICATION
        };
        var reviewedData = new EkycReviewedData("Nguyễn Văn Trùng", "012345678901", "1995-03-25", "12 Nguyễn Huệ");
        var verification = new IdentityVerification
        {
            Id = Guid.NewGuid(),
            UserProfileId = profile.Id,
            UserProfile = profile,
            VerificationStatus = VerificationStatus.PENDING_VERIFICATION,
            UserConfirmedAt = DateTime.UtcNow,
            ReviewedDataJson = JsonSerializer.Serialize(reviewedData)
        };

        var mockUow = new Mock<IUnitOfWork>();
        mockUow.Setup(u => u.IdentityVerifications.GetByIdAsync(verification.Id, It.IsAny<CancellationToken>())).ReturnsAsync(verification);
        mockUow.Setup(u => u.IdentityVerifications.GetLatestByUserIdAsync(applicantId, It.IsAny<CancellationToken>())).ReturnsAsync(verification);
        mockUow.Setup(u => u.Users.ExistsByIdentityNumberAsync("012345678901", applicantId, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var handler = new ReviewKycCommandHandler(mockUow.Object);
        var ex = await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(
            new ReviewKycCommand(VerificationStatus.VERIFIED, null, verification.Id, adminId, verification.ReviewVersion, true),
            CancellationToken.None));

        ex.Message.Should().Be(IdentityRejectionMessages.DuplicateIdentityAdminApprovalBlocked);
    }

    /* ─── BUG 1: ReceiveAuctionFailed không bắn nhầm vào auctions_listing ─── */

    [Fact]
    public async Task Bug1_AuctionRealtimeNotifier_NotifyAuctionFailed_MustScopeFailedEventToAuctionGroupOnly()
    {
        var auctionId = Guid.NewGuid();
        var expectedGroup = $"auction_{auctionId.ToString().ToLower()}";

        var mockClients = new Mock<IHubClients<IAuctionHubClient>>();
        var mockAuctionRoomClient = new Mock<IAuctionHubClient>();
        var mockListingClient = new Mock<IAuctionHubClient>();

        mockClients.Setup(c => c.Group(expectedGroup)).Returns(mockAuctionRoomClient.Object);
        mockClients.Setup(c => c.Group("auctions_listing")).Returns(mockListingClient.Object);

        var mockHubContext = new Mock<IHubContext<AuctionHub, IAuctionHubClient>>();
        mockHubContext.Setup(h => h.Clients).Returns(mockClients.Object);

        var notifier = new AuctionRealtimeNotifier(mockHubContext.Object, NullLogger<AuctionRealtimeNotifier>.Instance);

        await notifier.NotifyAuctionFailedAsync(auctionId, "Không đạt giá sàn", CancellationToken.None);

        mockAuctionRoomClient.Verify(c => c.ReceiveAuctionFailed("Không đạt giá sàn"), Times.Once);
        mockListingClient.Verify(c => c.ReceiveAuctionFailed(It.IsAny<string>()), Times.Never);
        mockListingClient.Verify(c => c.ReceiveAuctionStatusChanged(auctionId, "FAILED", null, null), Times.Once);
        mockClients.Verify(c => c.Groups(It.IsAny<IReadOnlyList<string>>()), Times.Never);
    }

    /* ─── BUG 2 (2B): Consultant chỉ được xem & duyệt bằng chứng sau khi Claim ─── */

    [Fact]
    public async Task Bug2_2B_ConsultantAccess_ShouldRequireClaimBeforeViewingTradeImagesOrReviewing_AndAllowAfterClaim()
    {
        var tradeId = Guid.NewGuid();
        var auctionId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var consultantId = Guid.NewGuid();

        var simTransfer = new SimTransfer
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = tradeId,
            SimTransferStatus = SimTransferStatus.SELLER_PROOF_SUBMITTED
        };
        var imageId = Guid.NewGuid();
        var proof = new TransferProof
        {
            Id = Guid.NewGuid(),
            AuctionId = auctionId,
            SimTransferId = simTransfer.Id,
            SimTransfer = simTransfer,
            SubmittedByUserId = sellerId,
            ProofType = TransferProofType.SELLER_HANDOVER,
            ProofStatus = ProofStatus.PENDING,
            Description = "Hồ sơ sang tên",
            AssignedToUserId = null
        };
        proof.AddImage(new TransferProofImage
        {
            Id = imageId,
            TransferProofId = proof.Id,
            ImageUrl = "proofs/sample.jpg",
            FileName = "sample.jpg",
            ContentType = "image/jpeg",
            SortOrder = 0
        });
        simTransfer.AddTransferProof(proof);

        var trade = new TradeTransaction
        {
            Id = tradeId,
            AuctionId = auctionId,
            SellerId = sellerId,
            BuyerId = buyerId,
            TradeTransactionCode = "TRD-2B-001",
            SimTransfer = simTransfer
        };

        var mockUow = new Mock<IUnitOfWork> { DefaultValue = DefaultValue.Mock };
        mockUow.Setup(u => u.TradeTransactions.GetByIdAsync(tradeId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);
        mockUow.Setup(u => u.TradeTransactions.GetByAuctionIdAsync(auctionId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);
        mockUow.Setup(u => u.TradeTransactions.GetTransferProofByIdAsync(proof.Id, It.IsAny<CancellationToken>())).ReturnsAsync(proof);

        var mockStorage = new Mock<ICloudStorageService>();
        mockStorage.Setup(s => s.GetFileAsync("proofs/sample.jpg", It.IsAny<CancellationToken>()))
            .ReturnsAsync((new byte[] { 1, 2, 3 }, "image/jpeg"));

        var detailsHandler = new GetSimTransferDetailsQueryHandler(
            mockUow.Object,
            Mock.Of<IPdfContractService>(),
            Mock.Of<IPdfSigningService>(),
            mockStorage.Object,
            NullLogger<GetSimTransferDetailsQueryHandler>.Instance,
            Options.Create(new PlatformFeeSettings()));
        var imageHandler = new GetTransferProofImageContentQueryHandler(mockUow.Object, mockStorage.Object);
        var reviewHandler = new ReviewSimTransferProofCommandHandler(
            mockUow.Object,
            Mock.Of<ILedgerService>(),
            Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(),
            Mock.Of<IPdfSigningService>(),
            mockStorage.Object,
            Mock.Of<IAuctionDelayQueueService>(),
            NullLogger<ReviewSimTransferProofCommandHandler>.Instance,
            Options.Create(new PlatformFeeSettings()),
            Options.Create(new TransferProofReviewSettings { EnforceStrictVersionAndAssignment = false }));

        // 1. Chưa Claim -> Consultant bị từ chối xem chi tiết, xem ảnh và duyệt
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => detailsHandler.Handle(
            new GetSimTransferDetailsQuery(tradeId, consultantId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => imageHandler.Handle(
            new GetTransferProofImageContentQuery(proof.Id, imageId, consultantId, IsStaff: true, IsConsultant: true),
            CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => reviewHandler.Handle(
            new ReviewSimTransferProofCommand(proof.Id, consultantId, IsApproved: false, RejectionReason: "Mờ", ExpectedVersion: null, IsAdmin: false, IsConsultant: true),
            CancellationToken.None));

        // 2. Sau khi Claim -> Consultant xem được chi tiết Trade, ảnh và thao tác duyệt/từ chối
        proof.AssignedToUserId = consultantId;

        var tradeDetails = await detailsHandler.Handle(
            new GetSimTransferDetailsQuery(tradeId, consultantId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);
        tradeDetails.TradeId.Should().Be(tradeId);
        tradeDetails.IsSeller.Should().BeFalse();
        tradeDetails.IsBuyer.Should().BeFalse();
        tradeDetails.Proofs.Should().ContainSingle(p => p.Id == proof.Id);

        var imageContent = await imageHandler.Handle(
            new GetTransferProofImageContentQuery(proof.Id, imageId, consultantId, IsStaff: true, IsConsultant: true),
            CancellationToken.None);
        imageContent.Content.Should().BeEquivalentTo(new byte[] { 1, 2, 3 });

        var reviewResult = await reviewHandler.Handle(
            new ReviewSimTransferProofCommand(proof.Id, consultantId, IsApproved: false, RejectionReason: "Ảnh bị mờ góc", ExpectedVersion: null, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);
        reviewResult.Should().NotBeNull();
        proof.ProofStatus.Should().Be(ProofStatus.REJECTED);
        proof.RejectionReason.Should().Be("Ảnh bị mờ góc");
    }

    /* ─── FIX 1 (Mobile 403): Cập nhật giá niêm yết SIM cho chủ sở hữu ─── */

    [Fact]
    public async Task Fix1_UpdateSimPrice_ShouldAllowActiveOwnerAndAdmin_BlockNonOwnerWith403_AndBlockLockedSimStatus()
    {
        var simId = Guid.NewGuid();
        var ownerId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();

        var carrier = new SimCarrier { Id = Guid.NewGuid(), CarrierName = "Viettel", CarrierCode = "VT" };
        var prefix = new PhonePrefix { Id = Guid.NewGuid(), PrefixValue = "098", SimCarrierId = carrier.Id, SimCarrier = carrier };
        var sim = new SimNumber
        {
            Id = simId,
            PhoneNumber = "0988123456",
            SimStatus = SimStatus.AVAILABLE,
            Price = 5_000_000m,
            PhonePrefixId = prefix.Id,
            PhonePrefix = prefix
        };

        var activeOwnership = new SimOwnership
        {
            Id = Guid.NewGuid(),
            SimNumberId = simId,
            UserAccountId = ownerId,
            OwnershipStatus = OwnershipStatus.ACTIVE
        };

        var mockUow = new Mock<IUnitOfWork> { DefaultValue = DefaultValue.Mock };
        mockUow.Setup(u => u.SimNumbers.GetByIdAsync(simId, It.IsAny<CancellationToken>())).ReturnsAsync(sim);
        mockUow.Setup(u => u.SimOwnerships.GetActiveOwnershipsBySimNumberIdAsync(simId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SimOwnership> { activeOwnership });

        var handler = new UpdateSimPriceCommandHandler(mockUow.Object);

        // 1. Chủ sở hữu hợp lệ cập nhật giá thành công
        var updated = await handler.Handle(
            new UpdateSimPriceCommand(simId, 25_000_000m, ownerId, IsAdmin: false),
            CancellationToken.None);
        updated.Price.Should().Be(25_000_000m);
        sim.Price.Should().Be(25_000_000m);

        // 2. Người dùng khác không phải chủ SIM bị chặn 403 Forbidden
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => handler.Handle(
            new UpdateSimPriceCommand(simId, 30_000_000m, otherUserId, IsAdmin: false),
            CancellationToken.None));

        // 3. Admin có thể cập nhật khi SIM hợp lệ
        var adminUpdated = await handler.Handle(
            new UpdateSimPriceCommand(simId, 28_000_000m, otherUserId, IsAdmin: true),
            CancellationToken.None);
        adminUpdated.Price.Should().Be(28_000_000m);

        // 4. SIM đang đấu giá (IN_AUCTION) bị chặn 400 BadRequest
        sim.SimStatus = SimStatus.IN_AUCTION;
        await Assert.ThrowsAsync<BadRequestException>(() => handler.Handle(
            new UpdateSimPriceCommand(simId, 35_000_000m, ownerId, IsAdmin: false),
            CancellationToken.None));
    }

    /* ─── FIX 2 (Claim theo Phiên): Reject -> Nộp lại & Buyer nộp tự gán cho người đã Claim ─── */

    [Fact]
    public async Task Fix2_AuctionLevelClaim_ShouldPersistAcrossRejectionResubmissionBuyerProof_AndSyncOnReassignOrUnassign()
    {
        var dbName = $"auction-claim-{Guid.NewGuid():N}";
        var now = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc);
        var clockMock = new Mock<ISystemClock>();
        clockMock.SetupGet(c => c.UtcNow).Returns(() => now);

        var adminId = Guid.NewGuid();
        var consultantAId = Guid.NewGuid();
        var consultantBId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();

        var dbOptions = new DbContextOptionsBuilder<TrustSimDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;

        Guid initialProofId;
        Guid tradeId;
        Guid auctionId;

        await using (var seedCtx = new TestTrustSimDbContext(dbOptions))
        {
            seedCtx.UserAccounts.AddRange(
                TransferProofReviewQueueTests.CreateUser(adminId, "admin_x", "Admin X", UserRole.ADMIN),
                TransferProofReviewQueueTests.CreateUser(consultantAId, "staff_a", "Nhân viên A", UserRole.CONSULTANT),
                TransferProofReviewQueueTests.CreateUser(consultantBId, "staff_b", "Nhân viên B", UserRole.CONSULTANT),
                TransferProofReviewQueueTests.CreateUser(sellerId, "seller_x", "Người bán X", UserRole.USER),
                TransferProofReviewQueueTests.CreateUser(buyerId, "buyer_x", "Người mua X", UserRole.USER));

            (initialProofId, tradeId, auctionId) = TransferProofReviewQueueTests.SeedTradeWithProof(
                seedCtx, sellerId, buyerId, "TRD-AUC-01", "AUC-CLAIM-01", "0989000111",
                ProofStatus.PENDING, assignedTo: null, dueAt: null, isPriority: false, createdAt: now);

            await seedCtx.SaveChangesAsync();
        }

        await using var ctx = new TestTrustSimDbContext(dbOptions);
        var uow = new Mock<IUnitOfWork>();
        uow.SetupGet(u => u.TradeTransactions).Returns(new TradeTransactionRepository(ctx));
        uow.SetupGet(u => u.TransferProofReviews).Returns(new TransferProofReviewRepository(ctx));
        uow.SetupGet(u => u.Users).Returns(new UserAccountRepository(ctx));
        uow.SetupGet(u => u.Notifications).Returns(new NotificationRepository(ctx));
        uow.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).Returns((CancellationToken ct) => ctx.SaveChangesAsync(ct));
        uow.Setup(u => u.ClearChangeTracker()).Callback(() => ctx.ChangeTracker.Clear());
        uow.Setup(u => u.BeginTransactionAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        uow.Setup(u => u.CommitTransactionAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        uow.Setup(u => u.RollbackTransactionAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var storageMock = new Mock<ICloudStorageService>();
        storageMock.Setup(s => s.UploadImageAsync(It.IsAny<IFormFile>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => $"https://cdn.trustsim.vn/sim-transfer/{Guid.NewGuid():N}.jpg");
        storageMock.Setup(s => s.GetFileAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((new byte[] { 7, 8, 9 }, "image/jpeg"));

        var reviewSettings = Options.Create(new TransferProofReviewSettings { SlaHours = 24, EnforceStrictVersionAndAssignment = false });
        var feeOptions = Options.Create(new PlatformFeeSettings());
        var assignmentHandler = new TransferProofReviewAssignmentHandlers(
            uow.Object, clockMock.Object, reviewSettings, NullLogger<TransferProofReviewAssignmentHandlers>.Instance);
        var queueHandler = new TransferProofReviewQueryHandlers(uow.Object, clockMock.Object, Options.Create(new QueryLimitSettings()));
        var detailsHandler = new GetSimTransferDetailsQueryHandler(
            uow.Object, Mock.Of<IPdfContractService>(), Mock.Of<IPdfSigningService>(), storageMock.Object, NullLogger<GetSimTransferDetailsQueryHandler>.Instance, feeOptions);
        var imageHandler = new GetTransferProofImageContentQueryHandler(uow.Object, storageMock.Object);
        var reviewHandler = new ReviewSimTransferProofCommandHandler(
            uow.Object, Mock.Of<ILedgerService>(), Mock.Of<INotificationService>(),
            Mock.Of<IPdfContractService>(), Mock.Of<IPdfSigningService>(), storageMock.Object,
            Mock.Of<IAuctionDelayQueueService>(), NullLogger<ReviewSimTransferProofCommandHandler>.Instance, feeOptions, reviewSettings, clockMock.Object);
        var submitHandler = new SubmitMultipleTransferProofsCommandHandler(
            uow.Object, storageMock.Object, Mock.Of<INotificationService>(),
            Mock.Of<IAuctionDelayQueueService>(), Options.Create(new TradeDeadlineSettings { LiquidationSigningDeadlineHours = 72 }),
            NullLogger<SubmitMultipleTransferProofsCommandHandler>.Instance,
            feeOptions, reviewSettings, clockMock.Object);

        // 1. Nhân viên A claim phiên thông qua proof đầu tiên của Người bán
        var claimed = await assignmentHandler.Handle(
            new ClaimTransferProofCommand(initialProofId, consultantAId, IsAdmin: false, IsConsultant: true, ExpectedVersion: 1),
            CancellationToken.None);
        claimed.AssignedToUserId.Should().Be(consultantAId);

        var auctionAfterClaim = await ctx.Auctions.AsNoTracking().SingleAsync(a => a.Id == auctionId);
        auctionAfterClaim.AssignedProofReviewerId.Should().Be(consultantAId);

        // Nhân viên B cố claim lại cùng phiên -> 409 Conflict
        await Assert.ThrowsAsync<TransferProofStateConflictException>(() => assignmentHandler.Handle(
            new ClaimTransferProofCommand(initialProofId, consultantBId, IsAdmin: false, IsConsultant: true, ExpectedVersion: 2),
            CancellationToken.None));

        // 2. Nhân viên A từ chối hồ sơ lần 1 của Người bán
        await reviewHandler.Handle(
            new ReviewSimTransferProofCommand(initialProofId, consultantAId, IsApproved: false, RejectionReason: "Ảnh bị mờ", ExpectedVersion: null, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);

        // 3. Người bán nộp lại hồ sơ lần 2 -> lập tức tự gán cho Nhân viên A & hiện ở tab MINE (không vào UNASSIGNED)
        now = now.AddMinutes(5);
        var resubmitDetails = await submitHandler.Handle(
            new SubmitMultipleTransferProofsCommand(tradeId, sellerId, new List<IFormFile> { CreateImageFile("seller_v2.jpg") }, TransferProofType.SELLER_HANDOVER, "Nộp lại rõ nét"),
            CancellationToken.None);

        var resubmittedProofDto = resubmitDetails.Proofs.First(p => p.Id != initialProofId && p.ProofType == "SELLER_HANDOVER");
        resubmittedProofDto.AssignedToUserId.Should().Be(consultantAId);

        var unassignedQueueAfterResubmit = await queueHandler.Handle(
            new GetTransferProofReviewQueueQuery("UNASSIGNED", consultantBId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);
        unassignedQueueAfterResubmit.Items.Should().NotContain(i => i.ProofId == resubmittedProofDto.Id);

        var mineQueueForA = await queueHandler.Handle(
            new GetTransferProofReviewQueueQuery("MINE", consultantAId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);
        mineQueueForA.Items.Should().ContainSingle(i => i.ProofId == resubmittedProofDto.Id && i.Capabilities.CanReview && !i.Capabilities.CanClaim);

        // Nhân viên A xem được Trade, ảnh mới và duyệt luôn không cần claim lại
        var detailsForA = await detailsHandler.Handle(new GetSimTransferDetailsQuery(tradeId, consultantAId, IsAdmin: false, IsConsultant: true), CancellationToken.None);
        detailsForA.Proofs.Should().Contain(p => p.Id == resubmittedProofDto.Id);
        var imgA = await imageHandler.Handle(
            new GetTransferProofImageContentQuery(resubmittedProofDto.Id, resubmittedProofDto.Images[0].Id, consultantAId, IsStaff: true, IsConsultant: true),
            CancellationToken.None);
        imgA.Content.Should().Equal(7, 8, 9);

        // Nhân viên B vẫn bị chặn 403 Forbidden
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => detailsHandler.Handle(
            new GetSimTransferDetailsQuery(tradeId, consultantBId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => imageHandler.Handle(
            new GetTransferProofImageContentQuery(resubmittedProofDto.Id, resubmittedProofDto.Images[0].Id, consultantBId, IsStaff: true, IsConsultant: true),
            CancellationToken.None));

        // 4. Nhân viên A duyệt hồ sơ lần 2 của Người bán -> Người mua nộp ảnh nghiệm thu -> tự động gán cho Nhân viên A
        now = now.AddMinutes(5);
        await reviewHandler.Handle(
            new ReviewSimTransferProofCommand(resubmittedProofDto.Id, consultantAId, IsApproved: true, RejectionReason: null, ExpectedVersion: null, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);

        now = now.AddMinutes(5);
        var buyerSubmitDetails = await submitHandler.Handle(
            new SubmitMultipleTransferProofsCommand(tradeId, buyerId, new List<IFormFile> { CreateImageFile("buyer_v1.jpg") }, TransferProofType.BUYER_RECEIPT, "Đã nhận SIM"),
            CancellationToken.None);
        var buyerProofDto = buyerSubmitDetails.Proofs.First(p => p.ProofType == "BUYER_RECEIPT");
        buyerProofDto.AssignedToUserId.Should().Be(consultantAId);

        var buyerMineQueueForA = await queueHandler.Handle(
            new GetTransferProofReviewQueueQuery("MINE", consultantAId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None);
        buyerMineQueueForA.Items.Should().ContainSingle(i => i.ProofId == buyerProofDto.Id && i.Capabilities.CanReview);

        // 5. Admin Reassign phiên sang Nhân viên B -> Nhân viên B thấy toàn bộ phiên/ảnh, Nhân viên A mất quyền (403)
        now = now.AddMinutes(1);
        await assignmentHandler.Handle(
            new ReassignTransferProofCommand(buyerProofDto.Id, adminId, IsAdmin: true, consultantBId, "Chuyển ca trực", now.AddHours(12), ExpectedVersion: 1),
            CancellationToken.None);

        var auctionAfterReassign = await ctx.Auctions.AsNoTracking().SingleAsync(a => a.Id == auctionId);
        auctionAfterReassign.AssignedProofReviewerId.Should().Be(consultantBId);

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => detailsHandler.Handle(
            new GetSimTransferDetailsQuery(tradeId, consultantAId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None));
        var imgOldForB = await imageHandler.Handle(
            new GetTransferProofImageContentQuery(resubmittedProofDto.Id, resubmittedProofDto.Images[0].Id, consultantBId, IsStaff: true, IsConsultant: true),
            CancellationToken.None);
        imgOldForB.Content.Should().Equal(7, 8, 9);

        // 6. Admin Unassign -> Phiên trở về chưa gán, cả A và B đều bị chặn 403
        now = now.AddMinutes(1);
        await assignmentHandler.Handle(
            new UnassignTransferProofCommand(buyerProofDto.Id, adminId, IsAdmin: true, "Trả về hàng đợi chung", ExpectedVersion: 2),
            CancellationToken.None);

        var auctionAfterUnassign = await ctx.Auctions.AsNoTracking().SingleAsync(a => a.Id == auctionId);
        auctionAfterUnassign.AssignedProofReviewerId.Should().BeNull();

        await Assert.ThrowsAsync<ForbiddenAccessException>(() => detailsHandler.Handle(
            new GetSimTransferDetailsQuery(tradeId, consultantBId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None));
        await Assert.ThrowsAsync<ForbiddenAccessException>(() => detailsHandler.Handle(
            new GetSimTransferDetailsQuery(tradeId, consultantAId, IsAdmin: false, IsConsultant: true),
            CancellationToken.None));
    }

    private static PdfRectangle? FindFirstRect(PdfPage page, string pattern)
    {
        var strategy = new RegexBasedLocationExtractionStrategy(pattern);
        new PdfCanvasProcessor(strategy).ProcessPageContent(page);
        return strategy.GetResultantLocations()?
            .Select(l => l.GetRectangle())
            .FirstOrDefault(r => r != null);
    }

    private static IFormFile CreateImageFile(string fileName)
    {
        var bytes = Encoding.UTF8.GetBytes("fake-image-content");
        var stream = new MemoryStream(bytes);
        return new FormFile(stream, 0, bytes.Length, "file", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg"
        };
    }
}
