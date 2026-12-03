using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using MediatR;
using Microsoft.Extensions.Logging;
using TrustSimBackend.Application.Common.Exceptions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Application.Features.Ai.DTOs.Requests;
using TrustSimBackend.Application.Features.Ai.DTOs.Responses;
using TrustSimBackend.Application.Features.Ai.Helpers;
using TrustSimBackend.Domain.Entities.Ai;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Repositories;

namespace TrustSimBackend.Application.Features.Ai.Commands;

public class EvaluateSimPriceCommandHandler : IRequestHandler<EvaluateSimPriceCommand, SimValuationResponseDto>
{
    private readonly ISimFeatureExtractor _featureExtractor;
    private readonly ISimValuationMathEngine _mathEngine;
    private readonly IRagRetrievalService _ragService;
    private readonly ISemanticKernelAgentService _agentService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ILogger<EvaluateSimPriceCommandHandler> _logger;
    private readonly IExternalSimMarketSearchService? _marketSearchService;
    private readonly ISimValuationProgressSink? _progressSink;

    public EvaluateSimPriceCommandHandler(
        ISimFeatureExtractor featureExtractor,
        ISimValuationMathEngine mathEngine,
        IRagRetrievalService ragService,
        ISemanticKernelAgentService agentService,
        IUnitOfWork unitOfWork,
        ILogger<EvaluateSimPriceCommandHandler> logger,
        IExternalSimMarketSearchService? marketSearchService = null,
        ISimValuationProgressSink? progressSink = null)
    {
        _featureExtractor = featureExtractor;
        _mathEngine = mathEngine;
        _ragService = ragService;
        _agentService = agentService;
        _unitOfWork = unitOfWork;
        _logger = logger;
        _marketSearchService = marketSearchService;
        _progressSink = progressSink;
    }

