using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using iText.Kernel.Pdf;
using iText.Layout;
using iText.Layout.Element;
using iText.Signatures;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using StackExchange.Redis;
using TrustSimBackend.API.Controllers;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Auction.Hubs;
using TrustSimBackend.Application.Features.Auction.Services;
using TrustSimBackend.Application.Features.System.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Commands;
using TrustSimBackend.Application.Features.Trade.DTOs.Requests;
using TrustSimBackend.Application.Features.Trade.DTOs.Responses;
using TrustSimBackend.Application.Features.Trade.Queries;
using TrustSimBackend.Domain.Entities.Identity;
using TrustSimBackend.Domain.Entities.Trade;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services;
using TrustSimBackend.Infrastructure.Workers.Trade;
using TrustSimBackend.Tests.Common;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class VnptSmartCaSigningTests : IDisposable
{
    private readonly Mock<IUnitOfWork> _uowMock;
    private readonly Mock<ITradeTransactionRepository> _tradeRepoMock;
    private readonly Mock<ISmartCaService> _smartCaServiceMock;
    private readonly Mock<IContractSigningQueueService> _signingQueueMock;
    private readonly Mock<IAuctionDelayQueueService> _delayQueueMock;
    private readonly InMemoryRedisBroker _redisBroker;
    private readonly ISmartCaSessionStore _sessionStore;
    private readonly ISmartCaSignatureVerifier _signatureVerifier;
    private readonly string _tempCertDir;

    public VnptSmartCaSigningTests()
    {
        _uowMock = new Mock<IUnitOfWork>();
        _tradeRepoMock = new Mock<ITradeTransactionRepository>();
        _smartCaServiceMock = new Mock<ISmartCaService>();
        _signingQueueMock = new Mock<IContractSigningQueueService>();
        _delayQueueMock = new Mock<IAuctionDelayQueueService>();

        _uowMock.Setup(u => u.TradeTransactions).Returns(_tradeRepoMock.Object);

        _redisBroker = new InMemoryRedisBroker();
        _sessionStore = new RedisSmartCaSessionStore(
            NullLogger<RedisSmartCaSessionStore>.Instance,
            _redisBroker.CreateMultiplexer());
        _signatureVerifier = new SmartCaSignatureVerifier();
        _tempCertDir = Path.Combine(Path.GetTempPath(), $"trustsim_pades_test_{Guid.NewGuid():N}");
    }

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
            // Ignore temp cleanup errors
        }
    }

    /* ═══════════════════════════════════════════════════════════════════
       P0: GATEWAY OUTAGE & SANDBOX SIMULATION GUARD
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task SmartCaService_GatewayOutage_WithDefaultSettings_ShouldFailClosedAndNotSimulate()
    {
        var defaultSettings = new SmartCaSettings();
        defaultSettings.EnableSandboxSimulation.Should().BeFalse();

        using var failingClient = new HttpClient(new ThrowingHttpMessageHandler(new HttpRequestException("VNPT gateway unreachable")));
        var sut = new SmartCaService(failingClient, Options.Create(defaultSettings), NullLogger<SmartCaService>.Instance);

        Func<Task> getCertAct = async () => await sut.GetUserCertificatesAsync("001099012345");
        await getCertAct.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*Không thể kết nối tới cổng chứng thực VNPT SmartCA*");

        var docHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("PDF"))).ToLowerInvariant();
        Func<Task> signAct = async () => await sut.InitiateSignHashAsync(new SmartCaSignHashRequestDto(
            "001099012345", "54010101TEST", "TX-01", "Ky hop dong", "DOC-01", docHash));
        await signAct.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*Không thể kết nối tới cổng ký số VNPT SmartCA*");
    }

    [Fact]
    public async Task SmartCaService_GatewayOutage_InProductionHostEvenIfSimulationEnabled_ShouldFailClosed()
    {
        var settings = new SmartCaSettings
        {
            Environment = "UAT",
            EnableSandboxSimulation = true
        };
        var prodEnv = new Mock<IHostEnvironment>();
        prodEnv.Setup(e => e.EnvironmentName).Returns(Environments.Production);

        using var failingClient = new HttpClient(new ThrowingHttpMessageHandler(new HttpRequestException("Gateway timeout")));
        var sut = new SmartCaService(failingClient, Options.Create(settings), NullLogger<SmartCaService>.Instance, prodEnv.Object);

        Func<Task> getCertAct = async () => await sut.GetUserCertificatesAsync("001099012345");
        await getCertAct.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*Không thể kết nối tới cổng chứng thực VNPT SmartCA*");

        var docHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("PDF"))).ToLowerInvariant();
        Func<Task> signAct = async () => await sut.InitiateSignHashAsync(new SmartCaSignHashRequestDto(
            "001099012345", "54010101TEST", "TX-02", "Ky hop dong", "DOC-02", docHash));
        await signAct.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*Không thể kết nối tới cổng ký số VNPT SmartCA*");
    }

    /* ═══════════════════════════════════════════════════════════════════
       P1: SHARED STORE ACROSS TWO API INSTANCES & FAIL-CLOSED ON OUTAGE
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task CompleteSmartCaContractSign_AcrossTwoApiInstancesSharingRedis_ShouldCompleteOnSecondHost()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { buyerKey.ToDto() });

        var tranCode = $"tran_host_a_{Guid.NewGuid():N}";
        _smartCaServiceMock.Setup(s => s.InitiateSignHashAsync(It.IsAny<SmartCaSignHashRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SmartCaSignHashRequestDto req, CancellationToken _) => new SmartCaSignInitiatedResultDto(
                true, 200, "sig_wait_for_user_confirm", req.TransactionId, tranCode, null, 300));

        var pdfBytes = Encoding.UTF8.GetBytes("SHARED_REDIS_MULTI_HOST_PDF");
        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(pdfBytes);

        // Host A: independent RedisSmartCaSessionStore connected to shared Redis broker
        var hostAStore = new RedisSmartCaSessionStore(
            NullLogger<RedisSmartCaSessionStore>.Instance,
            _redisBroker.CreateMultiplexer());

        var hostAInitiate = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            hostAStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance,
            pdfServiceMock.Object);

        var initiated = await hostAInitiate.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId, IpAddress: "10.0.1.10", UserAgent: "HostA"),
            CancellationToken.None);

        // Host B: brand-new RedisSmartCaSessionStore instance (simulates separate API host / restart) sharing same Redis broker
        var hostBStore = new RedisSmartCaSessionStore(
            NullLogger<RedisSmartCaSessionStore>.Instance,
            _redisBroker.CreateMultiplexer());

        var validSigBase64 = buyerKey.SignSha256Hex(initiated.DataToBeSignedHex);
        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(tranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(
                true, 200, "Success", initiated.TransactionId,
                new List<SmartCaSignatureItemDto>
                {
                    new(initiated.DocId, validSigBase64, null)
                }));

        var hostBComplete = CreateCompleteHandler(hostBStore);

        var completed = await hostBComplete.Handle(
            new CompleteSmartCaContractSignCommand(tranCode, tradeId, buyerId),
            CancellationToken.None);

        completed.SignatureRole.Should().Be("BUYER");
        completed.ContractStatus.Should().Be(ContractStatus.PARTIALLY_SIGNED.ToString());
        trade.TransferContract!.DigitalSignatures.Should().HaveCount(1);
    }

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenSharedRedisStoreUnavailable_ShouldFailClosed()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { buyerKey.ToDto() });

        var disconnectedRedis = new Mock<IConnectionMultiplexer>();
        disconnectedRedis.Setup(r => r.IsConnected).Returns(false);

        var unavailableStore = new RedisSmartCaSessionStore(
            NullLogger<RedisSmartCaSessionStore>.Instance,
            disconnectedRedis.Object);

        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Encoding.UTF8.GetBytes("PDF_BYTES"));

        var sut = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            unavailableStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance,
            pdfServiceMock.Object);

        Func<Task> act = async () => await sut.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Redis*không khả dụng*");
        _smartCaServiceMock.Verify(s => s.InitiateSignHashAsync(It.IsAny<SmartCaSignHashRequestDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /* ═══════════════════════════════════════════════════════════════════
       P1: ATOMIC CONCURRENT PDF SNAPSHOT CREATION
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenBuyerAndSellerInitiateConcurrently_ShouldConvergeOnSingleCanonicalPdfHash()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { buyerKey.ToDto() });
        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000222", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { sellerKey.ToDto() });

        // Force both concurrent calls to pass the initial GetContractSnapshotAsync (null) and render DIFFERENT bytes!
        var renderBarrier = new SemaphoreSlim(0, 2);
        var arrived = 0;
        var renderIndex = 0;

        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                var idx = Interlocked.Increment(ref renderIndex);
                if (Interlocked.Increment(ref arrived) == 2)
                {
                    renderBarrier.Release(2);
                }
                await renderBarrier.WaitAsync(TimeSpan.FromSeconds(5));
                return Encoding.UTF8.GetBytes($"CONCURRENT_PDF_RENDER_VARIANT_{idx}_{Guid.NewGuid():N}");
            });

        _smartCaServiceMock.Setup(s => s.InitiateSignHashAsync(It.IsAny<SmartCaSignHashRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SmartCaSignHashRequestDto req, CancellationToken _) => new SmartCaSignInitiatedResultDto(
                true, 200, "sig_wait_for_user_confirm", req.TransactionId, $"tran_{req.DocId}", null, 300));

        var hostAStore = new RedisSmartCaSessionStore(NullLogger<RedisSmartCaSessionStore>.Instance, _redisBroker.CreateMultiplexer());
        var hostBStore = new RedisSmartCaSessionStore(NullLogger<RedisSmartCaSessionStore>.Instance, _redisBroker.CreateMultiplexer());

        var buyerHandler = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object, _smartCaServiceMock.Object, hostAStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance, pdfServiceMock.Object);
        var sellerHandler = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object, _smartCaServiceMock.Object, hostBStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance, pdfServiceMock.Object);

        // Act: both parties initiate simultaneously on two hosts
        var tasks = new[]
        {
            buyerHandler.Handle(new InitiateSmartCaContractSignCommand(tradeId, buyerId), CancellationToken.None),
            sellerHandler.Handle(new InitiateSmartCaContractSignCommand(tradeId, sellerId), CancellationToken.None)
        };
        var results = await Task.WhenAll(tasks);

        // Assert: atomic SET NX guarantees exactly ONE winning PDF snapshot, and BOTH parties receive the same SHA-256 hash
        results[0].DataToBeSignedHex.Should().Be(results[1].DataToBeSignedHex);
        var winningSnapshot = await _sessionStore.GetContractSnapshotAsync(tradeId);
        winningSnapshot.Should().NotBeNull();
        winningSnapshot!.Sha256Hex.Should().Be(results[0].DataToBeSignedHex);
        Convert.ToHexString(SHA256.HashData(winningSnapshot.RawPdfBytes)).ToLowerInvariant()
            .Should().Be(results[0].DataToBeSignedHex);
    }

    /* ═══════════════════════════════════════════════════════════════════
       P2: CLIENT SESSION RECOVERY AFTER RELOAD / RESTART
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task GetPendingSmartCaSignQuery_WhenSessionActive_ShouldRecoverTranCodeAndDeepLinkForOwnerOnly()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { buyerKey.ToDto() });

        var tranCode = $"tran_recover_{Guid.NewGuid():N}";
        _smartCaServiceMock.Setup(s => s.InitiateSignHashAsync(It.IsAny<SmartCaSignHashRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SmartCaSignHashRequestDto req, CancellationToken _) => new SmartCaSignInitiatedResultDto(
                true, 200, "sig_wait_for_user_confirm", req.TransactionId, tranCode, null, 300));

        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Encoding.UTF8.GetBytes("RECOVER_SESSION_PDF"));

        var initiateHandler = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object, _smartCaServiceMock.Object, _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance, pdfServiceMock.Object);

        await initiateHandler.Handle(new InitiateSmartCaContractSignCommand(tradeId, buyerId), CancellationToken.None);

        var queryHandler = new GetPendingSmartCaSignQueryHandler(_uowMock.Object, _sessionStore);

        // Buyer recovers pending signing transaction after page reload/app restart
        var buyerRecovered = await queryHandler.Handle(new GetPendingSmartCaSignQuery(tradeId, buyerId), CancellationToken.None);
        buyerRecovered.Should().NotBeNull();
        buyerRecovered!.TranCode.Should().Be(tranCode);
        buyerRecovered.DeepLinkUrl.Should().Be($"vnptsmartca://sign?tranCode={tranCode}");
        buyerRecovered.ExpiredInSeconds.Should().BeGreaterThan(0);

        // Seller has no pending session yet -> returns null
        var sellerRecovered = await queryHandler.Handle(new GetPendingSmartCaSignQuery(tradeId, sellerId), CancellationToken.None);
        sellerRecovered.Should().BeNull();

        // Outsider is forbidden
        Func<Task> outsiderAct = async () => await queryHandler.Handle(new GetPendingSmartCaSignQuery(tradeId, outsiderId), CancellationToken.None);
        await outsiderAct.Should().ThrowAsync<ForbiddenAccessException>();
    }

    /* ═══════════════════════════════════════════════════════════════════
       P1: INDEPENDENT FINAL PDF & PADES PLATFORM SEAL VERIFICATION
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task PdfSigningBackgroundWorker_WithRealPdfSigningService_ShouldProduceValidPadesPlatformSealAndVerifiableSmartCaEvidence()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        // 1. Build a real valid PDF document
        var realRawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { buyerKey.ToDto() });
        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000222", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { sellerKey.ToDto() });

        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(realRawPdfBytes);
        pdfServiceMock.Setup(p => p.GetStampBoxesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SignatureStampBoxDto>());

        _smartCaServiceMock.Setup(s => s.InitiateSignHashAsync(It.IsAny<SmartCaSignHashRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SmartCaSignHashRequestDto req, CancellationToken _) => new SmartCaSignInitiatedResultDto(
                true, 200, "sig_wait_for_user_confirm", req.TransactionId, $"tran_{req.DocId}", null, 300));

        // 2. Both parties initiate & complete SmartCA hash signing
        var initiateHandler = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object, _smartCaServiceMock.Object, _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance, pdfServiceMock.Object);
        var buyerInit = await initiateHandler.Handle(new InitiateSmartCaContractSignCommand(tradeId, buyerId), CancellationToken.None);
        var sellerInit = await initiateHandler.Handle(new InitiateSmartCaContractSignCommand(tradeId, sellerId), CancellationToken.None);

        var buyerSig = buyerKey.SignSha256Hex(buyerInit.DataToBeSignedHex);
        var sellerSig = sellerKey.SignSha256Hex(sellerInit.DataToBeSignedHex);

        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(buyerInit.TranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(true, 200, "Success", buyerInit.TransactionId,
                new List<SmartCaSignatureItemDto> { new(buyerInit.DocId, buyerSig, null) }));
        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(sellerInit.TranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(true, 200, "Success", sellerInit.TransactionId,
                new List<SmartCaSignatureItemDto> { new(sellerInit.DocId, sellerSig, null) }));

        var completeHandler = CreateCompleteHandler(_sessionStore);
        await completeHandler.Handle(new CompleteSmartCaContractSignCommand(buyerInit.TranCode, tradeId, buyerId), CancellationToken.None);
        await completeHandler.Handle(new CompleteSmartCaContractSignCommand(sellerInit.TranCode, tradeId, sellerId), CancellationToken.None);

        // 3. Run real PdfSigningService (temp PFX, unreachable TSA URL to hit fast fallback) via PdfSigningBackgroundWorker
        Directory.CreateDirectory(_tempCertDir);
        var pfxPath = Path.Combine(_tempCertDir, "platform_test.pfx");
        var signerConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DigitalSignature:CertPath"] = pfxPath,
                ["DigitalSignature:CertPassword"] = "TestPass2026!",
                ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/tsr"
            })
            .Build();
        var realPdfSigner = new PdfSigningService(NullLogger<PdfSigningService>.Instance, signerConfig);

        byte[]? uploadedSealedPdf = null;
        var cloudStorageMock = new Mock<ICloudStorageService>();
        cloudStorageMock.Setup(c => c.UploadImageBytesAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<byte[], string, string, string, CancellationToken>((bytes, _, _, _, _) => uploadedSealedPdf = bytes)
            .ReturnsAsync("https://cdn.trustsim.vn/contracts/final-sealed.pdf");
        var notifMock = new Mock<INotificationService>();

        var worker = CreateSealingWorker(pdfServiceMock.Object, realPdfSigner, cloudStorageMock.Object, notifMock.Object, _sessionStore);

        await worker.ProcessContractSigningAsync(tradeId, isAutoEnforced: false, CancellationToken.None);

        // 4. Independent verification of the final sealed PDF with iText7 SignatureUtil
        uploadedSealedPdf.Should().NotBeNull();
        var expectedRawHash = Convert.ToHexString(SHA256.HashData(realRawPdfBytes)).ToLowerInvariant();
        var sealedHash = Convert.ToHexString(SHA256.HashData(uploadedSealedPdf!)).ToLowerInvariant();
        trade.TransferContract!.DocumentHash.Should().Be(sealedHash);

        using (var ms = new MemoryStream(uploadedSealedPdf!))
        using (var reader = new PdfReader(ms))
        using (var pdfDoc = new PdfDocument(reader))
        {
            var sigUtil = new SignatureUtil(pdfDoc);
            var sigNames = sigUtil.GetSignatureNames();
            sigNames.Should().HaveCount(1);

            var pkcs7 = sigUtil.ReadSignatureData(sigNames[0]);
            pkcs7.VerifySignatureIntegrityAndAuthenticity().Should().BeTrue();
            pkcs7.GetReason().Should().Contain("Dấu niêm phong PAdES của nền tảng TrustSim");
            pkcs7.GetReason().Should().Contain(expectedRawHash);
        }

        // 5. Independently verify both Buyer & Seller SmartCA detached hash signatures persisted in DB against exact raw PDF hash
        trade.TransferContract.DigitalSignatures.Should().HaveCount(2);
        foreach (var sig in trade.TransferContract.DigitalSignatures)
        {
            using var meta = JsonDocument.Parse(sig.AuditMetadataJson!);
            meta.RootElement.GetProperty("SignatureModel").GetString()
                .Should().Be("SMARTCA_DETACHED_HASH_SIGNATURE_WITH_PLATFORM_PADES_SEAL");
            var storedHash = meta.RootElement.GetProperty("SignedDocumentHash").GetString()!;
            var storedCert = meta.RootElement.GetProperty("CertificateDataBase64").GetString()!;
            var storedSerial = meta.RootElement.GetProperty("SerialNumber").GetString()!;

            storedHash.Should().Be(expectedRawHash);
            var recheck = _signatureVerifier.Verify(sig.CryptographicSignature, expectedRawHash, storedCert, storedSerial, sig.SignedAt);
            recheck.IsValid.Should().BeTrue();
        }
    }

    /* ═══════════════════════════════════════════════════════════════════
       EXISTING & SECURITY REGRESSION TESTS
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task SmartCaService_GetUserCertificatesAsync_WhenGatewayReturns200_ShouldParseCertificateAndChainCorrectly()
    {
        var responseJson = """
        {
          "status_code": 200,
          "message": "Success",
          "data": {
            "user_certificates": [
              {
                "service_type": "SMARTCA",
                "service_name": "SMARTCA PERSONAL PRO",
                "cert_id": "fcfffddf-2bed-4dda-8276-d00b4c3df6c9",
                "cert_status": "Đang hoạt động",
                "serial_number": "54010101493c47d39f8a84b30ed55191",
                "cert_subject": "C=VN,ST=HÀ NỘI,CN=Nguyễn Văn A,UID=CCCD:001099012345",
                "cert_valid_from": "2025-01-01T00:00:00Z",
                "cert_valid_to": "2028-01-01T00:00:00Z",
                "cert_data": "MIIFQjCCBCqgAwIBAg==",
                "chain_data": {
                  "ca_cert": "MIIGNDCCBBygAwI==",
                  "root_cert": "MIIG/DCCBOSgAw=="
                },
                "transaction_id": "SP_CA_09940"
              }
            ]
          }
        }
        """;

        using var httpClient = CreateStubHttpClient(HttpStatusCode.OK, responseJson);
        var settings = Options.Create(new SmartCaSettings
        {
            BaseUrl = "https://rmgateway.vnptit.vn/sca/sp769",
            EnableSandboxSimulation = false
        });

        var sut = new SmartCaService(httpClient, settings, NullLogger<SmartCaService>.Instance);

        var certs = await sut.GetUserCertificatesAsync("001099012345", null, CancellationToken.None);

        certs.Should().HaveCount(1);
        certs[0].SerialNumber.Should().Be("54010101493c47d39f8a84b30ed55191");
        certs[0].CertStatus.Should().Be("Đang hoạt động");
        certs[0].CertDataBase64.Should().Be("MIIFQjCCBCqgAwIBAg==");
        certs[0].CaCertBase64.Should().Be("MIIGNDCCBBygAwI==");
    }

    [Fact]
    public async Task SmartCaService_GetUserCertificatesAsync_WhenGatewayReturns403CredentialInvalid_ShouldThrowForbiddenAccessException()
    {
        var errorJson = """
        {
          "status_code": 403,
          "message": "CREDENTIAL_STATUS_INVALID: Chứng thư số đã hết hạn hoặc bị thu hồi"
        }
        """;

        using var httpClient = CreateStubHttpClient(HttpStatusCode.Forbidden, errorJson);
        var settings = Options.Create(new SmartCaSettings
        {
            BaseUrl = "https://rmgateway.vnptit.vn/sca/sp769",
            EnableSandboxSimulation = false
        });

        var sut = new SmartCaService(httpClient, settings, NullLogger<SmartCaService>.Instance);

        Func<Task> act = async () => await sut.GetUserCertificatesAsync("001099012345", null, CancellationToken.None);

        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("*403 CREDENTIAL_STATUS_INVALID*");
    }

    [Fact]
    public async Task GetSmartCaCertificatesQuery_WhenCallerIsNeitherBuyerNorSeller_ShouldThrowForbiddenAccessException()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var outsiderId = Guid.NewGuid();

        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var sut = new GetSmartCaCertificatesQueryHandler(_uowMock.Object, _smartCaServiceMock.Object);

        Func<Task> act = async () => await sut.Handle(
            new GetSmartCaCertificatesQuery(tradeId, outsiderId),
            CancellationToken.None);

        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("*Bên Mua hoặc Bên Bán*");
    }

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenValidBuyerInitiatesV1AppConfirm_ShouldComputePdfSha256AndSavePendingSession()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        var cert = buyerKey.ToDto();

        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { cert });

        var expectedTranCode = $"tran_{Guid.NewGuid():N}";
        _smartCaServiceMock.Setup(s => s.InitiateSignHashAsync(It.IsAny<SmartCaSignHashRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SmartCaSignHashRequestDto req, CancellationToken _) => new SmartCaSignInitiatedResultDto(
                true, 200, "sig_wait_for_user_confirm", req.TransactionId, expectedTranCode, null, 300));

        var pdfBytes = Encoding.UTF8.GetBytes("SAMPLE_PDF_BINARY_CONTENT");
        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(pdfBytes);

        var sut = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance,
            pdfServiceMock.Object);

        var result = await sut.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId, IpAddress: "127.0.0.1", UserAgent: "xUnit-Test"),
            CancellationToken.None);

        result.TradeId.Should().Be(tradeId);
        result.SignatureRole.Should().Be("BUYER");
        result.TranCode.Should().Be(expectedTranCode);
        result.SerialNumber.Should().Be(buyerKey.SerialNumber);
        result.DataToBeSignedHex.Should().HaveLength(64);
        result.IsCompletedImmediately.Should().BeFalse();
        result.DeepLinkUrl.Should().Be($"vnptsmartca://sign?tranCode={expectedTranCode}");

        var storedSession = await _sessionStore.GetAsync(expectedTranCode);
        storedSession.Should().NotBeNull();
        storedSession!.TradeId.Should().Be(tradeId);
        storedSession.UserId.Should().Be(buyerId);
        storedSession.CertificateDataBase64.Should().Be(buyerKey.CertDataBase64);
        storedSession.ExpiresAtUtc.Should().BeAfter(DateTime.UtcNow);
    }

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenCertSubjectCompletelyMismatchesUserFullName_ShouldThrowBadRequestException()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var mismatchKey = CreateTestCert("C=VN,ST=HÀ NỘI,CN=Trần Thị Bích,UID=CCCD:001099000111");
        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { mismatchKey.ToDto() });

        var sut = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance);

        Func<Task> act = async () => await sut.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*không trùng khớp với chủ sở hữu chứng thư số SmartCA*");
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenBothPartiesSign_ShouldTransitionToFullySignedEnqueuePadesSealingAndBeIdempotentOnDuplicateWebhook()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        var pdfBytes = Encoding.UTF8.GetBytes("CANONICAL_CONTRACT_PDF_V1");
        var docHashHex = Convert.ToHexString(SHA256.HashData(pdfBytes)).ToLowerInvariant();

        trade.TransferContract!.DigitalSignatures.Add(new DigitalSignature
        {
            Id = Guid.NewGuid(),
            TransferContractId = trade.TransferContract.Id,
            UserId = sellerId,
            SignatureRole = SignatureRole.SELLER,
            AuthMethod = "VNPT_SMARTCA",
            CryptographicSignature = "SELLER_SIG_BASE64",
            AuditMetadataJson = JsonSerializer.Serialize(new { SignedDocumentHash = docHashHex }),
            SignedAt = DateTime.UtcNow.AddMinutes(-5)
        });

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        var validSigBase64 = buyerKey.SignSha256Hex(docHashHex);

        var buyerTranCode = $"tran_buyer_{Guid.NewGuid():N}";
        await _sessionStore.SaveAsync(new SmartCaPendingContractSession(
            TradeId: tradeId,
            UserId: buyerId,
            Role: SignatureRole.BUYER,
            CitizenId: "001099000111",
            SerialNumber: buyerKey.SerialNumber,
            CertificateDataBase64: buyerKey.CertDataBase64,
            TransactionId: $"TS_SCA_{Guid.NewGuid():N}",
            TranCode: buyerTranCode,
            DocId: $"HD-{trade.TradeTransactionCode}-BUYER",
            DataToBeSignedHex: docHashHex,
            IpAddress: "10.0.0.1",
            UserAgent: "SmartCA-Test",
            CreatedAt: DateTime.UtcNow,
            ExpiresAtUtc: DateTime.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));

        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(buyerTranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(
                true, 200, "Success", buyerTranCode,
                new List<SmartCaSignatureItemDto>
                {
                    new($"HD-{trade.TradeTransactionCode}-BUYER", validSigBase64, null)
                }));

        var sut = CreateCompleteHandler(_sessionStore);

        var command = new CompleteSmartCaContractSignCommand(
            TranCodeOrTransactionId: buyerTranCode,
            TradeId: tradeId,
            UserId: buyerId,
            SerialNumber: buyerKey.SerialNumber,
            WebhookSignatureValueBase64: validSigBase64,
            WebhookDocId: $"HD-{trade.TradeTransactionCode}-BUYER",
            WebhookStatusCode: 200);

        var firstResult = await sut.Handle(command, CancellationToken.None);
        var duplicateResult = await sut.Handle(command, CancellationToken.None);

        firstResult.IsFullySigned.Should().BeTrue();
        firstResult.ContractStatus.Should().Be(ContractStatus.FULLY_SIGNED.ToString());
        trade.TradeTransactionStatus.Should().Be(TradeTransactionStatus.PendingTransfer);
        trade.TransferContract.DigitalSignatures.Should().HaveCount(2);

        duplicateResult.IsFullySigned.Should().BeTrue();
        trade.TransferContract.DigitalSignatures.Should().HaveCount(2);

        _signingQueueMock.Verify(q => q.EnqueueContractSigningTaskAsync(tradeId, false, It.IsAny<CancellationToken>()), Times.Once);
        _delayQueueMock.Verify(d => d.CancelJobAsync(trade.AuctionId, AuctionDelayJobTypes.SIGNING_DEADLINE, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenPendingSessionExpired_ShouldRejectAndNotPersistSignature()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        var now = DateTime.UtcNow;
        var docHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("PDF"))).ToLowerInvariant();
        var tranCode = $"tran_expired_{Guid.NewGuid():N}";

        var writerStore = new RedisSmartCaSessionStore(
            NullLogger<RedisSmartCaSessionStore>.Instance,
            _redisBroker.CreateMultiplexer(),
            utcNow: () => now);

        await writerStore.SaveAsync(new SmartCaPendingContractSession(
            TradeId: tradeId,
            UserId: buyerId,
            Role: SignatureRole.BUYER,
            CitizenId: "001099000111",
            SerialNumber: buyerKey.SerialNumber,
            CertificateDataBase64: buyerKey.CertDataBase64,
            TransactionId: $"TS_SCA_{Guid.NewGuid():N}",
            TranCode: tranCode,
            DocId: $"HD-{trade.TradeTransactionCode}-BUYER",
            DataToBeSignedHex: docHashHex,
            IpAddress: "10.0.0.1",
            UserAgent: "Test",
            CreatedAt: now,
            ExpiresAtUtc: now.AddMinutes(5)), TimeSpan.FromMinutes(5));

        var expiredClockStore = new RedisSmartCaSessionStore(
            NullLogger<RedisSmartCaSessionStore>.Instance,
            _redisBroker.CreateMultiplexer(),
            utcNow: () => now.AddMinutes(10));

        var sut = CreateCompleteHandler(expiredClockStore);

        Func<Task> act = async () => await sut.Handle(
            new CompleteSmartCaContractSignCommand(tranCode, tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
        _tradeRepoMock.Verify(r => r.AddDigitalSignatureAsync(It.IsAny<DigitalSignature>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenForgedWebhookHasInvalidSpId_ShouldThrowForbiddenAndNotPersistSignature()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var sut = CreateCompleteHandler(_sessionStore, new SmartCaSettings { SpId = "TRUSTSIM_OFFICIAL_SP" });

        Func<Task> act = async () => await sut.Handle(
            new CompleteSmartCaContractSignCommand(
                TranCodeOrTransactionId: "tran_forged_sp",
                WebhookStatusCode: 200,
                WebhookSpId: "ATTACKER_SPOOFED_SP"),
            CancellationToken.None);

        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("*sp_id không khớp*");
        _tradeRepoMock.Verify(r => r.AddDigitalSignatureAsync(It.IsAny<DigitalSignature>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenForgedWebhookHasTamperedSignatureValue_ShouldThrowForbiddenAndNotPersistSignature()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        var docHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("GENUINE_PDF"))).ToLowerInvariant();
        var realSigBase64 = buyerKey.SignSha256Hex(docHashHex);
        var tranCode = $"tran_forged_cb_{Guid.NewGuid():N}";

        await _sessionStore.SaveAsync(new SmartCaPendingContractSession(
            TradeId: tradeId,
            UserId: buyerId,
            Role: SignatureRole.BUYER,
            CitizenId: "001099000111",
            SerialNumber: buyerKey.SerialNumber,
            CertificateDataBase64: buyerKey.CertDataBase64,
            TransactionId: $"TS_SCA_{Guid.NewGuid():N}",
            TranCode: tranCode,
            DocId: $"HD-{trade.TradeTransactionCode}-BUYER",
            DataToBeSignedHex: docHashHex,
            IpAddress: "10.0.0.1",
            UserAgent: "Test",
            CreatedAt: DateTime.UtcNow,
            ExpiresAtUtc: DateTime.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));

        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(tranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(
                true, 200, "Success", tranCode,
                new List<SmartCaSignatureItemDto>
                {
                    new($"HD-{trade.TradeTransactionCode}-BUYER", realSigBase64, null)
                }));

        var sut = CreateCompleteHandler(_sessionStore);

        Func<Task> act = async () => await sut.Handle(
            new CompleteSmartCaContractSignCommand(
                TranCodeOrTransactionId: tranCode,
                WebhookSignatureValueBase64: Convert.ToBase64String(Encoding.UTF8.GetBytes("FORGED_CALLBACK_SIG")),
                WebhookDocId: $"HD-{trade.TradeTransactionCode}-BUYER",
                WebhookStatusCode: 200),
            CancellationToken.None);

        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("*callback không khớp*");
        _tradeRepoMock.Verify(r => r.AddDigitalSignatureAsync(It.IsAny<DigitalSignature>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenSignatureCreatedByDifferentCertificate_ShouldThrowForbiddenAndNotPersistSignature()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var expectedBuyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var attackerKey = CreateTestCert("CN=Kẻ Giả Mạo,UID=CCCD:001099999999");

        var docHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("GENUINE_PDF"))).ToLowerInvariant();
        var attackerSigBase64 = attackerKey.SignSha256Hex(docHashHex);
        var tranCode = $"tran_wrong_cert_{Guid.NewGuid():N}";

        await _sessionStore.SaveAsync(new SmartCaPendingContractSession(
            TradeId: tradeId,
            UserId: buyerId,
            Role: SignatureRole.BUYER,
            CitizenId: "001099000111",
            SerialNumber: expectedBuyerKey.SerialNumber,
            CertificateDataBase64: expectedBuyerKey.CertDataBase64,
            TransactionId: $"TS_SCA_{Guid.NewGuid():N}",
            TranCode: tranCode,
            DocId: $"HD-{trade.TradeTransactionCode}-BUYER",
            DataToBeSignedHex: docHashHex,
            IpAddress: "10.0.0.1",
            UserAgent: "Test",
            CreatedAt: DateTime.UtcNow,
            ExpiresAtUtc: DateTime.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));

        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(tranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(
                true, 200, "Success", tranCode,
                new List<SmartCaSignatureItemDto>
                {
                    new($"HD-{trade.TradeTransactionCode}-BUYER", attackerSigBase64, null)
                }));

        var sut = CreateCompleteHandler(_sessionStore);

        Func<Task> act = async () => await sut.Handle(
            new CompleteSmartCaContractSignCommand(tranCode, tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("*Xác minh chữ ký số VNPT SmartCA thất bại*");
        _tradeRepoMock.Verify(r => r.AddDigitalSignatureAsync(It.IsAny<DigitalSignature>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenSignatureCoversDifferentDocumentHash_ShouldThrowForbiddenAndNotPersistSignature()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        var genuineDocHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("GENUINE_CONTRACT_PDF"))).ToLowerInvariant();
        var wrongDocHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("DIFFERENT_TAMPERED_PDF"))).ToLowerInvariant();

        var sigOverWrongDoc = buyerKey.SignSha256Hex(wrongDocHashHex);
        var tranCode = $"tran_wrong_doc_{Guid.NewGuid():N}";

        await _sessionStore.SaveAsync(new SmartCaPendingContractSession(
            TradeId: tradeId,
            UserId: buyerId,
            Role: SignatureRole.BUYER,
            CitizenId: "001099000111",
            SerialNumber: buyerKey.SerialNumber,
            CertificateDataBase64: buyerKey.CertDataBase64,
            TransactionId: $"TS_SCA_{Guid.NewGuid():N}",
            TranCode: tranCode,
            DocId: $"HD-{trade.TradeTransactionCode}-BUYER",
            DataToBeSignedHex: genuineDocHashHex,
            IpAddress: "10.0.0.1",
            UserAgent: "Test",
            CreatedAt: DateTime.UtcNow,
            ExpiresAtUtc: DateTime.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));

        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(tranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(
                true, 200, "Success", tranCode,
                new List<SmartCaSignatureItemDto>
                {
                    new($"HD-{trade.TradeTransactionCode}-BUYER", sigOverWrongDoc, null)
                }));

        var sut = CreateCompleteHandler(_sessionStore);

        Func<Task> act = async () => await sut.Handle(
            new CompleteSmartCaContractSignCommand(tranCode, tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("*Xác minh chữ ký số VNPT SmartCA thất bại*");
        _tradeRepoMock.Verify(r => r.AddDigitalSignatureAsync(It.IsAny<DigitalSignature>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenPdfBytesToSealDoNotMatchSignedSmartCaHash_ShouldThrowAndRefuseToSeal()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var signedHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("ORIGINAL_SIGNED_PDF"))).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        trade.TransferContract!.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, signedHashHex));
        trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, signedHashHex));

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        await _sessionStore.SaveContractSnapshotAsync(new SmartCaContractPdfSnapshot(
            TradeId: tradeId,
            RawPdfBytes: Encoding.UTF8.GetBytes("TAMPERED_DIFFERENT_PDF"),
            Sha256Hex: signedHashHex,
            CreatedAtUtc: DateTime.UtcNow,
            ExpiresAtUtc: DateTime.UtcNow.AddHours(24)), TimeSpan.FromHours(24));

        var pdfServiceMock = new Mock<IPdfContractService>();
        var pdfSignerMock = new Mock<IPdfSigningService>();
        var cloudStorageMock = new Mock<ICloudStorageService>();
        var notifMock = new Mock<INotificationService>();

        var worker = CreateSealingWorker(pdfServiceMock.Object, pdfSignerMock.Object, cloudStorageMock.Object, notifMock.Object, _sessionStore);

        Func<Task> act = async () => await worker.ProcessContractSigningAsync(tradeId, isAutoEnforced: false, CancellationToken.None);

        await act.Should().ThrowAsync<ContractSealingPermanentException>()
            .WithMessage("*Đối chiếu PDF niêm phong thất bại*");
        pdfSignerMock.Verify(s => s.SignPdfPadesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()), Times.Never);
        cloudStorageMock.Verify(c => c.UploadImageBytesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenUserRejectsOnSmartCaApp_ShouldThrowBadRequestExceptionAndNotPersistSignature()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var sut = CreateCompleteHandler(_sessionStore);

        var rejectedWebhookCommand = new CompleteSmartCaContractSignCommand(
            TranCodeOrTransactionId: "tran_rejected_001",
            TradeId: tradeId,
            UserId: buyerId,
            WebhookStatusCode: 400);

        Func<Task> act = async () => await sut.Handle(rejectedWebhookCommand, CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*không thành công hoặc đã bị người dùng từ chối*");
        _tradeRepoMock.Verify(r => r.AddDigitalSignatureAsync(It.IsAny<DigitalSignature>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void InitiateSmartCaContractSignResultDto_DeepLinkUrl_ShouldFormatWithTranCode()
    {
        var tradeId = Guid.NewGuid();
        var sampleTranCode = "SC_SANDBOX_123456";

        var dto = new InitiateSmartCaContractSignResultDto(
            TradeId: tradeId,
            TradeTransactionCode: "TRD-2026-0001",
            SignatureRole: "BUYER",
            TransactionId: "TS_SCA_001",
            TranCode: sampleTranCode,
            DocId: "HD-TRD-2026-0001-BUYER",
            DataToBeSignedHex: "3cab0a7c77da32d278f4e85053176d847064cc84b0f1528aa96438a3edf92060",
            SerialNumber: "54010101TEST",
            StatusMessage: "sig_wait_for_user_confirm",
            ExpiredInSeconds: 300);

        dto.DeepLinkUrl.Should().Be($"vnptsmartca://sign?tranCode={sampleTranCode}");
    }

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenUserHasNoEkycCccd_ShouldThrowBadRequestException()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        trade.Buyer!.UserProfile!.IdentityNumber = string.Empty;

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var sut = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance);

        Func<Task> act = async () => await sut.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*Tài khoản chưa có số CCCD xác thực eKYC*");
    }

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenNoValidSmartCaCertFoundForCccd_ShouldThrowForbiddenAccessException()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync(trade.Buyer!.UserProfile!.IdentityNumber!, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto>());

        var sut = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance);

        Func<Task> act = async () => await sut.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<ForbiddenAccessException>()
            .WithMessage("*Không tìm thấy chứng thư số VNPT SmartCA hợp lệ*");
    }

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenNameHasVietnameseAccentsAndCertSubjectIsUnaccentedUppercase_ShouldPassNameCrossCheckGuard()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        trade.Buyer!.UserProfile!.FullName = "Nguyễn Văn Đại Gia";

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var certKey = CreateTestCert("C=VN,ST=HÀ NỘI,CN=NGUYEN VAN DAI GIA,UID=CCCD:001099000111");
        _smartCaServiceMock.Setup(s => s.GetUserCertificatesAsync("001099000111", null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<SmartCaCertificateDto> { certKey.ToDto() });

        var expectedTranCode = $"tran_crosscheck_{Guid.NewGuid():N}";
        _smartCaServiceMock.Setup(s => s.InitiateSignHashAsync(It.IsAny<SmartCaSignHashRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((SmartCaSignHashRequestDto req, CancellationToken _) => new SmartCaSignInitiatedResultDto(
                true, 200, "sig_wait_for_user_confirm", req.TransactionId, expectedTranCode, null, 300));

        var pdfService = new Mock<IPdfContractService>();
        pdfService.Setup(p => p.GenerateRawPdfBytesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Encoding.UTF8.GetBytes("test contract PDF"));

        var sut = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance,
            pdfService.Object);

        var result = await sut.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId),
            CancellationToken.None);

        result.Should().NotBeNull();
        result.SignatureRole.Should().Be("BUYER");
        result.TranCode.Should().Be(expectedTranCode);
        result.DeepLinkUrl.Should().Be($"vnptsmartca://sign?tranCode={expectedTranCode}");
    }

    [Fact]
    public async Task InitiateSmartCaContractSign_WhenCallerAlreadySignedContract_ShouldThrowBadRequestException()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        trade.TransferContract!.DigitalSignatures.Add(new DigitalSignature
        {
            Id = Guid.NewGuid(),
            TransferContractId = trade.TransferContract.Id,
            UserId = buyerId,
            SignatureRole = SignatureRole.BUYER,
            AuthMethod = "VNPT_SMARTCA",
            CryptographicSignature = "ALREADY_SIGNED_BASE64",
            SignedAt = DateTime.UtcNow.AddMinutes(-10)
        });

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var sut = new InitiateSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            _sessionStore,
            NullLogger<InitiateSmartCaContractSignCommandHandler>.Instance);

        Func<Task> act = async () => await sut.Handle(
            new InitiateSmartCaContractSignCommand(tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*Bạn đã ký xác nhận hợp đồng này rồi*");
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenSignStatusIsPendingWaitConfirm_ShouldThrowBadRequestException()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        var pendingTranCode = $"tran_wait_{Guid.NewGuid():N}";
        await _sessionStore.SaveAsync(new SmartCaPendingContractSession(
            TradeId: tradeId,
            UserId: buyerId,
            Role: SignatureRole.BUYER,
            CitizenId: "001099000111",
            SerialNumber: buyerKey.SerialNumber,
            CertificateDataBase64: buyerKey.CertDataBase64,
            TransactionId: $"TS_SCA_{Guid.NewGuid():N}",
            TranCode: pendingTranCode,
            DocId: $"HD-{trade.TradeTransactionCode}-BUYER",
            DataToBeSignedHex: "3cab0a7c77da32d278f4e85053176d847064cc84b0f1528aa96438a3edf92060",
            IpAddress: "10.0.0.1",
            UserAgent: "SmartCA-Test",
            CreatedAt: DateTime.UtcNow,
            ExpiresAtUtc: DateTime.UtcNow.AddMinutes(5)), TimeSpan.FromMinutes(5));

        _smartCaServiceMock.Setup(s => s.GetSignTransactionStatusAsync(pendingTranCode, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SmartCaSignStatusResultDto(
                IsCompleted: false,
                StatusCode: 200,
                Message: "sig_wait_for_user_confirm",
                TransactionId: "TS_SCA_001",
                Signatures: new List<SmartCaSignatureItemDto>()));

        var sut = CreateCompleteHandler(_sessionStore);

        Func<Task> act = async () => await sut.Handle(
            new CompleteSmartCaContractSignCommand(pendingTranCode, tradeId, buyerId),
            CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>()
            .WithMessage("*sig_wait_for_user_confirm*");
    }

    [Fact]
    public async Task CompleteSmartCaContractSign_WhenPendingSessionNotFoundAndTradeIdNull_ShouldThrowNotFoundException()
    {
        var nonExistentTranCode = $"tran_nonexistent_{Guid.NewGuid():N}";
        var sut = CreateCompleteHandler(_sessionStore);

        Func<Task> act = async () => await sut.Handle(
            new CompleteSmartCaContractSignCommand(nonExistentTranCode, null),
            CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>()
            .WithMessage($"*Không tìm thấy phiên giao dịch ký số SmartCA ứng với mã '{nonExistentTranCode}'*");
    }

    /* ═══════════════════════════════════════════════════════════════════
       RE-REVIEW ROUND 2: WORKER ACK/RETRY/DLQ, STRICT SMARTCA EVIDENCE,
       AND REAL SERVER-SIDE VERIFY-INTEGRITY
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenTransientStoreOutageOccurs_ShouldNotAckAndSucceedOnRetry()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        trade.TransferContract!.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
        trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var flakyStoreMock = new Mock<ISmartCaSessionStore>();
        var callCount = 0;
        flakyStoreMock.Setup(s => s.GetContractSnapshotAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                if (callCount == 1)
                {
                    throw new InvalidOperationException("Redis SmartCA session store không khả dụng tạm thời.");
                }
                return new SmartCaContractPdfSnapshot(tradeId, rawPdfBytes, rawHashHex, DateTime.UtcNow, DateTime.UtcNow.AddHours(24));
            });

        var pdfServiceMock = new Mock<IPdfContractService>();
        var pdfSignerMock = new Mock<IPdfSigningService>();
        pdfSignerMock.Setup(s => s.SignPdfPadesAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PadesSignResult(rawPdfBytes, rawHashHex, "ABCDEF1234", DateTime.UtcNow, DateTime.UtcNow, "LOCAL"));

        var cloudStorageMock = new Mock<ICloudStorageService>();
        cloudStorageMock.Setup(c => c.UploadImageBytesAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://cdn.trustsim.vn/contracts/sealed.pdf");

        var notifMock = new Mock<INotificationService>();

        var worker = CreateSealingWorker(pdfServiceMock.Object, pdfSignerMock.Object, cloudStorageMock.Object, notifMock.Object, flakyStoreMock.Object);

        var streamDbMock = new Mock<IDatabase>();
        long retryCounter = 0;
        streamDbMock.Setup(d => d.StringIncrementAsync(It.IsAny<RedisKey>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(() => ++retryCounter);
        streamDbMock.Setup(d => d.KeyExpireAsync(It.IsAny<RedisKey>(), It.IsAny<TimeSpan?>(), It.IsAny<ExpireWhen>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        streamDbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        streamDbMock.Setup(d => d.StreamAcknowledgeAsync(
                PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(1);

        var entry = new StreamEntry("1700000000001-0", new NameValueEntry[]
        {
            new("tradeId", tradeId.ToString()),
            new("isAutoEnforced", "false")
        });

        // Lần 1: Store lỗi tạm thời -> KHÔNG ACK, trả RetryPending
        var firstOutcome = await worker.HandleStreamEntryAsync(streamDbMock.Object, entry, CancellationToken.None);
        firstOutcome.Should().Be(SealingJobOutcome.RetryPending);
        streamDbMock.Verify(d => d.StreamAcknowledgeAsync(
            PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, entry.Id, It.IsAny<CommandFlags>()), Times.Never);
        streamDbMock.Verify(d => d.StreamAddAsync(
            PdfSigningBackgroundWorker.DeadLetterStreamKey, It.IsAny<NameValueEntry[]>(), It.IsAny<RedisValue?>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<CommandFlags>()), Times.Never);

        // Lần 2: Store hồi phục -> Niêm phong thành công và XACK đúng 1 lần
        var secondOutcome = await worker.HandleStreamEntryAsync(streamDbMock.Object, entry, CancellationToken.None);
        secondOutcome.Should().Be(SealingJobOutcome.Succeeded);
        streamDbMock.Verify(d => d.StreamAcknowledgeAsync(
            PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, entry.Id, It.IsAny<CommandFlags>()), Times.Once);
        trade.TransferContract.ContractStatus.Should().Be(ContractStatus.FULLY_SIGNED);
    }

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenTransientFailureExhaustsMaxRetries_ShouldMoveToManualRecoveryAndAck()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        trade.TransferContract!.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
        trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var failingStoreMock = new Mock<ISmartCaSessionStore>();
        failingStoreMock.Setup(s => s.GetContractSnapshotAsync(tradeId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Redis read timeout"));

        var worker = CreateSealingWorker(
            new Mock<IPdfContractService>().Object,
            new Mock<IPdfSigningService>().Object,
            new Mock<ICloudStorageService>().Object,
            new Mock<INotificationService>().Object,
            failingStoreMock.Object);

        var streamDbMock = new Mock<IDatabase>();
        long retryCounter = 0;
        var dlqPayloads = new List<NameValueEntry[]>();
        var manualRecoveryRecords = new Dictionary<string, string>();

        streamDbMock.Setup(d => d.StringIncrementAsync(It.IsAny<RedisKey>(), It.IsAny<long>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(() => ++retryCounter);
        streamDbMock.Setup(d => d.KeyExpireAsync(It.IsAny<RedisKey>(), It.IsAny<TimeSpan?>(), It.IsAny<ExpireWhen>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        streamDbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        streamDbMock.Setup(d => d.StreamAddAsync(
                PdfSigningBackgroundWorker.DeadLetterStreamKey, It.IsAny<NameValueEntry[]>(), It.IsAny<RedisValue?>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, NameValueEntry[], RedisValue?, int?, bool, CommandFlags>((_, entries, _, _, _, _) => dlqPayloads.Add(entries))
            .ReturnsAsync("1700000000099-0");
        streamDbMock.Setup(d => d.HashSetAsync(
                PdfSigningBackgroundWorker.ManualRecoveryHashKey, It.IsAny<RedisValue>(), It.IsAny<RedisValue>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, RedisValue, When, CommandFlags>((_, field, val, _, _) => manualRecoveryRecords[field.ToString()] = val.ToString())
            .ReturnsAsync(true);
        streamDbMock.Setup(d => d.StreamAcknowledgeAsync(
                PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(1);

        var entry = new StreamEntry("1700000000002-0", new NameValueEntry[]
        {
            new("tradeId", tradeId.ToString()),
            new("isAutoEnforced", "false")
        });

        (await worker.HandleStreamEntryAsync(streamDbMock.Object, entry, CancellationToken.None)).Should().Be(SealingJobOutcome.RetryPending);
        (await worker.HandleStreamEntryAsync(streamDbMock.Object, entry, CancellationToken.None)).Should().Be(SealingJobOutcome.RetryPending);
        streamDbMock.Verify(d => d.StreamAcknowledgeAsync(
            PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, entry.Id, It.IsAny<CommandFlags>()), Times.Never);

        // Lần thứ 3 chạm MaxTransientRetries -> chuyển sang DLQ/manual recovery rồi mới ACK
        var finalOutcome = await worker.HandleStreamEntryAsync(streamDbMock.Object, entry, CancellationToken.None);
        finalOutcome.Should().Be(SealingJobOutcome.MovedToManualRecovery);
        dlqPayloads.Should().HaveCount(1);
        dlqPayloads[0].First(x => x.Name == "failureType").Value.ToString().Should().Be("RETRY_EXHAUSTED");
        dlqPayloads[0].First(x => x.Name == "status").Value.ToString().Should().Be("MANUAL_RECOVERY_REQUIRED");
        manualRecoveryRecords.Should().ContainKey(tradeId.ToString());
        manualRecoveryRecords[tradeId.ToString()].Should().Contain("MANUAL_RECOVERY_REQUIRED");
        streamDbMock.Verify(d => d.StreamAcknowledgeAsync(
            PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, entry.Id, It.IsAny<CommandFlags>()), Times.Once);
    }

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenPermanentSmartCaEvidenceErrorOccurs_ShouldRouteDirectlyToManualRecovery()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("PDF"))).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        // Chỉ có chữ ký Bên Mua, thiếu Bên Bán -> lỗi không thể tự phục hồi
        trade.TransferContract!.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var pdfSignerMock = new Mock<IPdfSigningService>();
        var worker = CreateSealingWorker(
            new Mock<IPdfContractService>().Object,
            pdfSignerMock.Object,
            new Mock<ICloudStorageService>().Object,
            new Mock<INotificationService>().Object,
            _sessionStore);

        var streamDbMock = new Mock<IDatabase>();
        var dlqPayloads = new List<NameValueEntry[]>();
        var manualRecoveryRecords = new Dictionary<string, string>();
        streamDbMock.Setup(d => d.StreamAddAsync(
                PdfSigningBackgroundWorker.DeadLetterStreamKey, It.IsAny<NameValueEntry[]>(), It.IsAny<RedisValue?>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, NameValueEntry[], RedisValue?, int?, bool, CommandFlags>((_, entries, _, _, _, _) => dlqPayloads.Add(entries))
            .ReturnsAsync("1700000000100-0");
        streamDbMock.Setup(d => d.HashSetAsync(
                PdfSigningBackgroundWorker.ManualRecoveryHashKey, It.IsAny<RedisValue>(), It.IsAny<RedisValue>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, RedisValue, RedisValue, When, CommandFlags>((_, field, val, _, _) => manualRecoveryRecords[field.ToString()] = val.ToString())
            .ReturnsAsync(true);
        streamDbMock.Setup(d => d.StreamAcknowledgeAsync(
                PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(1);

        var entry = new StreamEntry("1700000000003-0", new NameValueEntry[]
        {
            new("tradeId", tradeId.ToString()),
            new("isAutoEnforced", "false")
        });

        var outcome = await worker.HandleStreamEntryAsync(streamDbMock.Object, entry, CancellationToken.None);

        outcome.Should().Be(SealingJobOutcome.MovedToManualRecovery);
        dlqPayloads.Should().HaveCount(1);
        dlqPayloads[0].First(x => x.Name == "failureType").Value.ToString().Should().Be("PERMANENT_FAILURE");
        dlqPayloads[0].First(x => x.Name == "status").Value.ToString().Should().Be("MANUAL_RECOVERY_REQUIRED");
        manualRecoveryRecords.Should().ContainKey(tradeId.ToString());
        pdfSignerMock.Verify(s => s.SignPdfPadesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("missing_seller")]
    [InlineData("missing_hash")]
    [InlineData("missing_cert")]
    [InlineData("missing_serial")]
    [InlineData("missing_signature")]
    [InlineData("mismatched_hashes")]
    public async Task PdfSigningBackgroundWorker_WhenSmartCaEvidenceIsIncompleteOrMalformed_ShouldThrowPermanentExceptionAndRefuseToSeal(string scenario)
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();
        var otherHashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("OTHER_PDF"))).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        trade.TransferContract!.DigitalSignatures.Add(
            BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));

        if (scenario != "missing_seller")
        {
            var sellerSig = BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex);
            switch (scenario)
            {
                case "missing_hash":
                    sellerSig.AuditMetadataJson = JsonSerializer.Serialize(new
                    {
                        CertificateDataBase64 = sellerKey.CertDataBase64,
                        SerialNumber = sellerKey.SerialNumber
                    });
                    break;
                case "missing_cert":
                    sellerSig.AuditMetadataJson = JsonSerializer.Serialize(new
                    {
                        SignedDocumentHash = rawHashHex,
                        SerialNumber = sellerKey.SerialNumber
                    });
                    break;
                case "missing_serial":
                    sellerSig.AuditMetadataJson = JsonSerializer.Serialize(new
                    {
                        SignedDocumentHash = rawHashHex,
                        CertificateDataBase64 = sellerKey.CertDataBase64
                    });
                    break;
                case "missing_signature":
                    sellerSig.CryptographicSignature = string.Empty;
                    break;
                case "mismatched_hashes":
                    sellerSig = BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, otherHashHex);
                    break;
            }
            trade.TransferContract.DigitalSignatures.Add(sellerSig);
        }

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        await _sessionStore.SaveContractSnapshotAsync(
            new SmartCaContractPdfSnapshot(tradeId, rawPdfBytes, rawHashHex, DateTime.UtcNow, DateTime.UtcNow.AddHours(24)),
            TimeSpan.FromHours(24));

        var pdfSignerMock = new Mock<IPdfSigningService>();
        var worker = CreateSealingWorker(
            new Mock<IPdfContractService>().Object,
            pdfSignerMock.Object,
            new Mock<ICloudStorageService>().Object,
            new Mock<INotificationService>().Object,
            _sessionStore);

        Func<Task> act = async () => await worker.ProcessContractSigningAsync(tradeId, isAutoEnforced: false, CancellationToken.None);

        await act.Should().ThrowAsync<ContractSealingPermanentException>();
        pdfSignerMock.Verify(s => s.SignPdfPadesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenSignatureVerifierServiceIsMissing_ShouldThrowPermanentExceptionAndRefuseToSeal()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        trade.TransferContract!.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
        trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var pdfSignerMock = new Mock<IPdfSigningService>();
        var worker = CreateSealingWorker(
            new Mock<IPdfContractService>().Object,
            pdfSignerMock.Object,
            new Mock<ICloudStorageService>().Object,
            new Mock<INotificationService>().Object,
            _sessionStore,
            includeSignatureVerifier: false);

        Func<Task> act = async () => await worker.ProcessContractSigningAsync(tradeId, isAutoEnforced: false, CancellationToken.None);

        await act.Should().ThrowAsync<ContractSealingPermanentException>()
            .WithMessage("*ISmartCaSignatureVerifier*");
        pdfSignerMock.Verify(s => s.SignPdfPadesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenRealPadesAndBothSmartCaSignaturesAreValid_ShouldReturnIsValidTrue()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        var tempDir = Path.Combine(Path.GetTempPath(), $"trustsim-verify-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pfxPath = Path.Combine(tempDir, "platform.pfx");
            var pdfSigningService = new PdfSigningService(
                NullLogger<PdfSigningService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DigitalSignature:CertPath"] = pfxPath,
                    ["DigitalSignature:CertPassword"] = "UnitTest2026@Pass",
                    ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/unreachable-tsa"
                }).Build());

            var padesResult = await pdfSigningService.SignPdfPadesAsync(
                rawPdfBytes,
                $"TrustSim Platform Seal - SmartCA Raw SHA-256: {rawHashHex}",
                "Vietnam",
                Array.Empty<SignatureStampBoxDto>());

            var sealedPdfPath = Path.Combine(tempDir, "sealed.pdf");
            await File.WriteAllBytesAsync(sealedPdfPath, padesResult.SignedPdfBytes);

            trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.DocumentUrl = sealedPdfPath;
            trade.TransferContract.DocumentHash = padesResult.Sha256Hash;
            trade.TransferContract.PadesSignatureSerial = padesResult.CertificateSerial;
            trade.TransferContract.PadesSignatureHash = padesResult.Sha256Hash;
            trade.TransferContract.SealedAt = padesResult.SignedAt;
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

            _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(trade);

            var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
            var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(padesResult.Sha256Hash));

            var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
            var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
            payload.Data!.IsValid.Should().BeTrue();
            payload.Data.HashMatched.Should().BeTrue();
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenSealedPdfIsTamperedAfterSigning_ShouldReturnIsValidFalseEvenIfHashMatches()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        var tempDir = Path.Combine(Path.GetTempPath(), $"trustsim-verify-tamper-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pfxPath = Path.Combine(tempDir, "platform.pfx");
            var pdfSigningService = new PdfSigningService(
                NullLogger<PdfSigningService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DigitalSignature:CertPath"] = pfxPath,
                    ["DigitalSignature:CertPassword"] = "UnitTest2026@Pass",
                    ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/unreachable-tsa"
                }).Build());

            var padesResult = await pdfSigningService.SignPdfPadesAsync(
                rawPdfBytes,
                $"Dấu niêm phong PAdES của nền tảng TrustSim xác nhận hợp đồng đã được Bên Mua và Bên Bán ký số VNPT SmartCA (SHA-256 tài liệu gốc: {rawHashHex})",
                "Vietnam",
                Array.Empty<SignatureStampBoxDto>());

            // Giả mạo tệp PDF sau khi đã ký (chèn thêm byte rác sau chữ ký) và cập nhật hash khớp để chứng minh hash-only không thể lừa được server
            var tamperedBytes = padesResult.SignedPdfBytes.Concat(Encoding.UTF8.GetBytes("\n%TAMPERED_AFTER_SEAL\n")).ToArray();
            var tamperedHash = Convert.ToHexString(SHA256.HashData(tamperedBytes)).ToLowerInvariant();
            var tamperedPath = Path.Combine(tempDir, "tampered.pdf");
            await File.WriteAllBytesAsync(tamperedPath, tamperedBytes);

            trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.DocumentUrl = tamperedPath;
            trade.TransferContract.DocumentHash = tamperedHash;
            trade.TransferContract.PadesSignatureSerial = padesResult.CertificateSerial;
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

            _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(trade);

            var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
            var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(tamperedHash));

            var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
            var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
            payload.Data!.IsValid.Should().BeFalse();
            payload.Data.Message.Should().Contain("PAdES");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenSealedPdfCannotBeFetched_ShouldReturnIsValidFalseEvenIfClientHashMatches()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var storedHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("STORED_HASH"))).ToLowerInvariant();

        trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
        trade.TransferContract.DocumentUrl = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.pdf");
        trade.TransferContract.DocumentHash = storedHash;
        trade.TransferContract.PadesSignatureSerial = "ABCDEF1234";

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        var pdfSigningService = new PdfSigningService(
            NullLogger<PdfSigningService>.Instance,
            new ConfigurationBuilder().Build());

        var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
        var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(storedHash));

        var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
        var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
        payload.Data!.IsValid.Should().BeFalse();
        payload.Data.HashMatched.Should().BeTrue();
        payload.Data.Message.Should().Contain("không thể xác minh chữ ký số PAdES");
    }

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenSmartCaPartyEvidenceIsMissing_ShouldReturnIsValidFalse()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");

        var tempDir = Path.Combine(Path.GetTempPath(), $"trustsim-verify-noseller-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pfxPath = Path.Combine(tempDir, "platform.pfx");
            var pdfSigningService = new PdfSigningService(
                NullLogger<PdfSigningService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DigitalSignature:CertPath"] = pfxPath,
                    ["DigitalSignature:CertPassword"] = "UnitTest2026@Pass",
                    ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/unreachable-tsa"
                }).Build());

            var padesResult = await pdfSigningService.SignPdfPadesAsync(
                rawPdfBytes,
                "TrustSim Platform Seal",
                "Vietnam",
                Array.Empty<SignatureStampBoxDto>());

            var sealedPdfPath = Path.Combine(tempDir, "sealed.pdf");
            await File.WriteAllBytesAsync(sealedPdfPath, padesResult.SignedPdfBytes);

            trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.DocumentUrl = sealedPdfPath;
            trade.TransferContract.DocumentHash = padesResult.Sha256Hash;
            trade.TransferContract.PadesSignatureSerial = padesResult.CertificateSerial;
            // Thiếu chữ ký SmartCA của Bên Bán
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));

            _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(trade);

            var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
            var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(padesResult.Sha256Hash));

            var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
            var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
            payload.Data!.IsValid.Should().BeFalse();
            payload.Data.Message.Should().Contain("VNPT SmartCA");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /* ═══════════════════════════════════════════════════════════════════
       RE-REVIEW ROUND 3: IDEMPOTENT SEALING + NOTIFICATION OUTBOX &
       SMARTCA-TO-PADES RAW PDF HASH BINDING
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenNotificationFailsAfterSaveChanges_ShouldNotResealOrReuploadAndShouldRetryOnlyFailedNotificationViaOutbox()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        trade.TransferContract!.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
        trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        await _sessionStore.SaveContractSnapshotAsync(
            new SmartCaContractPdfSnapshot(tradeId, rawPdfBytes, rawHashHex, DateTime.UtcNow, DateTime.UtcNow.AddHours(24)),
            TimeSpan.FromHours(24));

        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GetStampBoxesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SignatureStampBoxDto>());

        var pdfSignerMock = new Mock<IPdfSigningService>();
        pdfSignerMock.Setup(s => s.SignPdfPadesAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PadesSignResult(rawPdfBytes, rawHashHex, "SEALSERIAL001", DateTime.UtcNow, DateTime.UtcNow, "LOCAL"));

        var cloudStorageMock = new Mock<ICloudStorageService>();
        cloudStorageMock.Setup(c => c.UploadImageBytesAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://cdn.trustsim.vn/contracts/sealed-idempotent.pdf");

        // Buyer notification thành công ngay lần đầu; Seller notification lỗi ở lần đầu (sau SaveChangesAsync) và thành công ở lần retry outbox
        var sellerShouldFail = true;
        var buyerNotifCount = 0;
        var sellerNotifAttempts = 0;
        var sellerNotifSucceeded = 0;

        var notifMock = new Mock<INotificationService>();
        notifMock.Setup(n => n.TrySendIdempotentNotificationAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), It.IsAny<NotificationType>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<Guid?>(), It.IsAny<object?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string _, Guid userId, NotificationType _, string _, string _, string? _, string? _, Guid? _, object? _, bool _, CancellationToken _) =>
            {
                if (userId == buyerId)
                {
                    buyerNotifCount++;
                    return Task.FromResult(true);
                }

                sellerNotifAttempts++;
                if (sellerShouldFail)
                {
                    throw new HttpRequestException("SMTP/Push gateway temporarily unavailable");
                }

                sellerNotifSucceeded++;
                return Task.FromResult(true);
            });

        var worker = CreateSealingWorker(pdfServiceMock.Object, pdfSignerMock.Object, cloudStorageMock.Object, notifMock.Object, _sessionStore);

        var redisKeys = new ConcurrentDictionary<string, string>();
        var outboxEntries = new List<NameValueEntry[]>();
        var streamDbMock = new Mock<IDatabase>();

        streamDbMock.Setup(d => d.KeyExistsAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, CommandFlags _) => redisKeys.ContainsKey(key.ToString()));
        streamDbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, RedisValue val, TimeSpan? _, bool _, When _, CommandFlags _) =>
            {
                redisKeys[key.ToString()] = val.ToString();
                return true;
            });
        streamDbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, RedisValue val, TimeSpan? _, When _, CommandFlags _) =>
            {
                redisKeys[key.ToString()] = val.ToString();
                return true;
            });
        streamDbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync((RedisKey key, CommandFlags flags) => redisKeys.TryRemove(key.ToString(), out _));
        streamDbMock.Setup(d => d.StreamAddAsync(
                PdfSigningBackgroundWorker.NotificationOutboxStreamKey, It.IsAny<NameValueEntry[]>(), It.IsAny<RedisValue?>(), It.IsAny<int?>(), It.IsAny<bool>(), It.IsAny<CommandFlags>()))
            .Callback<RedisKey, NameValueEntry[], RedisValue?, int?, bool, CommandFlags>((_, entries, _, _, _, _) => outboxEntries.Add(entries))
            .ReturnsAsync("1700000000500-0");
        streamDbMock.Setup(d => d.StreamAcknowledgeAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(1);

        var sealingEntry = new StreamEntry("1700000000010-0", new NameValueEntry[]
        {
            new("tradeId", tradeId.ToString()),
            new("isAutoEnforced", "false")
        });

        // 1. Lần chạy đầu: ký, upload, SaveChangesAsync thành công; Buyer nhận thông báo; Seller lỗi -> đưa Seller vào outbox, job sealing vẫn Succeeded (không vào manual recovery)
        var firstOutcome = await worker.HandleStreamEntryAsync(streamDbMock.Object, sealingEntry, CancellationToken.None);
        firstOutcome.Should().Be(SealingJobOutcome.Succeeded);
        trade.TransferContract.ContractStatus.Should().Be(ContractStatus.FULLY_SIGNED);
        outboxEntries.Should().HaveCount(1);
        outboxEntries[0].First(x => x.Name == "role").Value.ToString().Should().Be("SELLER");

        // 2. Giả lập worker replay lại đúng entry niêm phong (ví dụ crash trước khi XACK):
        //    KHÔNG được ký lại, KHÔNG upload lại, KHÔNG SaveChangesAsync lại, và KHÔNG gửi trùng thông báo cho Buyer!
        var replayOutcome = await worker.HandleStreamEntryAsync(streamDbMock.Object, sealingEntry, CancellationToken.None);
        replayOutcome.Should().Be(SealingJobOutcome.Succeeded);

        pdfSignerMock.Verify(s => s.SignPdfPadesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()), Times.Once);
        cloudStorageMock.Verify(c => c.UploadImageBytesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _uowMock.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        buyerNotifCount.Should().Be(1);

        // 3. Hệ thống thông báo hồi phục -> outbox retry chỉ gửi cho Seller đúng 1 lần thành công và ACK outbox
        sellerShouldFail = false;
        var outboxStreamEntry = new StreamEntry("1700000000500-0", outboxEntries[0]);
        var outboxOutcome = await worker.HandleNotificationOutboxEntryAsync(streamDbMock.Object, outboxStreamEntry, CancellationToken.None);
        outboxOutcome.Should().Be(SealingJobOutcome.Succeeded);
        sellerNotifSucceeded.Should().Be(1);
        buyerNotifCount.Should().Be(1);

        // 4. Replay outbox entry đã gửi thành công -> không gửi trùng Seller
        var outboxReplayOutcome = await worker.HandleNotificationOutboxEntryAsync(streamDbMock.Object, outboxStreamEntry, CancellationToken.None);
        outboxReplayOutcome.Should().Be(SealingJobOutcome.Succeeded);
        sellerNotifSucceeded.Should().Be(1);
    }

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenSmartCaSignaturesAreForPdfAAndPadesSealIsForPdfB_ShouldReturnIsValidFalse()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        // PDF A: tài liệu mà Buyer và Seller đã ký số VNPT SmartCA hợp lệ
        var pdfABytes = CreateValidSamplePdfBytes($"{trade.TradeTransactionCode}-DOC-A");
        var hashA = Convert.ToHexString(SHA256.HashData(pdfABytes)).ToLowerInvariant();

        // PDF B: một tài liệu khác được nền tảng niêm phong PAdES hợp lệ riêng rẽ
        var pdfBBytes = CreateValidSamplePdfBytes($"{trade.TradeTransactionCode}-DOC-B-DIFFERENT");
        var hashB = Convert.ToHexString(SHA256.HashData(pdfBBytes)).ToLowerInvariant();
        hashA.Should().NotBe(hashB);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        var tempDir = Path.Combine(Path.GetTempPath(), $"trustsim-verify-mismatch-ab-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pfxPath = Path.Combine(tempDir, "platform.pfx");
            var pdfSigningService = new PdfSigningService(
                NullLogger<PdfSigningService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DigitalSignature:CertPath"] = pfxPath,
                    ["DigitalSignature:CertPassword"] = "UnitTest2026@Pass",
                    ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/unreachable-tsa"
                }).Build());

            // PAdES hợp lệ niêm phong cho PDF B (ràng buộc hashB)
            var padesResultForPdfB = await pdfSigningService.SignPdfPadesAsync(
                pdfBBytes,
                $"Dấu niêm phong PAdES của nền tảng TrustSim xác nhận hợp đồng đã được Bên Mua và Bên Bán ký số VNPT SmartCA (SHA-256 tài liệu gốc: {hashB})",
                "Vietnam",
                Array.Empty<SignatureStampBoxDto>());

            var sealedPdfBPath = Path.Combine(tempDir, "sealed-pdf-b.pdf");
            await File.WriteAllBytesAsync(sealedPdfBPath, padesResultForPdfB.SignedPdfBytes);

            trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.DocumentUrl = sealedPdfBPath;
            trade.TransferContract.DocumentHash = padesResultForPdfB.Sha256Hash;
            trade.TransferContract.PadesSignatureSerial = padesResultForPdfB.CertificateSerial;
            trade.TransferContract.PadesSignatureHash = padesResultForPdfB.Sha256Hash;
            trade.TransferContract.SealedAt = padesResultForPdfB.SignedAt;

            // Bằng chứng SmartCA hợp lệ của cả Buyer và Seller nhưng là cho PDF A (hashA)
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, hashA));
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, hashA));

            _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(trade);

            var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
            var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(padesResultForPdfB.Sha256Hash));

            var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
            var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
            payload.Data!.IsValid.Should().BeFalse();
            payload.Data.HashMatched.Should().BeTrue();
            payload.Data.Message.Should().Contain("không khớp mã băm đã ký VNPT SmartCA");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenPadesSealDoesNotBindRawSmartCaHash_ShouldReturnIsValidFalse()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        var tempDir = Path.Combine(Path.GetTempPath(), $"trustsim-verify-unbound-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pfxPath = Path.Combine(tempDir, "platform.pfx");
            var pdfSigningService = new PdfSigningService(
                NullLogger<PdfSigningService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DigitalSignature:CertPath"] = pfxPath,
                    ["DigitalSignature:CertPassword"] = "UnitTest2026@Pass",
                    ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/unreachable-tsa"
                }).Build());

            // PAdES hợp lệ nhưng Reason không chứa mã băm ràng buộc tới tài liệu gốc SmartCA
            var padesResult = await pdfSigningService.SignPdfPadesAsync(
                rawPdfBytes,
                "Dấu niêm phong PAdES chung không gắn mã băm tài liệu gốc",
                "Vietnam",
                Array.Empty<SignatureStampBoxDto>());

            var sealedPdfPath = Path.Combine(tempDir, "sealed-unbound.pdf");
            await File.WriteAllBytesAsync(sealedPdfPath, padesResult.SignedPdfBytes);

            trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.DocumentUrl = sealedPdfPath;
            trade.TransferContract.DocumentHash = padesResult.Sha256Hash;
            trade.TransferContract.PadesSignatureSerial = padesResult.CertificateSerial;
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

            _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(trade);

            var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
            var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(padesResult.Sha256Hash));

            var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
            var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
            payload.Data!.IsValid.Should().BeFalse();
            payload.Data.Message.Should().Contain("không chứa mã băm ràng buộc");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    /* ═══════════════════════════════════════════════════════════════════
       RE-REVIEW ROUND 4: PRE-SEAL BYTE IDENTITY VERIFICATION (NO SNAPSHOT)
       & DURABLE DB NOTIFICATION DEDUPLICATION ON REDIS MARKER FAILURE
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenSmartCaSignedPdfAAndPlatformSealedPdfBWithReasonDeclaringHashA_ShouldReturnIsValidFalse()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        // PDF A: bản gốc mà Buyer và Seller đã ký số VNPT SmartCA hợp lệ
        var pdfABytes = CreateValidSamplePdfBytes($"{trade.TradeTransactionCode}-ORIGINAL-DOC-A");
        var hashA = Convert.ToHexString(SHA256.HashData(pdfABytes)).ToLowerInvariant();

        // PDF B: một bản PDF khác hẳn nhưng nền tảng ký PAdES lên PDF B VÀ khai gian /Reason bằng hash của PDF A
        var pdfBBytes = CreateValidSamplePdfBytes($"{trade.TradeTransactionCode}-SUBSTITUTED-DOC-B");
        var hashB = Convert.ToHexString(SHA256.HashData(pdfBBytes)).ToLowerInvariant();
        hashA.Should().NotBe(hashB);

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        var tempDir = Path.Combine(Path.GetTempPath(), $"trustsim-verify-spoofed-reason-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pfxPath = Path.Combine(tempDir, "platform.pfx");
            var pdfSigningService = new PdfSigningService(
                NullLogger<PdfSigningService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DigitalSignature:CertPath"] = pfxPath,
                    ["DigitalSignature:CertPassword"] = "UnitTest2026@Pass",
                    ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/unreachable-tsa"
                }).Build());

            // Nền tảng niêm phong PDF B nhưng /Reason lại ghi hashA!
            var spoofedPadesResult = await pdfSigningService.SignPdfPadesAsync(
                pdfBBytes,
                $"Dấu niêm phong PAdES của nền tảng TrustSim xác nhận hợp đồng đã được Bên Mua và Bên Bán ký số VNPT SmartCA (SHA-256 tài liệu gốc: {hashA})",
                "Vietnam",
                Array.Empty<SignatureStampBoxDto>());

            var sealedPdfBPath = Path.Combine(tempDir, "sealed-pdf-b-spoofed-reason.pdf");
            await File.WriteAllBytesAsync(sealedPdfBPath, spoofedPadesResult.SignedPdfBytes);

            trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.DocumentUrl = sealedPdfBPath;
            trade.TransferContract.DocumentHash = spoofedPadesResult.Sha256Hash;
            trade.TransferContract.PadesSignatureSerial = spoofedPadesResult.CertificateSerial;
            trade.TransferContract.PadesSignatureHash = spoofedPadesResult.Sha256Hash;
            trade.TransferContract.SealedAt = spoofedPadesResult.SignedAt;

            // Bằng chứng SmartCA hợp lệ của Buyer & Seller cho PDF A (hashA), KHÔNG có Redis snapshot (đã hết hạn)
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, hashA));
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, hashA));

            _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(trade);

            var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
            var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(spoofedPadesResult.Sha256Hash));

            var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
            var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
            payload.Data!.IsValid.Should().BeFalse();
            payload.Data.HashMatched.Should().BeTrue();
            payload.Data.Message.Should().Contain("phiên bản PDF ngay trước lần niêm phong PAdES cuối cùng không khớp");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenNotificationSucceedsButRedisMarkerWriteFailsAndWorkerRestarts_ShouldSkipDuplicateViaDurableDbCheck()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        var rawPdfBytes = CreateValidSamplePdfBytes(trade.TradeTransactionCode);
        var rawHashHex = Convert.ToHexString(SHA256.HashData(rawPdfBytes)).ToLowerInvariant();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        trade.TransferContract!.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, rawHashHex));
        trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, rawHashHex));

        _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(trade);

        // Mô phỏng khóa idempotency nguyên tử ở CSDL bền vững (TrySendIdempotentNotificationAsync chỉ phát 1 lần cho mỗi idempotencyKey)
        var committedIdempotencyKeys = new ConcurrentDictionary<string, bool>(StringComparer.Ordinal);
        var buyerEmittedCount = 0;
        var sellerEmittedCount = 0;

        await _sessionStore.SaveContractSnapshotAsync(
            new SmartCaContractPdfSnapshot(tradeId, rawPdfBytes, rawHashHex, DateTime.UtcNow, DateTime.UtcNow.AddHours(24)),
            TimeSpan.FromHours(24));

        var pdfServiceMock = new Mock<IPdfContractService>();
        pdfServiceMock.Setup(p => p.GetStampBoxesAsync(tradeId, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<SignatureStampBoxDto>());

        var pdfSignerMock = new Mock<IPdfSigningService>();
        pdfSignerMock.Setup(s => s.SignPdfPadesAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PadesSignResult(rawPdfBytes, rawHashHex, "SEALSERIAL002", DateTime.UtcNow, DateTime.UtcNow, "LOCAL"));

        var cloudStorageMock = new Mock<ICloudStorageService>();
        cloudStorageMock.Setup(c => c.UploadImageBytesAsync(
                It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("https://cdn.trustsim.vn/contracts/sealed-durable-dedup.pdf");

        var notifMock = new Mock<INotificationService>();
        notifMock.Setup(n => n.TrySendIdempotentNotificationAsync(
                It.IsAny<string>(), It.IsAny<Guid>(), NotificationType.CONTRACT_FULLY_SIGNED, It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), "TradeTransaction", tradeId, It.IsAny<object?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns((string key, Guid uid, NotificationType _, string _, string _, string? _, string? _, Guid? _, object? _, bool _, CancellationToken _) =>
            {
                if (!committedIdempotencyKeys.TryAdd(key, true))
                {
                    return Task.FromResult(false);
                }

                if (uid == buyerId) Interlocked.Increment(ref buyerEmittedCount);
                if (uid == sellerId) Interlocked.Increment(ref sellerEmittedCount);
                return Task.FromResult(true);
            });

        var worker = CreateSealingWorker(pdfServiceMock.Object, pdfSignerMock.Object, cloudStorageMock.Object, notifMock.Object, _sessionStore);

        // Lần 1: TrySendIdempotentNotificationAsync thành công (đã lưu DB), nhưng ghi Redis marker thất bại và worker dừng trước khi ACK
        var failingMarkerDbMock = new Mock<IDatabase>();
        failingMarkerDbMock.Setup(d => d.KeyExistsAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(false);
        failingMarkerDbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new TimeoutException("Redis marker write failed"));
        failingMarkerDbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new TimeoutException("Redis marker write failed"));
        failingMarkerDbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        failingMarkerDbMock.Setup(d => d.StreamAcknowledgeAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>()))
            .ThrowsAsync(new TimeoutException("Worker crashed before ACK"));

        var sealingEntry = new StreamEntry("1700000000020-0", new NameValueEntry[]
        {
            new("tradeId", tradeId.ToString()),
            new("isAutoEnforced", "false")
        });

        // Lần 1 dừng trước khi ACK vì Redis lỗi sau khi gửi thông báo -> trả RetryPending (chưa ACK)
        var firstOutcome = await worker.HandleStreamEntryAsync(failingMarkerDbMock.Object, sealingEntry, CancellationToken.None);
        firstOutcome.Should().Be(SealingJobOutcome.RetryPending);
        buyerEmittedCount.Should().Be(1);
        sellerEmittedCount.Should().Be(1);

        // Lần 2: Worker khởi động lại với Redis trống (không có marker), nhưng khóa idempotency bền vững ở DB từ chối tạo/phát lần thứ 2
        var restartedDbMock = new Mock<IDatabase>();
        restartedDbMock.Setup(d => d.KeyExistsAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(false);
        restartedDbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        restartedDbMock.Setup(d => d.StringSetAsync(
                It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        restartedDbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
            .ReturnsAsync(true);
        restartedDbMock.Setup(d => d.StreamAcknowledgeAsync(
                PdfSigningBackgroundWorker.StreamKey, PdfSigningBackgroundWorker.GroupName, sealingEntry.Id, It.IsAny<CommandFlags>()))
            .ReturnsAsync(1);

        var replayOutcome = await worker.HandleStreamEntryAsync(restartedDbMock.Object, sealingEntry, CancellationToken.None);
        replayOutcome.Should().Be(SealingJobOutcome.Succeeded);

        pdfSignerMock.Verify(s => s.SignPdfPadesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<SignatureStampBoxDto>>(), It.IsAny<CancellationToken>()), Times.Once);
        cloudStorageMock.Verify(c => c.UploadImageBytesAsync(
            It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _uowMock.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
        buyerEmittedCount.Should().Be(1);
        sellerEmittedCount.Should().Be(1);
    }

    /* ═══════════════════════════════════════════════════════════════════
       RE-REVIEW ROUND 5: IMMEDIATE PRE-SEAL REVISION CHECK (A -> INC B -> SEAL),
       ATOMIC CONCURRENT DB NOTIFICATION DEDUP & BEST-EFFORT EMAIL GUARANTEE
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public async Task ContractsController_VerifyIntegrity_WhenPdfAIsIncrementallyUpdatedToPdfBAndSealedWithReasonDeclaringHashA_ShouldReturnIsValidFalse()
    {
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        // 1. Tạo PDF A (phiên bản Buyer và Seller đã ký số VNPT SmartCA)
        var pdfABytes = CreateValidSamplePdfBytes($"{trade.TradeTransactionCode}-REV-A");
        var hashA = Convert.ToHexString(SHA256.HashData(pdfABytes)).ToLowerInvariant();

        // 2. Cập nhật incremental từ A -> B (giữ nguyên toàn bộ byte của A và %%EOF cũ bên trong B!)
        byte[] pdfBBytes;
        using (var srcStream = new MemoryStream(pdfABytes, writable: false))
        using (var outStream = new MemoryStream())
        {
            using (var reader = new PdfReader(srcStream))
            using (var writer = new PdfWriter(outStream))
            using (var pdfDoc = new PdfDocument(reader, writer, new StampingProperties().UseAppendMode()))
            {
                pdfDoc.GetDocumentInfo().SetMoreInfo("TamperedIncrementalClause", "Price changed from 10M to 99M");
            }
            pdfBBytes = outStream.ToArray();
        }

        var hashB = Convert.ToHexString(SHA256.HashData(pdfBBytes)).ToLowerInvariant();
        hashB.Should().NotBe(hashA);
        // Xác nhận PDF A thực sự vẫn tồn tại ở đầu chuỗi incremental updates bên trong PDF B
        pdfBBytes.AsSpan(0, pdfABytes.Length).SequenceEqual(pdfABytes).Should().BeTrue();

        using var buyerKey = CreateTestCert("CN=Nguyễn Văn Mua,UID=CCCD:001099000111");
        using var sellerKey = CreateTestCert("CN=Trần Thị Bán,UID=CCCD:001099000222");

        var tempDir = Path.Combine(Path.GetTempPath(), $"trustsim-verify-inc-ab-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var pfxPath = Path.Combine(tempDir, "platform.pfx");
            var pdfSigningService = new PdfSigningService(
                NullLogger<PdfSigningService>.Instance,
                new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["DigitalSignature:CertPath"] = pfxPath,
                    ["DigitalSignature:CertPassword"] = "UnitTest2026@Pass",
                    ["DigitalSignature:TsaUrl"] = "http://127.0.0.1:1/unreachable-tsa"
                }).Build());

            // 3. Niêm phong PAdES lên B nhưng /Reason khai gian hash của A (KHÔNG có Redis snapshot)
            var sealedBResult = await pdfSigningService.SignPdfPadesAsync(
                pdfBBytes,
                $"Dấu niêm phong PAdES của nền tảng TrustSim xác nhận hợp đồng đã được Bên Mua và Bên Bán ký số VNPT SmartCA (SHA-256 tài liệu gốc: {hashA})",
                "Vietnam",
                Array.Empty<SignatureStampBoxDto>());

            var sealedPdfPath = Path.Combine(tempDir, "sealed-incremental-b.pdf");
            await File.WriteAllBytesAsync(sealedPdfPath, sealedBResult.SignedPdfBytes);

            trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
            trade.TransferContract.DocumentUrl = sealedPdfPath;
            trade.TransferContract.DocumentHash = sealedBResult.Sha256Hash;
            trade.TransferContract.PadesSignatureSerial = sealedBResult.CertificateSerial;
            trade.TransferContract.PadesSignatureHash = sealedBResult.Sha256Hash;
            trade.TransferContract.SealedAt = sealedBResult.SignedAt;

            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, buyerId, SignatureRole.BUYER, buyerKey, hashA));
            trade.TransferContract.DigitalSignatures.Add(BuildValidSmartCaSignature(trade.TransferContract.Id, sellerId, SignatureRole.SELLER, sellerKey, hashA));

            _tradeRepoMock.Setup(r => r.GetByIdAsync(tradeId, It.IsAny<CancellationToken>()))
                .ReturnsAsync(trade);

            var controller = CreateContractsController(pdfSigningService, _signatureVerifier);
            var actionResult = await controller.VerifyIntegrity(tradeId, new VerifyContractIntegrityRequest(sealedBResult.Sha256Hash));

            var okResult = actionResult.Should().BeOfType<OkObjectResult>().Subject;
            var payload = okResult.Value.Should().BeOfType<ApiResponse<VerifyContractIntegrityResponse>>().Subject;
            payload.Data!.IsValid.Should().BeFalse();
            payload.Data.HashMatched.Should().BeTrue();
            payload.Data.Message.Should().Contain("phiên bản PDF ngay trước lần niêm phong PAdES cuối cùng không khớp");
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task PdfSigningBackgroundWorker_WhenTwoWorkersDispatchSealedNotificationsConcurrently_ShouldCreateOnlyOneDbRowAndOneEmissionPerRecipient()
    {
        var dbName = $"smartca-concurrent-notif-{Guid.NewGuid():N}";
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);
        trade.TransferContract!.ContractStatus = ContractStatus.FULLY_SIGNED;
        trade.TransferContract.DocumentUrl = "https://cdn.trustsim.vn/contracts/already-sealed.pdf";
        trade.TransferContract.DocumentHash = new string('a', 64);
        trade.TransferContract.PadesSignatureSerial = "SEALSERIAL999";

        var realtimePushCount = new ConcurrentDictionary<Guid, int>();
        var emailSendCount = new ConcurrentDictionary<Guid, int>();
        var emailDone = new CountdownEvent(2);

        var realtimeMock = new Mock<IAuctionRealtimeNotifier>();
        realtimeMock.Setup(r => r.NotifyPersonalNotificationAsync(It.IsAny<Guid>(), It.IsAny<NotificationDto>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, NotificationDto, CancellationToken>((uid, _, _) => realtimePushCount.AddOrUpdate(uid, 1, (_, c) => c + 1))
            .Returns(Task.CompletedTask);

        var emailServiceMock = new Mock<IEmailService>();
        emailServiceMock.Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, string, CancellationToken>((to, _, _, _) =>
            {
                var uid = to == trade.Buyer!.Email ? buyerId : sellerId;
                emailSendCount.AddOrUpdate(uid, 1, (_, c) => c + 1);
                if (!emailDone.IsSet) { try { emailDone.Signal(); } catch { } }
            })
            .ReturnsAsync(true);

        // Tạo 2 worker độc lập chia sẻ cùng DB InMemory và KHÔNG có Redis marker cache
        PdfSigningBackgroundWorker BuildConcurrentWorker()
        {
            var services = new ServiceCollection();
            services.AddScoped<TrustSimDbContext>(_ =>
            {
                var options = new DbContextOptionsBuilder<TrustSimDbContext>()
                    .UseInMemoryDatabase(dbName)
                    .Options;
                return new TestTrustSimDbContext(options);
            });
            services.AddScoped<INotificationRepository, NotificationRepository>();
            services.AddScoped<IEmailService>(_ => emailServiceMock.Object);
            services.AddScoped<IAuctionRealtimeNotifier>(_ => realtimeMock.Object);
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddScoped<IUnitOfWork>(sp =>
            {
                var uow = new Mock<IUnitOfWork>();
                var notifRepo = sp.GetRequiredService<INotificationRepository>();
                var userRepo = new Mock<IUserAccountRepository>();
                userRepo.Setup(u => u.GetByIdAsync(buyerId, It.IsAny<CancellationToken>())).ReturnsAsync(trade.Buyer);
                userRepo.Setup(u => u.GetByIdAsync(sellerId, It.IsAny<CancellationToken>())).ReturnsAsync(trade.Seller);
                var tradeRepo = new Mock<ITradeTransactionRepository>();
                tradeRepo.Setup(t => t.GetByIdAsync(tradeId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);

                uow.SetupGet(x => x.Notifications).Returns(notifRepo);
                uow.SetupGet(x => x.Users).Returns(userRepo.Object);
                uow.SetupGet(x => x.TradeTransactions).Returns(tradeRepo.Object);
                return uow.Object;
            });
            services.AddScoped<INotificationService>(sp => new NotificationService(
                sp.GetRequiredService<IUnitOfWork>(),
                sp.GetRequiredService<IEmailService>(),
                sp.GetRequiredService<IAuctionRealtimeNotifier>(),
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<IConfiguration>(),
                NullLogger<NotificationService>.Instance));
            services.AddScoped(_ => new Mock<IPdfContractService>().Object);
            services.AddScoped(_ => new Mock<IPdfSigningService>().Object);
            services.AddScoped(_ => new Mock<ICloudStorageService>().Object);
            services.AddSingleton(_sessionStore);
            services.AddSingleton(_signatureVerifier);

            var provider = services.BuildServiceProvider();
            return new PdfSigningBackgroundWorker(
                NullLogger<PdfSigningBackgroundWorker>.Instance,
                provider,
                new ConfigurationBuilder().Build(),
                redis: null);
        }

        var worker1 = BuildConcurrentWorker();
        var worker2 = BuildConcurrentWorker();

        var emptyCacheDbMock = new Mock<IDatabase>();
        emptyCacheDbMock.Setup(d => d.KeyExistsAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).ReturnsAsync(false);
        emptyCacheDbMock.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<When>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        emptyCacheDbMock.Setup(d => d.StringSetAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<TimeSpan?>(), It.IsAny<When>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        emptyCacheDbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>())).ReturnsAsync(true);
        emptyCacheDbMock.Setup(d => d.StreamAcknowledgeAsync(It.IsAny<RedisKey>(), It.IsAny<RedisValue>(), It.IsAny<RedisValue>(), It.IsAny<CommandFlags>())).ReturnsAsync(1);

        var entry = new StreamEntry("1700000000030-0", new NameValueEntry[]
        {
            new("tradeId", tradeId.ToString()),
            new("isAutoEnforced", "false")
        });

        // Chạy đồng thời 2 worker trên cùng 1 tradeId với Redis marker cache trống
        var outcomes = await Task.WhenAll(
            worker1.HandleStreamEntryAsync(emptyCacheDbMock.Object, entry, CancellationToken.None),
            worker2.HandleStreamEntryAsync(emptyCacheDbMock.Object, entry, CancellationToken.None));

        outcomes.Should().OnlyContain(o => o == SealingJobOutcome.Succeeded);
        emailDone.Wait(TimeSpan.FromSeconds(3));

        // Kiểm tra DB chỉ có ĐÚNG 1 bản ghi cho Buyer và 1 bản ghi cho Seller (tổng 2 dòng, không phải 4)
        var verifyOptions = new DbContextOptionsBuilder<TrustSimDbContext>().UseInMemoryDatabase(dbName).Options;
        await using var verifyCtx = new TestTrustSimDbContext(verifyOptions);
        var savedNotifications = await verifyCtx.Notifications.ToListAsync();
        savedNotifications.Should().HaveCount(2);
        savedNotifications.Select(n => n.UserId).Should().BeEquivalentTo(new[] { buyerId, sellerId });

        // Mỗi người nhận chỉ được phát SignalR đúng 1 lần và email tối đa 1 lần
        realtimePushCount[buyerId].Should().Be(1);
        realtimePushCount[sellerId].Should().Be(1);
        emailSendCount.GetValueOrDefault(buyerId).Should().BeLessOrEqualTo(1);
        emailSendCount.GetValueOrDefault(sellerId).Should().BeLessOrEqualTo(1);
    }

    [Fact]
    public async Task NotificationService_TrySendIdempotentNotification_WhenBestEffortEmailFails_ShouldStillPersistInAppOnceAndNotDuplicateOnReplay()
    {
        var dbName = $"smartca-best-effort-email-{Guid.NewGuid():N}";
        var tradeId = Guid.NewGuid();
        var buyerId = Guid.NewGuid();
        var sellerId = Guid.NewGuid();
        var trade = CreateSampleTrade(tradeId, buyerId, sellerId);

        var emailAttempted = new ManualResetEventSlim(false);
        var realtimeCount = 0;

        var realtimeMock = new Mock<IAuctionRealtimeNotifier>();
        realtimeMock.Setup(r => r.NotifyPersonalNotificationAsync(buyerId, It.IsAny<NotificationDto>(), It.IsAny<CancellationToken>()))
            .Callback(() => Interlocked.Increment(ref realtimeCount))
            .Returns(Task.CompletedTask);

        var failingEmailMock = new Mock<IEmailService>();
        failingEmailMock.Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() => emailAttempted.Set())
            .ThrowsAsync(new InvalidOperationException("SMTP server unavailable"));

        var services = new ServiceCollection();
        services.AddScoped<IEmailService>(_ => failingEmailMock.Object);
        var provider = services.BuildServiceProvider();

        var dbOptions = new DbContextOptionsBuilder<TrustSimDbContext>().UseInMemoryDatabase(dbName).Options;
        await using var dbCtx = new TestTrustSimDbContext(dbOptions);
        var notifRepo = new NotificationRepository(dbCtx);

        var userRepo = new Mock<IUserAccountRepository>();
        userRepo.Setup(u => u.GetByIdAsync(buyerId, It.IsAny<CancellationToken>())).ReturnsAsync(trade.Buyer);
        var tradeRepo = new Mock<ITradeTransactionRepository>();
        tradeRepo.Setup(t => t.GetByIdAsync(tradeId, It.IsAny<CancellationToken>())).ReturnsAsync(trade);

        var uowMock = new Mock<IUnitOfWork>();
        uowMock.SetupGet(x => x.Notifications).Returns(notifRepo);
        uowMock.SetupGet(x => x.Users).Returns(userRepo.Object);
        uowMock.SetupGet(x => x.TradeTransactions).Returns(tradeRepo.Object);

        var notificationService = new NotificationService(
            uowMock.Object,
            failingEmailMock.Object,
            realtimeMock.Object,
            provider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<NotificationService>.Instance);

        var idempotencyKey = PdfSigningBackgroundWorker.BuildSealedNotificationIdempotencyKey(tradeId, buyerId);

        // Lần 1: Email best-effort ném lỗi nhưng bản ghi in-app vẫn thành công nguyên tử và không làm hỏng luồng chính
        var createdFirst = await notificationService.TrySendIdempotentNotificationAsync(
            idempotencyKey,
            buyerId,
            NotificationType.CONTRACT_FULLY_SIGNED,
            "Hợp đồng đã được niêm phong",
            "Nội dung thông báo",
            actionUrl: "https://cdn.trustsim.vn/contracts/sealed.pdf",
            referenceType: "TradeTransaction",
            referenceId: tradeId,
            sendEmail: true);

        createdFirst.Should().BeTrue();
        emailAttempted.Wait(TimeSpan.FromSeconds(3)).Should().BeTrue();
        realtimeCount.Should().Be(1);

        // Lần 2 (replay): trả false, không tạo bản ghi thứ 2, không push lại SignalR (email không retry vì là best-effort)
        var createdSecond = await notificationService.TrySendIdempotentNotificationAsync(
            idempotencyKey,
            buyerId,
            NotificationType.CONTRACT_FULLY_SIGNED,
            "Hợp đồng đã được niêm phong",
            "Nội dung thông báo",
            actionUrl: "https://cdn.trustsim.vn/contracts/sealed.pdf",
            referenceType: "TradeTransaction",
            referenceId: tradeId,
            sendEmail: true);

        createdSecond.Should().BeFalse();
        realtimeCount.Should().Be(1);
        (await dbCtx.Notifications.CountAsync()).Should().Be(1);
    }

    /* ═══════════════════════════════════════════════════════════════════
       RE-REVIEW ROUND 6: POSTGRESQL SNAKE_CASE SCHEMA VERIFICATION &
       CI-READY REAL POSTGRESQL INTEGRATION TEST
       ═══════════════════════════════════════════════════════════════════ */

    [Fact]
    public void NotificationRepository_BuildPostgreSqlIdempotentInsertSql_ShouldMatchActualSnakeCaseEfModelAndIncludeAllRequiredColumns()
    {
        var options = new DbContextOptionsBuilder<TrustSimDbContext>()
            .UseNpgsql("Host=localhost;Database=trustsim_schema_check;Username=postgres;Password=postgres", o => o.UseVector())
            .Options;

        using var ctx = new TrustSimDbContext(options);
        var sql = NotificationRepository.BuildPostgreSqlIdempotentInsertSql(ctx.Model);

        // Xác nhận dùng đúng bảng và cột lowercase snake_case theo EF Core model thực tế
        sql.Should().Contain("INSERT INTO \"notifications\"");
        sql.Should().Contain("ON CONFLICT (\"id\") DO NOTHING");
        sql.Should().NotContain("\"Notifications\"");
        sql.Should().NotContain("\"Id\"");
        sql.Should().NotContain("\"UserId\"");

        var entityType = ctx.Model.FindEntityType(typeof(TrustSimBackend.Domain.Entities.System.Notification))!;
        var storeObject = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(
            entityType.GetTableName()!, entityType.GetSchema());

        // Mọi cột NOT NULL của Notification trong schema PostgreSQL (bao gồm is_active, created_date, updated_date, is_deleted, is_read...) phải có mặt trong câu INSERT
        var requiredColumns = entityType.GetProperties()
            .Where(p => !p.IsNullable)
            .Select(p => p.GetColumnName(storeObject)!)
            .ToList();

        requiredColumns.Should().Contain(new[]
        {
            "id", "user_id", "title", "content", "notification_type",
            "is_read", "is_active", "created_date", "updated_date", "is_deleted"
        });

        foreach (var col in requiredColumns)
        {
            sql.Should().Contain($"\"{col}\"", $"cột bắt buộc '{col}' phải có trong câu SQL INSERT trực tiếp");
        }
    }

    [PostgreSqlFact]
    [Trait("Category", "PostgreSqlIntegration")]
    public async Task NotificationRepository_PostgreSql_TryInsertIdempotentTwiceAndConcurrentlyFromTwoWorkers_ShouldPersistOneRowAndEmitOnce()
    {
        var connectionString = Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")!;
        var tradeId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var username = $"pg_smartca_test_{userId:N}";
        var email = $"{username}@trustsim.test";

        TrustSimDbContext CreatePgContext()
        {
            var opts = new DbContextOptionsBuilder<TrustSimDbContext>()
                .UseNpgsql(connectionString, o => o.UseVector())
                .Options;
            return new TrustSimDbContext(opts);
        }

        // Chuẩn bị user thỏa FK fk_notifications_user_account_user_id
        await using (var setupCtx = CreatePgContext())
        {
            setupCtx.UserAccounts.Add(new UserAccount
            {
                Id = userId,
                UserName = username,
                Email = email,
                PasswordHash = "TEST_HASH",
                IsActive = true,
                CreatedDate = DateTime.UtcNow,
                UpdatedDate = DateTime.UtcNow
            });
            await setupCtx.SaveChangesAsync();
        }

        var seqKey = $"PG_SEQ:{tradeId:N}:{userId:N}";
        var seqId = NotificationService.ComputeDeterministicNotificationId(seqKey);
        var concKey = PdfSigningBackgroundWorker.BuildSealedNotificationIdempotencyKey(tradeId, userId);
        var concId = NotificationService.ComputeDeterministicNotificationId(concKey);

        try
        {
            // 1. Chèn tuần tự 2 lần cùng khóa qua nhánh PostgreSQL thật (IsRelational() == true)
            await using (var ctx = CreatePgContext())
            {
                var repo = new NotificationRepository(ctx);
                var first = new TrustSimBackend.Domain.Entities.System.Notification
                {
                    Id = seqId,
                    UserId = userId,
                    Title = "PG Idempotent Test",
                    Content = "Sequential insert test",
                    NotificationType = NotificationType.CONTRACT_FULLY_SIGNED,
                    ReferenceType = "TradeTransaction",
                    ReferenceId = tradeId,
                    ActionUrl = "https://cdn.trustsim.vn/contracts/pg-test.pdf",
                    IsRead = false,
                    IsActive = true
                };
                var second = new TrustSimBackend.Domain.Entities.System.Notification
                {
                    Id = seqId,
                    UserId = userId,
                    Title = "PG Idempotent Test Duplicate",
                    Content = "Should conflict on id",
                    NotificationType = NotificationType.CONTRACT_FULLY_SIGNED,
                    ReferenceType = "TradeTransaction",
                    ReferenceId = tradeId,
                    IsRead = false,
                    IsActive = true
                };

                (await repo.TryInsertIdempotentAsync(first)).Should().BeTrue();
                (await repo.TryInsertIdempotentAsync(second)).Should().BeFalse();

                var persisted = await ctx.Notifications.AsNoTracking().SingleAsync(n => n.Id == seqId);
                persisted.IsActive.Should().BeTrue();
                persisted.CreatedBy.Should().Be("System");
                persisted.UpdatedBy.Should().Be("System");
                persisted.CreatedDate.Kind.Should().Be(DateTimeKind.Utc);
                persisted.UpdatedDate.Kind.Should().Be(DateTimeKind.Utc);
            }

            // 2. Chèn đồng thời từ 2 worker/service độc lập trên PostgreSQL thật -> đúng 1 hàng và đúng 1 lần phát SignalR
            var realtimeEmitCount = 0;
            var realtimeMock = new Mock<IAuctionRealtimeNotifier>();
            realtimeMock.Setup(r => r.NotifyPersonalNotificationAsync(userId, It.IsAny<NotificationDto>(), It.IsAny<CancellationToken>()))
                .Callback(() => Interlocked.Increment(ref realtimeEmitCount))
                .Returns(Task.CompletedTask);

            var emailMock = new Mock<IEmailService>();
            emailMock.Setup(e => e.SendEmailAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(true);

            async Task<bool> RunWorkerSendAsync()
            {
                var services = new ServiceCollection();
                services.AddScoped<IEmailService>(_ => emailMock.Object);
                var sp = services.BuildServiceProvider();

                await using var ctx = CreatePgContext();
                var repo = new NotificationRepository(ctx);
                var userRepo = new Mock<IUserAccountRepository>();
                userRepo.Setup(u => u.GetByIdAsync(userId, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new UserAccount { Id = userId, Email = email, UserName = username });

                var uowMock = new Mock<IUnitOfWork>();
                uowMock.SetupGet(u => u.Notifications).Returns(repo);
                uowMock.SetupGet(u => u.Users).Returns(userRepo.Object);

                var svc = new NotificationService(
                    uowMock.Object,
                    emailMock.Object,
                    realtimeMock.Object,
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    new ConfigurationBuilder().Build(),
                    NullLogger<NotificationService>.Instance);

                return await svc.TrySendIdempotentNotificationAsync(
                    concKey,
                    userId,
                    NotificationType.CONTRACT_FULLY_SIGNED,
                    "Hợp đồng đã được niêm phong",
                    "PG concurrent test",
                    actionUrl: "https://cdn.trustsim.vn/contracts/pg-conc.pdf",
                    referenceType: "TradeTransaction",
                    referenceId: tradeId,
                    sendEmail: false);
            }

            var results = await Task.WhenAll(RunWorkerSendAsync(), RunWorkerSendAsync());
            results.Count(r => r).Should().Be(1);
            results.Count(r => !r).Should().Be(1);
            realtimeEmitCount.Should().Be(1);

            await using var verifyCtx = CreatePgContext();
            var rows = await verifyCtx.Notifications.AsNoTracking().Where(n => n.Id == concId).ToListAsync();
            rows.Should().HaveCount(1);
            rows[0].IsActive.Should().BeTrue();
        }
        finally
        {
            await using var cleanupCtx = CreatePgContext();
            var notifIds = new[] { seqId, concId };
            var toDelete = await cleanupCtx.Notifications.Where(n => notifIds.Contains(n.Id)).ToListAsync();
            cleanupCtx.Notifications.RemoveRange(toDelete);
            var user = await cleanupCtx.UserAccounts.FirstOrDefaultAsync(u => u.Id == userId);
            if (user != null) cleanupCtx.UserAccounts.Remove(user);
            await cleanupCtx.SaveChangesAsync();
        }
    }

    private sealed class PostgreSqlFactAttribute : FactAttribute
    {
        public PostgreSqlFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TRUSTSIM_TEST_POSTGRES_CONNECTION")))
            {
                Skip = "Chưa cấu hình biến môi trường TRUSTSIM_TEST_POSTGRES_CONNECTION để chạy integration test với PostgreSQL thật (CI cần cung cấp PostgreSQL).";
            }
        }
    }

    /* ═══════════════════════════════════════════════════════════════════
       HELPERS
       ═══════════════════════════════════════════════════════════════════ */

    private ContractsController CreateContractsController(
        IPdfSigningService pdfSigningService,
        ISmartCaSignatureVerifier signatureVerifier,
        Guid? currentUserId = null,
        string currentUserRole = "ADMIN")
    {
        var currentUserMock = new Mock<ICurrentUserService>();
        var actorId = currentUserId ?? Guid.NewGuid();
        currentUserMock.Setup(u => u.UserId).Returns(actorId);
        currentUserMock.Setup(u => u.Role).Returns(currentUserRole);
        currentUserMock.Setup(u => u.IsAuthenticated).Returns(true);

        var services = new ServiceCollection();
        services.AddScoped(_ => _uowMock.Object);
        services.AddScoped(_ => currentUserMock.Object);
        services.AddSingleton(pdfSigningService);
        services.AddSingleton(signatureVerifier);
        var provider = services.BuildServiceProvider();

        return new ContractsController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = provider }
            }
        };
    }

    private static DigitalSignature BuildValidSmartCaSignature(
        Guid transferContractId,
        Guid userId,
        SignatureRole role,
        TestX509KeyPair keyPair,
        string rawPdfSha256Hex)
    {
        return new DigitalSignature
        {
            Id = Guid.NewGuid(),
            TransferContractId = transferContractId,
            UserId = userId,
            SignatureRole = role,
            AuthMethod = "VNPT_SMARTCA",
            CryptographicSignature = keyPair.SignSha256Hex(rawPdfSha256Hex),
            SignedAt = DateTime.UtcNow,
            AuditMetadataJson = JsonSerializer.Serialize(new
            {
                SignatureModel = "SMARTCA_DETACHED_HASH_SIGNATURE_WITH_PLATFORM_PADES_SEAL",
                SignedDocumentHash = rawPdfSha256Hex,
                CertificateDataBase64 = keyPair.CertDataBase64,
                SerialNumber = keyPair.SerialNumber
            })
        };
    }

    private CompleteSmartCaContractSignCommandHandler CreateCompleteHandler(
        ISmartCaSessionStore store,
        SmartCaSettings? smartCaSettings = null)
    {
        return new CompleteSmartCaContractSignCommandHandler(
            _uowMock.Object,
            _smartCaServiceMock.Object,
            store,
            _signatureVerifier,
            _signingQueueMock.Object,
            _delayQueueMock.Object,
            Options.Create(new TradeDeadlineSettings()),
            NullLogger<CompleteSmartCaContractSignCommandHandler>.Instance,
            smartCaSettings != null ? Options.Create(smartCaSettings) : null);
    }

    private PdfSigningBackgroundWorker CreateSealingWorker(
        IPdfContractService pdfContractService,
        IPdfSigningService pdfSigningService,
        ICloudStorageService cloudStorageService,
        INotificationService notificationService,
        ISmartCaSessionStore sessionStore,
        bool includeSignatureVerifier = true)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => _uowMock.Object);
        services.AddScoped(_ => pdfContractService);
        services.AddScoped(_ => pdfSigningService);
        services.AddScoped(_ => cloudStorageService);
        services.AddScoped(_ => notificationService);
        services.AddSingleton(sessionStore);
        if (includeSignatureVerifier)
        {
            services.AddSingleton(_signatureVerifier);
        }
        var provider = services.BuildServiceProvider();

        var config = new ConfigurationBuilder().Build();
        return new PdfSigningBackgroundWorker(
            NullLogger<PdfSigningBackgroundWorker>.Instance,
            provider,
            config,
            redis: null);
    }

    private static byte[] CreateValidSamplePdfBytes(string tradeCode)
    {
        using var ms = new MemoryStream();
        using (var writer = new PdfWriter(ms))
        using (var pdf = new PdfDocument(writer))
        using (var doc = new Document(pdf))
        {
            doc.Add(new Paragraph($"HOP DONG CHUYEN NHUONG SIM TRUSTSIM - {tradeCode}"));
            doc.Add(new Paragraph("Ben Mua va Ben Ban dong y ky so VNPT SmartCA."));
        }
        return ms.ToArray();
    }

    private static TestX509KeyPair CreateTestCert(string subject)
    {
        var rsa = RSA.Create(2048);
        var dnBuilder = new X500DistinguishedNameBuilder();
        dnBuilder.AddCommonName(subject);
        var req = new CertificateRequest(dnBuilder.Build(), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var now = DateTimeOffset.UtcNow;
        var cert = req.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        return new TestX509KeyPair(rsa, cert, subject);
    }

    private sealed class InMemoryRedisBroker
    {
        private readonly ConcurrentDictionary<string, string> _data = new(StringComparer.Ordinal);

        public IConnectionMultiplexer CreateMultiplexer(bool isConnected = true)
        {
            var dbMock = new Mock<IDatabase>();

            dbMock.Setup(d => d.StringSetAsync(
                    It.IsAny<RedisKey>(),
                    It.IsAny<RedisValue>(),
                    It.IsAny<TimeSpan?>(),
                    It.IsAny<bool>(),
                    It.IsAny<When>(),
                    It.IsAny<CommandFlags>()))
                .ReturnsAsync((RedisKey key, RedisValue val, TimeSpan? _, bool _, When when, CommandFlags _) =>
                {
                    var k = key.ToString();
                    var v = val.ToString();
                    if (when == When.NotExists)
                    {
                        return _data.TryAdd(k, v);
                    }
                    _data[k] = v;
                    return true;
                });

            dbMock.Setup(d => d.StringSetAsync(
                    It.IsAny<RedisKey>(),
                    It.IsAny<RedisValue>(),
                    It.IsAny<TimeSpan?>(),
                    It.IsAny<When>(),
                    It.IsAny<CommandFlags>()))
                .ReturnsAsync((RedisKey key, RedisValue val, TimeSpan? _, When when, CommandFlags _) =>
                {
                    var k = key.ToString();
                    var v = val.ToString();
                    if (when == When.NotExists)
                    {
                        return _data.TryAdd(k, v);
                    }
                    _data[k] = v;
                    return true;
                });

            dbMock.Setup(d => d.StringGetAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync((RedisKey key, CommandFlags _) =>
                    _data.TryGetValue(key.ToString(), out var v) ? (RedisValue)v : RedisValue.Null);

            dbMock.Setup(d => d.KeyDeleteAsync(It.IsAny<RedisKey>(), It.IsAny<CommandFlags>()))
                .ReturnsAsync((RedisKey key, CommandFlags flags) => _data.TryRemove(key.ToString(), out _));

            var muxMock = new Mock<IConnectionMultiplexer>();
            muxMock.Setup(m => m.IsConnected).Returns(isConnected);
            muxMock.Setup(m => m.GetDatabase(It.IsAny<int>(), It.IsAny<object>())).Returns(dbMock.Object);
            return muxMock.Object;
        }
    }

    private sealed class TestX509KeyPair : IDisposable
    {
        private readonly RSA _rsa;
        private readonly X509Certificate2 _cert;
        public string Subject { get; }
        public string SerialNumber => _cert.SerialNumber;
        public string CertDataBase64 { get; }

        public TestX509KeyPair(RSA rsa, X509Certificate2 cert, string subject)
        {
            _rsa = rsa;
            _cert = cert;
            Subject = subject;
            CertDataBase64 = Convert.ToBase64String(cert.Export(X509ContentType.Cert));
        }

        public SmartCaCertificateDto ToDto() => new(
            CertId: Guid.NewGuid().ToString(),
            SerialNumber: SerialNumber,
            ServiceType: "SMARTCA",
            ServiceName: "SMARTCA PERSONAL PRO",
            CertStatus: "Đang hoạt động",
            CertSubject: Subject,
            ValidFrom: _cert.NotBefore.ToUniversalTime(),
            ValidTo: _cert.NotAfter.ToUniversalTime(),
            CertDataBase64: CertDataBase64,
            CaCertBase64: null,
            RootCertBase64: null);

        public string SignSha256Hex(string sha256Hex)
        {
            var hashBytes = Convert.FromHexString(sha256Hex);
            var sigBytes = _rsa.SignHash(hashBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return Convert.ToBase64String(sigBytes);
        }

        public void Dispose()
        {
            _cert.Dispose();
            _rsa.Dispose();
        }
    }

    private static TradeTransaction CreateSampleTrade(Guid tradeId, Guid buyerId, Guid sellerId)
    {
        var buyer = new UserAccount
        {
            Id = buyerId,
            UserName = "buyer_smartca",
            Email = "buyer@trustsim.vn",
            UserProfile = new UserProfile
            {
                Id = Guid.NewGuid(),
                UserAccountId = buyerId,
                FullName = "Nguyễn Văn Mua",
                IdentityNumber = "001099000111",
                VerificationStatus = VerificationStatus.VERIFIED
            }
        };

        var seller = new UserAccount
        {
            Id = sellerId,
            UserName = "seller_smartca",
            Email = "seller@trustsim.vn",
            UserProfile = new UserProfile
            {
                Id = Guid.NewGuid(),
                UserAccountId = sellerId,
                FullName = "Trần Thị Bán",
                IdentityNumber = "001099000222",
                VerificationStatus = VerificationStatus.VERIFIED
            }
        };

        var contract = new TransferContract
        {
            Id = Guid.NewGuid(),
            TradeTransactionId = tradeId,
            ContractStatus = ContractStatus.DRAFT
        };

        return new TradeTransaction
        {
            Id = tradeId,
            AuctionId = Guid.NewGuid(),
            TradeTransactionCode = "TRD-2026-9999",
            BuyerId = buyerId,
            Buyer = buyer,
            SellerId = sellerId,
            Seller = seller,
            TradeTransactionStatus = TradeTransactionStatus.PendingSignature,
            TransferContract = contract
        };
    }

    private static HttpClient CreateStubHttpClient(HttpStatusCode statusCode, string responseJson)
    {
        var handler = new StubHttpMessageHandler(statusCode, responseJson);
        return new HttpClient(handler);
    }

    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _statusCode;
        private readonly string _responseJson;

        public StubHttpMessageHandler(HttpStatusCode statusCode, string responseJson)
        {
            _statusCode = statusCode;
            _responseJson = responseJson;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(_statusCode)
            {
                Content = new StringContent(_responseJson, Encoding.UTF8, "application/json")
            };
            return Task.FromResult(response);
        }
    }

    private sealed class ThrowingHttpMessageHandler : HttpMessageHandler
    {
        private readonly Exception _exception;

        public ThrowingHttpMessageHandler(Exception exception)
        {
            _exception = exception;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw _exception;
        }
    }
}
