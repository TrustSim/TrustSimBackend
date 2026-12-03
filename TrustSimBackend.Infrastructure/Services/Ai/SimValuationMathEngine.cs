using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Infrastructure.Services.Ai;

/// <summary>
/// Mô hình toán học Power-Exponential tính giá cơ sở SIM dựa trên <c>ValuationMultiplier</c>
/// và trọng số tổ hợp tách được từ nhịp tối ưu (0% gán cứng giá sàn/trần theo mã danh mục) - Tầng 2.
/// </summary>
public class SimValuationMathEngine : ISimValuationMathEngine
{
    private readonly SimValuationOptions _options;
    private readonly ILogger<SimValuationMathEngine> _logger;

    public SimValuationMathEngine(
        IOptions<SimValuationOptions>? options = null,
        ILogger<SimValuationMathEngine>? logger = null)
    {
        _options = options?.Value ?? new SimValuationOptions();
        _logger = logger ?? NullLogger<SimValuationMathEngine>.Instance;
    }

    public SimMathValuationResult CalculateBaselinePrice(SimExtractedFeatures features)
    {
        decimal p0 = _options.StandardBasePrice > 0 ? _options.StandardBasePrice : 200_000m;
        float prefixFactor = features.PrefixReputationScore > 0 ? features.PrefixReputationScore : 1.0f;
        float rhythmFactor = features.RhythmBaseFactor > 0 ? features.RhythmBaseFactor : 1.0f;

        // 1. Tổng điểm tổ hợp: S_combo = sum((ValuationMultiplier - 1) * ScoreContribution)
        double comboScore = 0.0;
        var contributingParts = new List<string>();
        foreach (var cat in features.DetectedCategories)
        {
            if (cat.Multiplier > 1.0f && cat.ScoreContribution > 0f)
            {
                double contrib = (cat.Multiplier - 1.0) * cat.ScoreContribution;
                comboScore += contrib;
                contributingParts.Add($"{cat.CategoryCode}[({cat.Multiplier:0.##}-1)×{cat.ScoreContribution:0.##}={contrib:0.##}]");
            }
        }

        // 2. Mô hình Power-Exponential: CategoryFactor = (1 + S)^alpha * exp(beta * S)
        double alpha = _options.CategoryPowerAlpha > 0 ? _options.CategoryPowerAlpha : 2.45;
        double beta = _options.CategoryExponentialBeta >= 0 ? _options.CategoryExponentialBeta : 0.19;
        double categoryFactorDouble = Math.Pow(1.0 + comboScore, alpha) * Math.Exp(beta * comboScore);
        float categoryFactor = (float)categoryFactorDouble;

        // 3. Hệ số phẩm chất chữ số & phong thủy (tổng nút + đuôi vượng khí + chiết khấu 49/53)
        float digitFactor = features.DigitQualityFactor > 0 ? features.DigitQualityFactor : 1.0f;
        int clampedPoints = Math.Clamp(features.TotalPoints, 1, 10);
        float pointsFactor = 1.0f + _options.TotalPointsMaxAdjustment * ((clampedPoints - 5f) / 5f);

        float fengShuiFactor = digitFactor * pointsFactor;
        if (features.HasAvoidNumbers)
        {
            fengShuiFactor *= _options.AvoidNumbersPenaltyFactor;
        }
        if (features.HasLuckyEnd)
        {
            fengShuiFactor *= _options.LuckyEndBonusFactor;
        }

        // 4. Tính giá cơ sở thuần toán học và làm tròn theo bậc thương mại cấu hình
        decimal rawPrice = p0
                           * (decimal)prefixFactor
                           * (decimal)rhythmFactor
                           * (decimal)categoryFactorDouble
                           * (decimal)fengShuiFactor;

        decimal roundedPrice = RoundToConfiguredCommercialPrice(rawPrice);

        string comboDetail = contributingParts.Count > 0
            ? string.Join(" + ", contributingParts)
            : "0 (SIM phổ thông)";

        var formulaExplanation =
            $"S_combo = {comboDetail} = {comboScore:F2} => CategoryFactor = (1+{comboScore:F2})^{alpha:0.##}×e^({beta:0.##}×{comboScore:F2}) = {categoryFactor:F2}; " +
            $"P_base = {p0:N0} đ × {prefixFactor:F2} (Đầu {features.Prefix}) × {rhythmFactor:F2} (Nhịp {features.SelectedRhythmValue}) × {categoryFactor:F2} (Tổ hợp) × {fengShuiFactor:F2} (Chữ số & Phong thủy) = {rawPrice:N0} đ ≈ {roundedPrice:N0} đ";

        _logger.LogInformation(
            "[SIM-VALUATION][2/5 MATH] Phone={Phone} | P0={P0:N0} | Prefix={Prefix:F2} | Rhythm={Rhythm:F2} | S_combo={Combo:F2} -> CatFactor={Cat:F2} | Digit={Digit:F2} | FengShui={FengShui:F2} | Raw={Raw:N0} -> Baseline={Baseline:N0} VNĐ",
            features.CleanPhoneNumber, p0, prefixFactor, rhythmFactor, comboScore, categoryFactor, digitFactor, fengShuiFactor, rawPrice, roundedPrice);

        return new SimMathValuationResult
        {
            BaselinePrice = roundedPrice,
            BasePriceStandard = p0,
            PrefixFactor = prefixFactor,
            RhythmFactor = rhythmFactor,
            ComboScore = (float)Math.Round(comboScore, 4),
            CategoryFactor = (float)Math.Round(categoryFactor, 4),
            DigitQualityFactor = (float)Math.Round(digitFactor, 4),
            FengShuiFactor = (float)Math.Round(fengShuiFactor, 4),
            FormulaExplanation = formulaExplanation
        };
    }

    private decimal RoundToConfiguredCommercialPrice(decimal price)
    {
        if (price <= 0m)
        {
            return 0m;
        }

        var tiers = _options.RoundingTiers;
        if (tiers != null && tiers.Count > 0)
        {
            foreach (var tier in tiers)
            {
                if (!tier.MaxPriceExclusive.HasValue || price < tier.MaxPriceExclusive.Value)
                {
                    decimal step = tier.RoundStep > 0 ? tier.RoundStep : 10_000m;
                    return Math.Round(price / step, MidpointRounding.AwayFromZero) * step;
                }
            }
        }

        return Math.Round(price / 10_000m, MidpointRounding.AwayFromZero) * 10_000m;
    }
}
