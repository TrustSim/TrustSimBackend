using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Ai.Commands;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;
using TrustSimBackend.Application.Features.Sim.Validators;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Domain.Repositories;
using TrustSimBackend.Infrastructure.Persistence;
using TrustSimBackend.Infrastructure.Persistence.Repositories;
using TrustSimBackend.Infrastructure.Services.Ai;
using TrustSimBackend.Tests.Common;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Ai;

public class SimValuationRhythmAndMathTests
{
    [Fact]
    public async Task DisjointBlockExtraction_ShouldPickOptimalRhythmWithoutDoubleCountingSubCategories()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        await DbSeeder.SeedAsync(context);

        var extractor = new SimFeatureExtractor(context);
        var mathEngine = new SimValuationMathEngine();

        // 1. Bát quý 8: chỉ nhận BAT_QUY ở nhịp 2.8, tuyệt đối không cộng trùng LUC_QUY, NGU_QUY, TU_QUY
        var batQuy = extractor.ExtractFeatures("0988888888");
        batQuy.SelectedRhythmValue.Should().Be("2.8");
        batQuy.FormattedNumber.Should().Be("09.88888888");
        batQuy.DetectedCategories.Select(c => c.CategoryCode).Should().Contain("BAT_QUY");
        batQuy.DetectedCategories.Select(c => c.CategoryCode)
            .Should().NotContain(new[] { "LUC_QUY", "NGU_QUY", "TU_QUY", "TAM_HOA" });

        // 2. Cụm 6868 khớp cả LOC_PHAT_KEP (3.5) và LAP_DOI (2.0) -> chỉ giữ LOC_PHAT_KEP; kết hợp 3979 ở nhịp 2.4.4
        var kep244 = extractor.ExtractFeatures("0968683979");
        kep244.SelectedRhythmValue.Should().Be("2.4.4");
        kep244.FormattedNumber.Should().Be("09.6868.3979");
        kep244.DetectedCategories.Select(c => c.CategoryCode).Should().Contain("LOC_PHAT_KEP");
        kep244.DetectedCategories.Select(c => c.CategoryCode).Should().Contain("THAN_TAI_KEP");
        kep244.DetectedCategories.Select(c => c.CategoryCode).Should().NotContain("LAP_DOI");

        // 3. Nhịp xxxx.yyyy.zz (4.4.2): 0909.1368.79 tách trọn 3 cụm Lặp đôi 0909 + Sinh tài lộc phát 1368 + Thần tài lớn 79
        var multi442 = extractor.ExtractFeatures("0909136879");
        multi442.SelectedRhythmValue.Should().Be("4.4.2");
        multi442.FormattedNumber.Should().Be("0909.1368.79");
        multi442.DetectedCategories.Select(c => c.CategoryCode)
            .Should().Contain(new[] { "LAP_DOI", "CAT_TUONG_1368", "THAN_TAI_LON" });

        // 4. Nhịp Ngũ quý đuôi 3.2.5: 098.56.88888
        var nguQuy = extractor.ExtractFeatures("0985688888");
        nguQuy.SelectedRhythmValue.Should().Be("3.2.5");
        nguQuy.FormattedNumber.Should().Be("098.56.88888");
        nguQuy.DetectedCategories.Select(c => c.CategoryCode).Should().Contain("NGU_QUY");

        // 5. SIM phổ thông không khớp mẫu đặc biệt -> giữ nhịp chuẩn 3.3.4 (không bị rơi vào 2.8)
        var commonSim = extractor.ExtractFeatures("0328145271");
        commonSim.SelectedRhythmValue.Should().Be("3.3.4");
        commonSim.FormattedNumber.Should().Be("032.814.5271");
        commonSim.DetectedCategories.Select(c => c.CategoryCode).Should().ContainSingle().Which.Should().Be("SIM_THUONG");

        var commonMath = mathEngine.CalculateBaselinePrice(commonSim);
        commonMath.BaselinePrice.Should().BeInRange(180_000m, 350_000m);