    public async Task<SimValuationResponseDto> Handle(EvaluateSimPriceCommand request, CancellationToken cancellationToken)
    {
        var totalSw = Stopwatch.StartNew();
        SimNumber? simNumber = null;
        string targetPhoneNumber;
        string? carrierName = null;
        float prefixScore = 1.0f;

        if (request.SimNumberId.HasValue && request.SimNumberId.Value != Guid.Empty)
        {
            simNumber = await _unitOfWork.SimNumbers.GetByIdAsync(request.SimNumberId.Value, cancellationToken);
            if (simNumber == null)
            {
                throw new NotFoundException($"Không tìm thấy số SIM với ID {request.SimNumberId.Value}");
            }

            targetPhoneNumber = simNumber.PhoneNumber;
            carrierName = simNumber.PhonePrefix?.SimCarrier?.CarrierName;
            prefixScore = simNumber.PhonePrefix?.PrefixReputationScore ?? 1.0f;
        }
        else if (!string.IsNullOrWhiteSpace(request.PhoneNumber))
        {
            targetPhoneNumber = request.PhoneNumber.Trim();
            var normalizedDigits = Regex.Replace(targetPhoneNumber, @"[^\d]", "");
            if (!normalizedDigits.StartsWith("0", StringComparison.Ordinal) && normalizedDigits.Length == 9)
            {
                normalizedDigits = "0" + normalizedDigits;
            }

            // Nếu số SIM đã có trong kho hệ thống, tự động liên kết để đồng bộ nhịp & tổ hợp tối ưu
            if (normalizedDigits.Length == 10)
            {
                simNumber = await _unitOfWork.SimNumbers.GetByPhoneNumberAsync(normalizedDigits, cancellationToken);
                if (simNumber != null)
                {
                    carrierName = simNumber.PhonePrefix?.SimCarrier?.CarrierName;
                    prefixScore = simNumber.PhonePrefix?.PrefixReputationScore ?? 1.0f;
                }
            }
        }
        else
        {
            throw new BadRequestException("Vui lòng cung cấp simNumberId hoặc chuỗi số điện thoại phoneNumber để định giá.");
        }

        _logger.LogInformation(
            "==================== [SIM-VALUATION] BẮT ĐẦU ĐỊNH GIÁ SIM {Phone} (InInventory={InDb}) ====================",
            targetPhoneNumber, simNumber != null);

        // ─── GIAI ĐOẠN 1: Khảo sát đa nhịp số & chọn tổ hợp tối ưu từ DB ───
        var features = _featureExtractor.ExtractFeatures(targetPhoneNumber, carrierName, prefixScore);
        await ReportProgressAsync(
            stage: "EXTRACT",
            step: 1,
            message: $"Đã bóc tách nhịp tối ưu {features.SelectedRhythmValue} ({features.FormattedNumber}) • {features.DetectedCategories.Count} tổ hợp",
            partialData: new
            {
                phoneNumber = features.CleanPhoneNumber,
                formattedNumber = features.FormattedNumber,
                prefixGroup = features.PrefixGroup,
                middleGroup = features.MiddleGroup,
                tailGroup = features.TailGroup,
                totalPoints = features.TotalPoints,
                selectedRhythmValue = features.SelectedRhythmValue,
                detectedRhythmName = features.DetectedRhythmName,
                detectedCategories = features.DetectedCategories.Select(c => $"{c.CategoryName} ({c.CategoryCode})").ToList()
            },
            cancellationToken);

        // ─── GIAI ĐOẠN 2: Tính giá cơ sở toán học Power-Exponential ───
        var mathResult = _mathEngine.CalculateBaselinePrice(features);
        await ReportProgressAsync(
            stage: "MATH",
            step: 2,
            message: $"Đã tính giá cơ sở toán học Power-Exponential: {mathResult.BaselinePrice:N0} VNĐ",
            partialData: new
            {
                baselinePrice = mathResult.BaselinePrice,
                formulaExplanation = mathResult.FormulaExplanation
            },
            cancellationToken);

        // ─── GIAI ĐOẠN 3A & 3B (SONG SONG): Học tri thức RAG DB + Tham khảo giá thị trường Internet ───
        await ReportProgressAsync(
            stage: "KNOWLEDGE_AND_MARKET",
            step: 3,
            message: "Đang truy vấn tri thức RAG DB và khảo sát giá thị trường Internet (SearXNG)...",
            cancellationToken: cancellationToken);

        var ragTask = RetrieveRagKnowledgeWithLoggingAsync(features, cancellationToken);
        var webMarketTask = _marketSearchService != null
            ? _marketSearchService.SearchMarketPricesAsync(features, mathResult, cancellationToken)
            : Task.FromResult(ExternalMarketReferenceResult.Empty);

        await Task.WhenAll(ragTask, webMarketTask);
        var ragChunks = await ragTask;
        var externalMarket = await webMarketTask;

        // ─── GIAI ĐOẠN 4: AI Tổng hợp 3 trụ cột (BaselinePrice + RAG DB + Internet Market) ───
        await ReportProgressAsync(
            stage: "AI_SYNTHESIS",
            step: 4,
            message: $"AI đang tổng hợp {ragChunks.Count} tài liệu RAG & {externalMarket.Sources.Count} nguồn Internet...",
            partialData: new
            {
                referencedDocuments = ragChunks.Select(c => c.DocumentName).Distinct().ToList(),
                externalMarketEngine = externalMarket.SourceEngine,
                externalMarketSourcesCount = externalMarket.Sources.Count,
                externalMarketMinPrice = externalMarket.ReferenceMinPrice,
                externalMarketMaxPrice = externalMarket.ReferenceMaxPrice
            },
            cancellationToken);

        var llmResult = await _agentService.GenerateValuationReasoningAsync(
            features,
            mathResult,
            ragChunks,
            cancellationToken,
            externalMarket);

        // ─── GIAI ĐOẠN 5: Gán nhịp & tổ hợp tối ưu cho SimNumber + Lưu lịch sử SimValuation ───
        var referencedChunkIdsJson = ragChunks.Count > 0
            ? JsonSerializer.Serialize(ragChunks.Select(c => c.ChunkId).ToList())
            : null;

        var valuation = new SimValuation
        {
            SimNumberId = simNumber?.Id ?? Guid.Empty,
            UserAccountId = request.CurrentUserId,
            SuggestedPrice = llmResult.SuggestedPrice > 0 ? llmResult.SuggestedPrice : mathResult.BaselinePrice,
            MinPrice = llmResult.MinPrice > 0 ? llmResult.MinPrice : Math.Round(mathResult.BaselinePrice * 0.85m),
            MaxPrice = llmResult.MaxPrice > 0 ? llmResult.MaxPrice : Math.Round(mathResult.BaselinePrice * 1.25m),
            ConfidenceScore = llmResult.ConfidenceScore,
            BaselinePrice = mathResult.BaselinePrice,
            MarketMultiplier = llmResult.MarketMultiplier,
            ValuationReasoning = llmResult.ValuationReasoning,
            FengShuiAnalysis = llmResult.FengShuiSummary,
            ReferencedChunkIds = referencedChunkIdsJson,
            AiModelName = !string.IsNullOrWhiteSpace(llmResult.ModelUsed)
                ? llmResult.ModelUsed
                : (string.IsNullOrEmpty(llmResult.EngineSource) ? "SEMANTIC_KERNEL_GEMINI" : llmResult.EngineSource),
            AppliedToSim = false
        };

        if (simNumber != null)
        {
            await SimValuationSyncHelper.SyncOptimalRhythmAndCategoriesAsync(_unitOfWork, simNumber, features, cancellationToken);
            await _unitOfWork.SimValuations.AddAsync(valuation, cancellationToken);
            await _unitOfWork.SaveChangesAsync(cancellationToken);
        }

        totalSw.Stop();
        _logger.LogInformation(
            "==================== [SIM-VALUATION][5/5 DONE] {Formatted} ({Rhythm}) | Baseline={Baseline:N0} -> Suggested={Suggested:N0} VNĐ | Engine={Engine} ({Model}) | Total={TotalMs}ms ====================",
            features.FormattedNumber, features.SelectedRhythmValue,
            valuation.BaselinePrice, valuation.SuggestedPrice,
            llmResult.EngineSource, valuation.AiModelName, totalSw.ElapsedMilliseconds);

        return new SimValuationResponseDto
        {
            ValuationId = valuation.Id,
            SimNumberId = simNumber?.Id,
            PhoneNumber = features.CleanPhoneNumber,
            FormattedNumber = features.FormattedNumber,
            SuggestedPrice = valuation.SuggestedPrice,
            MinPrice = valuation.MinPrice,
            MaxPrice = valuation.MaxPrice,
            TotalPoints = features.TotalPoints > 0 ? features.TotalPoints : llmResult.TotalPoints,
            PrefixGroup = features.PrefixGroup,
            MiddleGroup = features.MiddleGroup,
            TailGroup = features.TailGroup,
            ConfidenceScore = valuation.ConfidenceScore,
            BaselinePrice = valuation.BaselinePrice,
            MarketMultiplier = valuation.MarketMultiplier,
            SelectedRhythmValue = features.SelectedRhythmValue,
            DetectedRhythmName = features.DetectedRhythmName,
            DetectedRhythmCode = features.DetectedRhythmCode,
            DetectedCategories = features.DetectedCategories.Select(c => $"{c.CategoryName} ({c.CategoryCode})").ToList(),
            ValuationReasoning = valuation.ValuationReasoning,
            FengShuiAnalysis = valuation.FengShuiAnalysis,
            AlternativeRhythmsComparison = features.AlternativeRhythmsComparison,
            ReferencedDocuments = ragChunks.Select(c => c.DocumentName).Distinct().ToList(),
            ExternalMarketSummary = externalMarket.Found ? externalMarket.MarketSummary : null,
            ExternalMarketSources = externalMarket.Sources,
            AiModelName = valuation.AiModelName,
            EngineSource = llmResult.EngineSource,
            ExecutionTimeMs = totalSw.ElapsedMilliseconds,
            AppliedToSim = valuation.AppliedToSim,
            CreatedDate = valuation.CreatedDate
        };
    }