        // 6. SIM đa cụm 0968.3979.88 phải chọn đúng nhịp 4.4.2 thay vì tách vụn 2.2.2.2.2 cắt ngang đầu 096
        var combo442 = extractor.ExtractFeatures("0968397988");
        combo442.SelectedRhythmValue.Should().Be("4.4.2");
        combo442.FormattedNumber.Should().Be("0968.3979.88");
        combo442.DetectedCategories.Select(c => c.CategoryCode)
            .Should().Contain(new[] { "THAN_TAI_KEP", "LOC_PHAT_68", "GANH_DAO" });

        // 7. SIM đầu 089 (0899488041) không bị cắt ngang đầu số thành 08.99, và 0869192776 giữ chuẩn 3.3.4 thay vì chẻ đuôi 27.76
        var plain089 = extractor.ExtractFeatures("0899488041");
        plain089.SelectedRhythmValue.Should().NotBe("2.2.2.2.2");
        plain089.FormattedNumber.Should().StartWith("089.");

        var sim086 = extractor.ExtractFeatures("0869192776");
        sim086.SelectedRhythmValue.Should().Be("3.3.4");
        sim086.FormattedNumber.Should().Be("086.919.2776");

        // 8. 0338889999 và 0886668888 phải giữ trọn đầu số 033/088 ở nhịp 3.3.4 (Tam hoa + Tứ quý)
        var tamTu033 = extractor.ExtractFeatures("0338889999");
        tamTu033.SelectedRhythmValue.Should().Be("3.3.4");
        tamTu033.DetectedCategories.Select(c => c.CategoryCode).Should().Contain(new[] { "TAM_HOA", "TU_QUY" });

        var tamTu088 = extractor.ExtractFeatures("0886668888");
        tamTu088.SelectedRhythmValue.Should().Be("3.3.4");
        tamTu088.DetectedCategories.Select(c => c.CategoryCode).Should().Contain(new[] { "TAM_HOA", "TU_QUY" });
    }

    [Fact]
    public async Task DynamicDatabasePatternRegex_WhenAdminAddsOrUpdatesCategoryInDb_ShouldRecognizeAndRecalculateWithoutCodeChanges()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        await DbSeeder.SeedAsync(context);

        // Admin thêm danh mục mới hoàn toàn vào DB bằng PatternRegex mà không sửa code C#
        var customCat = new SimCategory
        {
            Id = Guid.NewGuid(),
            CategoryCode = "NHAT_LOC_PHAT_168",
            CategoryName = "SIM Nhất Lộc Phát (168)",
            Description = "Đuôi 168 nhất lộc phát đại cát",
            ValuationMultiplier = 2.8f,
            PatternRegex = @"^168$",
            MatchScope = SimCategoryMatchScope.TAIL_BLOCK,
            IsActive = true
        };
        await context.SimCategories.AddAsync(customCat);
        await context.SaveChangesAsync();

        var extractor = new SimFeatureExtractor(context);
        var mathEngine = new SimValuationMathEngine();

        // Số 0981234168 theo nhịp 3.4.3 (098.1234.168) sẽ lộ cả SANH_TIEN (1234) và NHAT_LOC_PHAT_168 (168)
        var featuresLow = extractor.ExtractFeatures("0981234168");
        featuresLow.SelectedRhythmValue.Should().Be("3.4.3");
        featuresLow.FormattedNumber.Should().Be("098.1234.168");
        featuresLow.DetectedCategories.Select(c => c.CategoryCode)
            .Should().Contain(new[] { "SANH_TIEN", "NHAT_LOC_PHAT_168" });
        var priceBefore = mathEngine.CalculateBaselinePrice(featuresLow).BaselinePrice;

        // Admin tăng ValuationMultiplier của NHAT_LOC_PHAT_168 từ 2.8 -> 5.0 trong DB
        customCat.ValuationMultiplier = 5.0f;
        context.SimCategories.Update(customCat);
        await context.SaveChangesAsync();

        var featuresHigh = extractor.ExtractFeatures("0981234168");
        var priceAfter = mathEngine.CalculateBaselinePrice(featuresHigh).BaselinePrice;

        priceAfter.Should().BeGreaterThan(priceBefore);
    }

    [Fact]
    public async Task CategoryValidator_WhenPatternRegexIsMalformed_ShouldRejectAndPassValidRegex()
    {
        var validator = new CreateCategoryCommandValidator();

        var invalidCmd = new CreateCategoryCommand(
            CategoryCode: "TEST_BAD",
            CategoryName: "Danh mục lỗi",
            ValuationMultiplier: 2.0f,
            PatternRegex: "[unclosed_group(");

        var validCmd = new CreateCategoryCommand(
            CategoryCode: "TEST_GOOD",
            CategoryName: "Danh mục chuẩn",
            ValuationMultiplier: 2.5f,
            PatternRegex: @"^(?:168|268)$",
            MatchScope: SimCategoryMatchScope.TAIL_BLOCK);

        (await validator.ValidateAsync(invalidCmd)).IsValid.Should().BeFalse();
        (await validator.ValidateAsync(validCmd)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task EvaluateSimPriceCommand_ShouldCombineMathRagAndInternetMarket_AndSyncOptimalRhythmAndCategoriesToSimNumber()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        await DbSeeder.SeedAsync(context);

        var prefix098 = await context.PhonePrefixes.Include(p => p.SimCarrier).SingleAsync(p => p.PrefixValue == "098");
        var defaultRhythm = await context.FormatRhythms.SingleAsync(r => r.Value == "3.3.4");

        // Tạo 1 SIM mới trong kho ban đầu đang để nhịp mặc định 3.3.4 và chưa có mapping tổ hợp nào
        var sim = new SimNumber
        {
            Id = Guid.NewGuid(),
            PhoneNumber = "0985688888",
            Price = 100_000_000m,
            SimStatus = SimStatus.AVAILABLE,
            PhonePrefixId = prefix098.Id,
            FormatRhythmId = defaultRhythm.Id
        };
        await context.SimNumbers.AddAsync(sim);
        await context.SaveChangesAsync();

        var uowMock = new Mock<IUnitOfWork>();
        uowMock.Setup(u => u.SimNumbers).Returns(new SimNumberRepository(context));
        uowMock.Setup(u => u.FormatRhythms).Returns(new FormatRhythmRepository(context));
        uowMock.Setup(u => u.SimCategories).Returns(new SimCategoryRepository(context));
        uowMock.Setup(u => u.SimCategoryMappings).Returns(new SimCategoryMappingRepository(context));
        uowMock.Setup(u => u.SimValuations).Returns(new SimValuationRepository(context));
        uowMock.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) => context.SaveChangesAsync(ct));

        var ragChunkId = Guid.NewGuid();
        var ragMock = new Mock<IRagRetrievalService>();
        ragMock.Setup(r => r.RetrieveRelevantChunksAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<double>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<DocumentChunkSearchResult>
            {
                new() { ChunkId = ragChunkId, DocumentName = "DinhGiaSimChoAI.pdf", Content = "Ngũ quý 8 đầu 098 có thanh khoản rất cao.", Similarity = 0.89 }
            });

        var marketSearchMock = new Mock<IExternalSimMarketSearchService>();
        marketSearchMock.Setup(m => m.SearchMarketPricesAsync(It.IsAny<SimExtractedFeatures>(), It.IsAny<SimMathValuationResult>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ExternalMarketReferenceResult
            {
                Found = true,
                SearchQuery = "giá bán SIM Ngũ quý Viettel đầu 098",
                ReferenceMinPrice = 250_000_000m,
                ReferenceMaxPrice = 380_000_000m,
                ReferenceMedianPrice = 310_000_000m,
                MarketSummary = "Mặt bằng thị trường ngoài Internet dao động 250 - 380 triệu VNĐ.",
                SourceEngine = "GEMINI_GOOGLE_SEARCH",
                Sources = new List<ExternalMarketSourceDto>
                {
                    new() { Title = "Bảng giá Ngũ quý 8", Url = "https://example-sim-market.vn/ngu-quy-8" }
                }
            });

        ExternalMarketReferenceResult? capturedExternalMarket = null;
        IReadOnlyList<DocumentChunkSearchResult>? capturedRag = null;

        var agentMock = new Mock<ISemanticKernelAgentService>();
        agentMock.Setup(a => a.GenerateValuationReasoningAsync(
                It.IsAny<SimExtractedFeatures>(),
                It.IsAny<SimMathValuationResult>(),
                It.IsAny<IReadOnlyList<DocumentChunkSearchResult>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<ExternalMarketReferenceResult?>()))
            .Callback<SimExtractedFeatures, SimMathValuationResult, IReadOnlyList<DocumentChunkSearchResult>, CancellationToken, ExternalMarketReferenceResult?>(
                (_, _, rag, _, ext) =>
                {
                    capturedRag = rag;
                    capturedExternalMarket = ext;
                })
            .ReturnsAsync((SimExtractedFeatures f, SimMathValuationResult m, IReadOnlyList<DocumentChunkSearchResult> _, CancellationToken _, ExternalMarketReferenceResult? _) =>
                new AiValuationLlmResponse
                {
                    SuggestedPrice = 300_000_000m,
                    MinPrice = 250_000_000m,
                    MaxPrice = 360_000_000m,
                    ConfidenceScore = 0.96f,
                    MarketMultiplier = (float)(300_000_000m / m.BaselinePrice),
                    FormattedNumber = f.FormattedNumber,
                    RhythmRecommendation = f.SelectedRhythmValue,
                    ValuationReasoning = "Tổng hợp từ toán học cơ sở, RAG DB và mặt bằng Internet.",
                    FengShuiSummary = "Vượng khí đại cát.",
                    EngineSource = "SEMANTIC_KERNEL_GEMINI",
                    ModelUsed = "gemini-3-flash-preview"
                });

        var handler = new EvaluateSimPriceCommandHandler(
            new SimFeatureExtractor(context),
            new SimValuationMathEngine(Options.Create(new SimValuationOptions())),
            ragMock.Object,
            agentMock.Object,
            uowMock.Object,
            NullLogger<EvaluateSimPriceCommandHandler>.Instance,
            marketSearchMock.Object);

        var response = await handler.Handle(new EvaluateSimPriceCommand(sim.Id, null, null), CancellationToken.None);

        // 1. Xác minh đủ cả 3 nguồn được truyền vào AI Synthesis
        capturedRag.Should().NotBeNull().And.HaveCount(1);
        capturedExternalMarket.Should().NotBeNull();
        capturedExternalMarket!.Found.Should().BeTrue();

        // 2. Xác minh phản hồi trả đủ tài liệu RAG & nguồn Internet
        response.SelectedRhythmValue.Should().Be("3.2.5");
        response.FormattedNumber.Should().Be("098.56.88888");
        response.SuggestedPrice.Should().Be(300_000_000m);
        response.ReferencedDocuments.Should().Contain("DinhGiaSimChoAI.pdf");
        response.ExternalMarketSources.Should().ContainSingle(s => s.Url == "https://example-sim-market.vn/ngu-quy-8");

        // 3. Xác minh SimNumber đã được gán nhịp tối ưu 3.2.5 và đồng bộ SimCategoryMappings (nhưng chưa tự ghi đè Price)
        var updatedSim = await context.SimNumbers.Include(s => s.FormatRhythm).SingleAsync(s => s.Id == sim.Id);
        updatedSim.FormatRhythm!.Value.Should().Be("3.2.5");
        updatedSim.Price.Should().Be(100_000_000m);

        var mappings = await context.SimCategoryMappings
            .Include(m => m.SimCategory)
            .Where(m => m.SimNumberId == sim.Id)
            .ToListAsync();
        mappings.Select(m => m.SimCategory!.CategoryCode).Should().Contain("NGU_QUY");
    }

    [Fact]
    public async Task DbSeeder_ShouldSeedCorrectPrefixesRhythmsAndRegexDrivenMappings()
    {
        using var context = TestTrustSimDbContext.CreateInMemory();
        await DbSeeder.SeedAsync(context);

        // 0966668888 phải gắn đúng đầu 096 và nhịp 2.4.4
        var sim096 = await context.SimNumbers
            .Include(s => s.PhonePrefix)
            .Include(s => s.FormatRhythm)
            .SingleAsync(s => s.PhoneNumber == "0966668888");
        sim096.PhonePrefix!.PrefixValue.Should().Be("096");
        sim096.FormatRhythm!.Value.Should().Be("2.4.4");

        // 0918888999 phải gắn nhịp 3.4.3 (091.8888.999) với TU_QUY & TAM_HOA (không còn gán nhầm THAN_TAI_LON)
        var sim091 = await context.SimNumbers
            .Include(s => s.FormatRhythm)
            .Include(s => s.SimCategoryMappings).ThenInclude(m => m.SimCategory)
            .SingleAsync(s => s.PhoneNumber == "0918888999");
        sim091.FormatRhythm!.Value.Should().Be("3.4.3");
        var codes091 = sim091.SimCategoryMappings.Select(m => m.SimCategory!.CategoryCode).ToList();
        codes091.Should().Contain(new[] { "TU_QUY", "TAM_HOA" });
        codes091.Should().NotContain("THAN_TAI_LON");

        // 0987654321 phải nhận diện đúng SANH_LUI ở nhịp 2.8
        var simSanhLui = await context.SimNumbers
            .Include(s => s.FormatRhythm)
            .Include(s => s.SimCategoryMappings).ThenInclude(m => m.SimCategory)
            .SingleAsync(s => s.PhoneNumber == "0987654321");
        simSanhLui.FormatRhythm!.Value.Should().Be("2.8");
        simSanhLui.SimCategoryMappings.Select(m => m.SimCategory!.CategoryCode).Should().Contain("SANH_LUI");

        // Nhà mạng Gmobile và đầu số 099/059 có mặt đầy đủ
        (await context.PhonePrefixes.AnyAsync(p => p.PrefixValue == "099")).Should().BeTrue();
        (await context.PhonePrefixes.AnyAsync(p => p.PrefixValue == "059")).Should().BeTrue();
    }

    [Fact]
    public void ExternalMarketSearchFilters_ShouldRejectGoldNewsNoiseAndParseSimCatalogHtml()
    {
        GeminiExternalSimMarketSearchService.IsRelevantSimMarketSnippet(
            "Giá vàng hôm nay PNJ SJC 9999",
            "Giá vàng nhẫn SJC đứng yên ở 139,8 triệu đồng/lượng",
            "https://www.pnj.com.vn/site/gia-vang").Should().BeFalse();

        GeminiExternalSimMarketSearchService.IsRelevantSimMarketSnippet(
            "Bảng giá sim ngũ quý 88888 Viettel đầu 098",
            "Kho sim số đẹp Viettel giá từ 250 triệu",
            "https://simthanglong.vn/tim-sim/098*88888.html").Should().BeTrue();

        const string sampleHtml = @"
            <table>
              <tr>
                <td><span class=""sott"">1</span></td>
                <td class=""simso""><a href=""/0985688888"" title=""SIM 0985688888 - viettel""><i>098</i>.56<i>88888</i></a></td>
                <td><span class=""text-price"">1.888.000.000₫</span></td>
              </tr>
              <tr>
                <td><span class=""sott"">2</span></td>
                <td class=""simso""><a href=""/0981688888"" title=""SIM 0981688888 - viettel""><i>098</i>.16.<i>88888</i></a></td>
                <td><span class=""text-price"">1.840.342.000₫</span></td>
              </tr>
            </table>";

        var listings = GeminiExternalSimMarketSearchService.ParseSimThangLongListings(sampleHtml);
        listings.Should().HaveCount(2);
        listings[0].Phone.Should().Be("0985688888");
        listings[0].Price.Should().Be(1_888_000_000m);
        listings[1].Phone.Should().Be("0981688888");
        listings[1].Price.Should().Be(1_840_342_000m);
    }

    [Fact]
    public void SearXngJsonParser_ShouldExtractItemsAndVietnamesePrices()
    {
        const string searxJson = @"{
            ""query"": ""giá sim lục quý 888888"",
            ""results"": [
                {
                    ""title"": ""SIM lục quý 8 giá tốt"",
                    ""url"": ""https://sim24h.vn/sim-so-dep/luc-quy/888888"",
                    ""content"": ""SIM lục quý 8 dao động từ 40.000.000 đến hơn 3.000.000.000 VNĐ tại Việt Nam."",
                    ""engine"": ""duckduckgo""
                },
                {
                    ""title"": ""SIM lục quý 8 giá tốt trùng URL"",
                    ""url"": ""https://sim24h.vn/sim-so-dep/luc-quy/888888"",
                    ""content"": ""Bản sao trùng URL cần bỏ qua"",
                    ""engine"": ""bing""
                }
            ]
        }";

        var items = GeminiExternalSimMarketSearchService.ParseSearXngJsonResponse(searxJson, 5);
        items.Should().HaveCount(1);
        items[0].Engine.Should().Be("duckduckgo");

        var prices = GeminiExternalSimMarketSearchService.ExtractVietnamesePrices(items[0].Content);
        prices.Should().Contain(new[] { 40_000_000m, 3_000_000_000m });
    }

    [Fact]
    public async Task SimValuationJobCoordinator_ShouldStreamSseStagesAndDispatchCompletionNotification()
    {
        var userId = Guid.NewGuid();
        var cacheMock = new Mock<IAiCacheService>();
        var notifMock = new Mock<INotificationService>();
        var mediatorMock = new Mock<IMediator>();

        var services = new ServiceCollection();
        services.AddScoped<ISimValuationProgressSink, ScopedSimValuationProgressSink>();
        services.AddScoped(_ => cacheMock.Object);
        services.AddScoped(_ => notifMock.Object);
        services.AddScoped(sp =>
        {
            var sink = sp.GetRequiredService<ISimValuationProgressSink>();
            mediatorMock
                .Setup(m => m.Send(It.IsAny<EvaluateSimPriceCommand>(), It.IsAny<CancellationToken>()))
                .Returns(async (EvaluateSimPriceCommand cmd, CancellationToken ct) =>
                {
                    await sink.ReportAsync(new SimValuationProgressEvent { Stage = "EXTRACT", Step = 1, Message = "Bước 1" }, ct);
                    await sink.ReportAsync(new SimValuationProgressEvent { Stage = "MATH", Step = 2, Message = "Bước 2" }, ct);
                    return new SimValuationResponseDto
                    {
                        ValuationId = Guid.NewGuid(),
                        PhoneNumber = cmd.PhoneNumber ?? "0988888888",
                        FormattedNumber = "09.88888888",
                        SelectedRhythmValue = "2.8",
                        SuggestedPrice = 38_853_000_000m,
                        BaselinePrice = 38_853_000_000m
                    };
                });
            return mediatorMock.Object;
        });

        using var provider = services.BuildServiceProvider();
        var coordinator = new SimValuationJobCoordinator(
            provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new SimValuationOptions()),
            NullLogger<SimValuationJobCoordinator>.Instance);

        var started = await coordinator.StartJobAsync(null, "0988888888", userId);
        started.Status.Should().Be("PROCESSING");

        var events = new List<SimValuationProgressEvent>();
        await foreach (var ev in coordinator.StreamJobEventsAsync(started.JobId))
        {
            events.Add(ev);
        }

        events.Select(e => e.EventType).Should().Contain(new[] { "job", "stage", "completed" });
        events.Last().Result.Should().NotBeNull();
        events.Last().Result!.JobId.Should().Be(started.JobId);

        var finalStatus = await coordinator.GetJobStatusAsync(started.JobId);
        finalStatus.Should().NotBeNull();
        finalStatus!.Status.Should().Be("COMPLETED");

        notifMock.Verify(n => n.SendNotificationAsync(
            userId,
            NotificationType.SIM_VALUATION_COMPLETED,
            It.Is<string>(t => t.Contains("09.88888888")),
            It.IsAny<string>(),
            It.Is<string?>(url => url != null && url.Contains(started.JobId.ToString())),
            "SimValuation",
            It.IsAny<Guid?>(),
            It.IsAny<object?>(),
            false,
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