    private async Task<IReadOnlyList<DocumentChunkSearchResult>> RetrieveRagKnowledgeWithLoggingAsync(
        SimExtractedFeatures features,
        CancellationToken cancellationToken)
    {
        var ragSw = Stopwatch.StartNew();
        var catNames = features.DetectedCategories.Count > 0
            ? string.Join(", ", features.DetectedCategories.Select(c => c.CategoryName))
            : "SIM phổ thông";
        var fengShuiHint = features.HasAvoidNumbers ? "chiết khấu số kỵ 49 53" : (features.HasLuckyEnd ? "đuôi tài lộc vượng khí" : $"tổng nút {features.TotalPoints}");
        var ragQuery = $"Tri thức định giá {catNames} nhà mạng {features.CarrierName} đầu số {features.Prefix} thế nhịp {features.DetectedRhythmName} ({features.SelectedRhythmValue}) {fengShuiHint}";

        try
        {
            var chunks = await _ragService.RetrieveRelevantChunksAsync(ragQuery, topK: 4, minSimilarity: 0.32, cancellationToken);
            ragSw.Stop();

            if (chunks.Count > 0)
            {
                _logger.LogInformation(
                    "[SIM-VALUATION][3A/5 RAG-DB] Tìm thấy {Count} đoạn tri thức RAG ({Elapsed}ms) | Docs=[{Docs}]",
                    chunks.Count, ragSw.ElapsedMilliseconds,
                    string.Join(", ", chunks.Select(c => $"{c.DocumentName}({c.Similarity:P0})")));
            }
            else
            {
                _logger.LogWarning(
                    "[SIM-VALUATION][3A/5 RAG-DB] Không tìm thấy đoạn RAG nào vượt ngưỡng 0.32 ({Elapsed}ms) cho Query='{Query}'. Kiểm tra xem bảng document_chunks đã được ingest hay chưa.",
                    ragSw.ElapsedMilliseconds, ragQuery);
            }

            return chunks;
        }
        catch (Exception ex)
        {
            ragSw.Stop();
            _logger.LogError(
                ex,
                "[SIM-VALUATION][3A/5 RAG-DB][ERROR] Lỗi khi truy vấn tri thức RAG DB ({Elapsed}ms): {Msg}",
                ragSw.ElapsedMilliseconds, ex.Message);
            return Array.Empty<DocumentChunkSearchResult>();
        }
    }

    private Task ReportProgressAsync(
        string stage,
        int step,
        string message,
        object? partialData = null,
        CancellationToken cancellationToken = default)
    {
        if (_progressSink == null)
        {
            return Task.CompletedTask;
        }

        return _progressSink.ReportAsync(new SimValuationProgressEvent
        {
            EventType = "stage",
            Stage = stage,
            Step = step,
            TotalSteps = 5,
            Message = message,
            TimestampUtc = DateTime.UtcNow,
            PartialData = partialData
        }, cancellationToken);
    }
}
