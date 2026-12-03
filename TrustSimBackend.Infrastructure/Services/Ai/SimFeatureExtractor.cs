using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TrustSimBackend.Application.Common.Helpers;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Application.Common.Models;
using TrustSimBackend.Domain.Entities.Sim;
using TrustSimBackend.Domain.Enums;
using TrustSimBackend.Infrastructure.Persistence;

namespace TrustSimBackend.Infrastructure.Services.Ai;

/// <summary>
/// Dịch vụ bóc tách đặc trưng số học, khảo sát đa nhịp số (<c>format_rhythms</c>) và tối ưu hóa tổ hợp
/// (<c>sim_categories</c>) động 100% từ biểu thức <c>PatternRegex</c> &amp; <c>ValuationMultiplier</c> trong DB - Tầng 1.
/// </summary>
public class SimFeatureExtractor : ISimFeatureExtractor
{
    private readonly TrustSimDbContext _context;
    private readonly SimValuationOptions _options;
    private readonly ILogger<SimFeatureExtractor> _logger;

    private static readonly ConcurrentDictionary<string, Regex> _compiledRegexCache = new(StringComparer.Ordinal);
    private static long _lastObservedCatalogVersion = 1;

    public SimFeatureExtractor(
        TrustSimDbContext context,
        IOptions<SimValuationOptions>? options = null,
        ILogger<SimFeatureExtractor>? logger = null)
    {
        _context = context;
        _options = options?.Value ?? new SimValuationOptions();
        _logger = logger ?? NullLogger<SimFeatureExtractor>.Instance;
    }

    private sealed record CadenceTemplate(
        string RhythmValue,
        string RhythmCode,
        string RhythmName,
        int[] Partitions,
        float BaseFactor);

    private sealed record CompiledCategoryRule(
        string CategoryCode,
        string CategoryName,
        string Description,
        float Multiplier,
        SimCategoryMatchScope MatchScope,
        Regex? CompiledRegex);

    private sealed class BlockCandidateMatch
    {
        public CompiledCategoryRule Rule { get; init; } = null!;
        public float Weight { get; init; }
        public int MatchedPostPrefixDigits { get; init; }
        public string MatchedSegment { get; init; } = string.Empty;
        public double Contribution => (Rule.Multiplier - 1.0) * Weight;
    }

    private sealed class CadenceEvaluationResult
    {
        public CadenceTemplate Template { get; init; } = null!;
        public string FormattedNumber { get; init; } = string.Empty;
        public List<SimCategoryFeature> Categories { get; init; } = new();
        public float EffectiveRhythmFactor { get; init; } = 1.0f;
        public float CoherenceRatio { get; init; }
        public float DigitQualityFactor { get; init; } = 1.0f;
        public double ComboScore { get; init; }
        public double TotalValuationIndex { get; init; }
    }

    public SimExtractedFeatures ExtractFeatures(string phoneNumber, string? carrierName = null, float prefixScore = 1.0f)
    {
        var raw = phoneNumber ?? string.Empty;
        var clean = Regex.Replace(raw, @"[^\d]", "");

        if (!clean.StartsWith("0", StringComparison.Ordinal) && clean.Length == 9)
        {
            clean = "0" + clean;
        }

        string prefixSource = "CALLER";
        string resolvedPrefix = clean.Length >= 3 ? clean.Substring(0, 3) : clean;
        string resolvedCarrier = carrierName ?? string.Empty;
        float resolvedPrefixScore = prefixScore;

        if (clean.Length >= 3 && (string.IsNullOrWhiteSpace(resolvedCarrier) || prefixScore <= 1.0f))
        {
            var (dbPrefix, dbCarrier, dbScore, fromDb) = ResolvePrefixAndCarrier(clean);
            resolvedPrefix = dbPrefix;
            if (string.IsNullOrWhiteSpace(resolvedCarrier))
            {
                resolvedCarrier = dbCarrier;
            }
            if (prefixScore <= 1.0f)
            {
                resolvedPrefixScore = dbScore;
                prefixSource = fromDb ? "DB" : "FALLBACK";
            }
        }

        if (string.IsNullOrWhiteSpace(resolvedCarrier))
        {
            resolvedCarrier = "Viễn thông Việt Nam";
        }

        var result = new SimExtractedFeatures
        {
            RawPhoneNumber = raw,
            CleanPhoneNumber = clean,
            Prefix = resolvedPrefix,
            CarrierName = resolvedCarrier,
            PrefixReputationScore = resolvedPrefixScore
        };

        if (clean.Length == 10)
        {
            result.PrefixGroup = $"{clean.Substring(0, 3)} ({result.CarrierName})";
            result.MiddleGroup = clean.Substring(3, 3);
            result.TailGroup = clean.Substring(6, 4);

            int sumDigits = clean.Sum(c => c - '0');
            int pts = sumDigits % 10;
            result.TotalPoints = pts == 0 ? 10 : pts;
        }

        var categoryRules = LoadCompiledCategoryRules();
        EvaluateMultiRhythmCadence(clean, categoryRules, result, prefixSource);
        ExtractFengShuiModifiers(clean, result);

        return result;
    }

    private void EvaluateMultiRhythmCadence(
        string clean,
        IReadOnlyList<CompiledCategoryRule> categoryRules,
        SimExtractedFeatures result,
        string prefixSource)
    {
        var fallbackRule = categoryRules.FirstOrDefault(r => r.MatchScope == SimCategoryMatchScope.FALLBACK_DEFAULT)
                           ?? new CompiledCategoryRule("SIM_THUONG", "SIM Phổ thông", "Số điện thoại thông thường", 1.0f, SimCategoryMatchScope.FALLBACK_DEFAULT, null);

        if (clean.Length != 10)
        {
            result.FormattedNumber = clean;
            result.SelectedRhythmValue = "3.3.4";
            result.DetectedRhythmCode = "3_3_4";
            result.DetectedRhythmName = "Nhịp chuẩn viễn thông";
            result.RhythmBaseFactor = 1.0f;
            result.DigitQualityFactor = 1.0f;
            result.DetectedCategories = new List<SimCategoryFeature>
            {
                new()
                {
                    CategoryCode = fallbackRule.CategoryCode,
                    CategoryName = fallbackRule.CategoryName,
                    Multiplier = fallbackRule.Multiplier,
                    ScoreContribution = 1.0f,
                    Description = fallbackRule.Description
                }
            };
            return;
        }

        var templates = LoadCadenceTemplates();
        var allEvaluations = new List<CadenceEvaluationResult>(templates.Count);
        CadenceEvaluationResult? default334Evaluation = null;

        foreach (var template in templates)
        {
            var eval = EvaluateCadenceTemplate(clean, template, categoryRules, fallbackRule);
            allEvaluations.Add(eval);
            if (template.RhythmValue == "3.3.4")
            {
                default334Evaluation = eval;
            }
        }

        var ranked = allEvaluations
            .OrderByDescending(e => Math.Round(e.TotalValuationIndex, 6))
            .ThenByDescending(e => Math.Round(e.CoherenceRatio, 4))
            .ThenByDescending(e => e.Template.RhythmValue == "3.3.4" ? 1 : 0)
            .ToList();

        var chosen = ranked.First();

        result.FormattedNumber = chosen.FormattedNumber;
        result.SelectedRhythmValue = chosen.Template.RhythmValue;
        result.DetectedRhythmCode = chosen.Template.RhythmCode;
        result.DetectedRhythmName = chosen.Template.RhythmName;
        result.RhythmBaseFactor = chosen.EffectiveRhythmFactor;
        result.DigitQualityFactor = chosen.DigitQualityFactor;
        result.DetectedCategories = chosen.Categories;

        var nonDefaultCats = chosen.Categories
            .Where(c => c.CategoryCode != fallbackRule.CategoryCode)
            .ToList();

        if (chosen.Template.RhythmValue != "3.3.4" && default334Evaluation != null && nonDefaultCats.Count > 0)
        {
            var sb = new StringBuilder();
            sb.Append($"Khi tách theo nhịp tối ưu **{chosen.FormattedNumber}** ({chosen.Template.RhythmName}), dãy số bộc lộ trọn vẹn các tổ hợp giá trị cao: ");
            sb.Append($"{string.Join(", ", nonDefaultCats.Select(c => $"{c.CategoryName} (x{c.Multiplier:0.##})"))} ");
            sb.Append($"(điểm tổ hợp S={chosen.ComboScore:F2}, hệ số nhịp hiệu dụng={chosen.EffectiveRhythmFactor:F2}). ");
            sb.Append($"So với nhịp mặc định `{default334Evaluation.FormattedNumber}` (3.3.4, S={default334Evaluation.ComboScore:F2}), phương án `{chosen.Template.RhythmValue}` tối đa hóa giá trị định giá của SIM.");
            result.AlternativeRhythmsComparison = sb.ToString();
        }
        else
        {
            result.AlternativeRhythmsComparison = $"Số SIM đạt cấu trúc tối ưu theo nhịp chuẩn `{chosen.FormattedNumber}` (3.3.4), các cụm số cân đối, dễ đọc và dễ ghi nhớ.";
        }

        var topSummary = string.Join(" | ", ranked.Take(3).Select(r =>
            $"{r.Template.RhythmValue}->{r.FormattedNumber}(V={r.TotalValuationIndex:F2}, S={r.ComboScore:F2}, R={r.EffectiveRhythmFactor:F2})"));
        var catSummary = string.Join(", ", chosen.Categories.Select(c =>
            $"{c.CategoryCode}(M={c.Multiplier:0.##}, w={c.ScoreContribution:F2})"));

        _logger.LogInformation(
            "[SIM-VALUATION][1/5 EXTRACT] Phone={Phone} | Carrier={Carrier} | Prefix={Prefix}(Score={PrefixScore:F2}, Src={Src}) | Winner={Winner} ({Formatted}) | Categories=[{Categories}] | Top3=[{Top3}]",
            clean, result.CarrierName, result.Prefix, result.PrefixReputationScore, prefixSource,
            result.SelectedRhythmValue, result.FormattedNumber, catSummary, topSummary);
    }

    private CadenceEvaluationResult EvaluateCadenceTemplate(
        string clean,
        CadenceTemplate template,
        IReadOnlyList<CompiledCategoryRule> categoryRules,
        CompiledCategoryRule fallbackRule)
    {
        var blocks = SplitIntoBlocks(clean, template.Partitions);
        var formatted = string.Join(".", blocks);

        int prefixDigitsConsumed = Math.Min(3, blocks[0].Length);
        int totalPostPrefixDigits = Math.Max(1, clean.Length - prefixDigitsConsumed);

        // 1. Khảo sát phạm vi FORMATTED_CADENCE (tổ hợp liên cụm toàn dãy như Đại Taxi 09.86.86.86.86)
        BlockCandidateMatch? bestCadenceWideMatch = null;
        foreach (var rule in categoryRules)
        {
            if (rule.MatchScope != SimCategoryMatchScope.FORMATTED_CADENCE || rule.CompiledRegex == null)
            {
                continue;
            }

            if (SafeIsMatch(rule.CompiledRegex, formatted))
            {
                var candidate = new BlockCandidateMatch
                {
                    Rule = rule,
                    Weight = _options.TailBlockWeight,
                    MatchedPostPrefixDigits = totalPostPrefixDigits,
                    MatchedSegment = clean.Substring(2)
                };
                if (bestCadenceWideMatch == null || candidate.Contribution > bestCadenceWideMatch.Contribution)
                {
                    bestCadenceWideMatch = candidate;
                }
            }
        }

        // 2. Khảo sát từng cụm rời nhau B_0 .. B_{m-1} (Disjoint Block Assignment: mỗi cụm chỉ giữ TỐI ĐA 1 danh mục điểm cao nhất)
        var disjointBlockMatches = new List<BlockCandidateMatch>();
        int matchedPostPrefixDigits = 0;
        bool tailBlockMatched = false;

        for (int i = 0; i < blocks.Length; i++)
        {
            string block = blocks[i];
            bool isHead = i == 0;
            bool isTail = i == blocks.Length - 1;

            // Cụm đầu <= 3 chữ số thuần túy là đầu số nhà mạng (đã tính vào PrefixReputationScore)
            if (isHead && block.Length <= 3)
            {
                continue;
            }

            // Khi nhịp mở đầu chỉ lấy 2 chữ số (VD 08.xx, 03.xx, 09.xx) và block kế tiếp dài đúng 2 chữ số,
            // chữ số đầu tiên của block này thực chất thuộc đầu số nhà mạng 3 chữ số (089, 033, 088, 096).
            // Không cắt rời cặp 2 số cắt ngang đầu mạng (các mẫu 4 số như 0968 hay liên cụm FORMATTED_CADENCE 09.86.86.86.86 vẫn giữ nguyên).
            if (i == 1 && blocks[0].Length == 2 && block.Length == 2)
            {
                continue;
            }

            float posWeight = isTail
                ? _options.TailBlockWeight
                : (isHead ? _options.HeadBlockWeight : _options.MiddleBlockWeight);

            BlockCandidateMatch? bestForThisBlock = FindBestCategoryForBlock(block, isHead, isTail, posWeight, categoryRules);

            // Nếu cụm đầu dài >= 4 (VD: "0968" trong 4.4.2), kiểm tra thêm hậu tố sau 2 chữ số đầu mạng ("68")
            if (isHead && block.Length >= 4)
            {
                string postTrunkSubBlock = block.Substring(2);
                var subCandidate = FindBestCategoryForBlock(postTrunkSubBlock, isHead: false, isTail: false, posWeight, categoryRules);
                if (subCandidate != null && (bestForThisBlock == null || subCandidate.Contribution > bestForThisBlock.Contribution))
                {
                    bestForThisBlock = subCandidate;
                }
            }

            if (bestForThisBlock != null)
            {
                disjointBlockMatches.Add(bestForThisBlock);
                matchedPostPrefixDigits += bestForThisBlock.MatchedPostPrefixDigits;
                if (isTail)
                {
                    tailBlockMatched = true;
                }
            }
        }

        // 3. Đối chiếu phương án Liên cụm (FORMATTED_CADENCE) vs Tổng các cụm rời (không cộng chồng cả hai)
        var mergedBlockCategories = MergeDisjointBlockMatches(disjointBlockMatches, out double disjointComboScore, out string dominantSegment);
        List<SimCategoryFeature> selectedCategories;
        double structuralComboScore;
        int effectiveMatchedDigits;
        string primarySegmentForDigitQuality;
        bool cadenceWideMatched = false;

        if (bestCadenceWideMatch != null && bestCadenceWideMatch.Contribution >= disjointComboScore)
        {
            cadenceWideMatched = true;
            selectedCategories = new List<SimCategoryFeature>
            {
                new()
                {
                    CategoryCode = bestCadenceWideMatch.Rule.CategoryCode,
                    CategoryName = bestCadenceWideMatch.Rule.CategoryName,
                    Multiplier = bestCadenceWideMatch.Rule.Multiplier,
                    ScoreContribution = (float)Math.Round(bestCadenceWideMatch.Weight, 3),
                    Description = bestCadenceWideMatch.Rule.Description
                }
            };
            structuralComboScore = bestCadenceWideMatch.Contribution;
            effectiveMatchedDigits = bestCadenceWideMatch.MatchedPostPrefixDigits;
            primarySegmentForDigitQuality = bestCadenceWideMatch.MatchedSegment;
        }
        else
        {
            selectedCategories = mergedBlockCategories;
            structuralComboScore = disjointComboScore;
            effectiveMatchedDigits = Math.Min(totalPostPrefixDigits, matchedPostPrefixDigits);
            primarySegmentForDigitQuality = dominantSegment;
        }

        // 4. Cộng các đặc tính phạm vi FULL_NUMBER (VD: KHONG_THAT_BAT, PHONG_THUY) không phụ thuộc nhịp
        double globalComboScore = 0.0;
        foreach (var rule in categoryRules)
        {
            if (rule.MatchScope != SimCategoryMatchScope.FULL_NUMBER || rule.CompiledRegex == null)
            {
                continue;
            }

            if (SafeIsMatch(rule.CompiledRegex, clean) &&
                selectedCategories.All(c => c.CategoryCode != rule.CategoryCode))
            {
                float weight = _options.FullNumberScopeWeight;
                selectedCategories.Add(new SimCategoryFeature
                {
                    CategoryCode = rule.CategoryCode,
                    CategoryName = rule.CategoryName,
                    Multiplier = rule.Multiplier,
                    ScoreContribution = weight,
                    Description = rule.Description
                });
                if (rule.Multiplier > 1.0f)
                {
                    globalComboScore += (rule.Multiplier - 1.0) * weight;
                }
            }
        }

        if (selectedCategories.Count == 0)
        {
            selectedCategories.Add(new SimCategoryFeature
            {
                CategoryCode = fallbackRule.CategoryCode,
                CategoryName = fallbackRule.CategoryName,
                Multiplier = fallbackRule.Multiplier,
                ScoreContribution = 1.0f,
                Description = fallbackRule.Description
            });
        }

        float coherenceRatio = Math.Clamp(effectiveMatchedDigits / (float)totalPostPrefixDigits, 0f, 1f);
        // Nếu nhịp chuyên biệt tự chia nhỏ cụm đuôi (<4 chữ số) mà cụm đuôi lại không khớp danh mục nào,
        // không thưởng thêm hệ số nhịp BasePriceFactor để tránh tách vụn vô nghĩa trên nhịp chuẩn 3.3.4.
        bool unjustifiedTailSplit = !cadenceWideMatched &&
                                    template.RhythmValue != "3.3.4" &&
                                    blocks[^1].Length < 4 &&
                                    !tailBlockMatched;
        float effectiveRhythmFactor = unjustifiedTailSplit
            ? 1.0f
            : 1.0f + (template.BaseFactor - 1.0f) * coherenceRatio;

        double totalComboScore = Math.Max(0.0, structuralComboScore + globalComboScore);
        double categoryFactor = Math.Pow(1.0 + totalComboScore, _options.CategoryPowerAlpha)
                                * Math.Exp(_options.CategoryExponentialBeta * totalComboScore);
        double totalValuationIndex = effectiveRhythmFactor * categoryFactor;

        float digitQualityFactor = EvaluateDigitQualityFactor(primarySegmentForDigitQuality);

        return new CadenceEvaluationResult
        {
            Template = template,
            FormattedNumber = formatted,
            Categories = selectedCategories,
            EffectiveRhythmFactor = (float)Math.Round(effectiveRhythmFactor, 4),
            CoherenceRatio = coherenceRatio,
            DigitQualityFactor = digitQualityFactor,
            ComboScore = totalComboScore,
            TotalValuationIndex = totalValuationIndex
        };
    }

    private BlockCandidateMatch? FindBestCategoryForBlock(
        string segment,
        bool isHead,
        bool isTail,
        float posWeight,
        IReadOnlyList<CompiledCategoryRule> categoryRules)
    {
        BlockCandidateMatch? best = null;
        int postPrefixDigitsInBlock = isHead ? Math.Max(1, segment.Length - 2) : segment.Length;

        foreach (var rule in categoryRules)
        {
            if (rule.CompiledRegex == null)
            {
                continue;
            }

            bool scopeAllowed = rule.MatchScope == SimCategoryMatchScope.ANY_BLOCK
                                || (rule.MatchScope == SimCategoryMatchScope.TAIL_BLOCK && isTail);
            if (!scopeAllowed)
            {
                continue;
            }

            if (!SafeIsMatch(rule.CompiledRegex, segment))
            {
                continue;
            }

            // Nếu mẫu tự đồng dạng cho phép khớp cả đoạn con 4 số (như Sảnh tiến/Sảnh lùi dài 5..8 chữ số),
            // thưởng tỷ lệ độ dài liên tục để chuỗi nguyên khối thắng chuỗi bị cắt vụn
            float spanScale = 1.0f;
            float refLen = _options.ReferenceSequenceLength > 0 ? _options.ReferenceSequenceLength : 4.0f;
            if (rule.MatchScope == SimCategoryMatchScope.ANY_BLOCK && segment.Length > 4)
            {
                string tail4 = segment.Substring(segment.Length - 4);
                if (SafeIsMatch(rule.CompiledRegex, tail4))
                {
                    spanScale = (float)Math.Pow(segment.Length / refLen, 1.15);
                }
            }
            else if (rule.MatchScope == SimCategoryMatchScope.ANY_BLOCK && segment.Length == 3)
            {
                string paddedCheck = segment == "012" ? "0123"
                    : (segment[2] < '9' ? segment + (char)(segment[2] + 1) : (char)(segment[0] - 1) + segment);
                if (paddedCheck.Length == 4 && SafeIsMatch(rule.CompiledRegex, paddedCheck))
                {
                    spanScale = segment.Length / refLen;
                }
            }

            // Nếu khớp TAIL_BLOCK trên cụm dài >= 3 (như đuôi lẻ xx68/xx79), số chữ số thực khớp trọn chỉ tính 2 số cuối
            int effectiveDigits = (rule.MatchScope == SimCategoryMatchScope.TAIL_BLOCK && segment.Length >= 3 && rule.Multiplier < 1.7f)
                ? 2
                : Math.Min(postPrefixDigitsInBlock, segment.Length);

            float weight = posWeight * spanScale;
            var candidate = new BlockCandidateMatch
            {
                Rule = rule,
                Weight = weight,
                MatchedPostPrefixDigits = effectiveDigits,
                MatchedSegment = segment
            };

            if (best == null ||
                candidate.Contribution > best.Contribution ||
                (Math.Abs(candidate.Contribution - best.Contribution) < 1e-6 && rule.Multiplier > best.Rule.Multiplier))
            {
                best = candidate;
            }
        }

        return best;
    }

    private List<SimCategoryFeature> MergeDisjointBlockMatches(
        List<BlockCandidateMatch> matches,
        out double totalComboScore,
        out string dominantSegment)
    {
        totalComboScore = 0.0;
        dominantSegment = string.Empty;
        if (matches.Count == 0)
        {
            return new List<SimCategoryFeature>();
        }

        var dominant = matches.OrderByDescending(m => m.Contribution).First();
        dominantSegment = dominant.MatchedSegment;

        var merged = new List<SimCategoryFeature>();
        foreach (var group in matches.GroupBy(m => m.Rule.CategoryCode))
        {
            var ordered = group.OrderByDescending(x => x.Weight).ToList();
            var primary = ordered[0];
            float combinedWeight = primary.Weight;
            for (int i = 1; i < ordered.Count; i++)
            {
                combinedWeight += _options.DuplicateCategoryDecay * ordered[i].Weight;
            }

            combinedWeight = (float)Math.Round(combinedWeight, 3);
            merged.Add(new SimCategoryFeature
            {
                CategoryCode = primary.Rule.CategoryCode,
                CategoryName = primary.Rule.CategoryName,
                Multiplier = primary.Rule.Multiplier,
                ScoreContribution = combinedWeight,
                Description = primary.Rule.Description
            });

            if (primary.Rule.Multiplier > 1.0f)
            {
                totalComboScore += (primary.Rule.Multiplier - 1.0) * combinedWeight;
            }
        }

        return merged.OrderByDescending(c => (c.Multiplier - 1.0f) * c.ScoreContribution).ToList();
    }

    private float EvaluateDigitQualityFactor(string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return 1.0f;
        }

        int len = segment.Length;
        int count89 = segment.Count(c => c == '8' || c == '9');
        int count689 = segment.Count(c => c == '6' || c == '8' || c == '9');
        int count47 = segment.Count(c => c == '4' || c == '7');

        if (count89 == len || (count689 == len && count89 * 2 >= len && len >= 3))
        {
            return _options.SuperAuspiciousDigitFactor;
        }

        if (count689 == len)
        {
            return _options.AuspiciousSixDigitFactor;
        }

        // Các bộ Quý/Tam hoa toàn chữ số 4 hoặc 7 (loại trừ Thần Tài 79/39, Ông Địa 78/38)
        if (len >= 3 && count47 * 4 >= len * 3 && !segment.EndsWith("79", StringComparison.Ordinal) && !segment.EndsWith("78", StringComparison.Ordinal))
        {
            return _options.InauspiciousDigitFactor;
        }

        return 1.0f;
    }

    private IReadOnlyList<CompiledCategoryRule> LoadCompiledCategoryRules()
    {
        long currentVersion = SimCategoryPatternHelper.CatalogCacheVersion;
        if (Interlocked.Exchange(ref _lastObservedCatalogVersion, currentVersion) != currentVersion)
        {
            _compiledRegexCache.Clear();
        }

        List<SimCategory>? dbCategories = null;
        try
        {
            dbCategories = _context.SimCategories
                .AsNoTracking()
                .Where(c => c.IsActive && !c.IsDeleted)
                .ToList();
        }
        catch
        {
            // Fallback cho môi trường unit test offline không kết nối DB
        }

        // Nếu DB chưa seed SimCategories hoặc các bản ghi cũ chưa cập nhật PatternRegex, bổ sung từ SimCatalogDefaults
        var defaultMap = SimCatalogDefaults.BuildDefaultSimCategories()
            .ToDictionary(c => c.CategoryCode, StringComparer.OrdinalIgnoreCase);

        var sourceCategories = (dbCategories != null && dbCategories.Count > 0)
            ? dbCategories
            : defaultMap.Values.ToList();

        int timeoutMs = _options.RegexMatchTimeoutMs > 0 ? _options.RegexMatchTimeoutMs : 50;
        var rules = new List<CompiledCategoryRule>(sourceCategories.Count);

        foreach (var cat in sourceCategories)
        {
            string? effectivePattern = cat.PatternRegex;
            SimCategoryMatchScope effectiveScope = cat.MatchScope;

            if (string.IsNullOrWhiteSpace(effectivePattern) &&
                cat.MatchScope != SimCategoryMatchScope.FALLBACK_DEFAULT &&
                defaultMap.TryGetValue(cat.CategoryCode, out var defCat) &&
                !string.IsNullOrWhiteSpace(defCat.PatternRegex))
            {
                effectivePattern = defCat.PatternRegex;
                effectiveScope = defCat.MatchScope;
            }

            Regex? compiled = null;
            if (!string.IsNullOrWhiteSpace(effectivePattern))
            {
                string cacheKey = $"{timeoutMs}:{effectivePattern.Trim()}";
                try
                {
                    compiled = _compiledRegexCache.GetOrAdd(
                        cacheKey,
                        _ => new Regex(
                            effectivePattern.Trim(),
                            RegexOptions.Compiled | RegexOptions.CultureInvariant,
                            TimeSpan.FromMilliseconds(timeoutMs)));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[SIM-VALUATION] Bỏ qua PatternRegex lỗi của danh mục '{Code}': {Pattern}", cat.CategoryCode, effectivePattern);
                }
            }

            rules.Add(new CompiledCategoryRule(
                cat.CategoryCode,
                cat.CategoryName,
                cat.Description,
                cat.ValuationMultiplier,
                effectiveScope,
                compiled));
        }

        return rules;
    }

    private IReadOnlyList<CadenceTemplate> LoadCadenceTemplates()
    {
        try
        {
            var dbRhythms = _context.FormatRhythms
                .AsNoTracking()
                .Where(r => r.IsActive && !r.IsDeleted)
                .ToList();

            if (dbRhythms != null && dbRhythms.Count > 0)
            {
                var templates = BuildTemplatesFromEntities(dbRhythms);
                if (templates.Count > 0)
                {
                    return templates;
                }
            }
        }
        catch
        {
            // Dự phòng khi chưa kết nối được DB
        }

        return BuildTemplatesFromEntities(SimCatalogDefaults.BuildDefaultFormatRhythms());
    }

    private static List<CadenceTemplate> BuildTemplatesFromEntities(IEnumerable<FormatRhythm> rhythms)
    {
        var list = new List<CadenceTemplate>();
        var seenValues = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in rhythms)
        {
            if (string.Equals(r.Value, "NORMAL", StringComparison.OrdinalIgnoreCase))
            {
                continue; // NORMAL trùng cấu trúc ngắt [3, 3, 4] với nhịp chuẩn 3.3.4
            }

            var partitions = ParsePartitionString(r.Value);
            if (partitions != null && partitions.Length > 0 && seenValues.Add(r.Value))
            {
                var code = string.IsNullOrWhiteSpace(r.Value) ? "3_3_4" : r.Value.Replace(".", "_");
                list.Add(new CadenceTemplate(r.Value, code, r.FormatRhythmName, partitions, r.BasePriceFactor));
            }
        }

        if (!seenValues.Contains("3.3.4"))
        {
            list.Add(new CadenceTemplate("3.3.4", "3_3_4", "Nhịp chuẩn viễn thông", new[] { 3, 3, 4 }, 1.00f));
        }

        return list;
    }

    private (string Prefix, string CarrierName, float Score, bool FromDb) ResolvePrefixAndCarrier(string clean)
    {
        try
        {
            var candidates = new List<string>();
            if (clean.Length >= 4) candidates.Add(clean.Substring(0, 4));
            if (clean.Length >= 3) candidates.Add(clean.Substring(0, 3));

            var dbPrefixes = _context.PhonePrefixes
                .AsNoTracking()
                .Include(p => p.SimCarrier)
                .Where(p => p.IsActive && !p.IsDeleted && candidates.Contains(p.PrefixValue))
                .ToList();

            var matched = dbPrefixes
                .OrderByDescending(p => p.PrefixValue.Length)
                .FirstOrDefault();

            if (matched != null)
            {
                return (
                    matched.PrefixValue,
                    matched.SimCarrier?.CarrierName ?? DetectCarrierFallback(clean),
                    matched.PrefixReputationScore,
                    true);
            }
        }
        catch
        {
            // Fallback khi chạy không có DB
        }

        string p3 = clean.Substring(0, 3);
        return (p3, DetectCarrierFallback(clean), CalculatePrefixScoreFallback(p3), false);
    }

    private static bool SafeIsMatch(Regex regex, string input)
    {
        try
        {
            return regex.IsMatch(input);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static int[]? ParsePartitionString(string? rhythmValue)
    {
        if (string.IsNullOrWhiteSpace(rhythmValue) || rhythmValue.Equals("NORMAL", StringComparison.OrdinalIgnoreCase))
        {
            return new[] { 3, 3, 4 };
        }

        var parts = rhythmValue.Split(new[] { '.', '-', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        var partitions = new List<int>(parts.Length);
        int total = 0;
        foreach (var part in parts)
        {
            if (int.TryParse(part, out int val) && val > 0)
            {
                partitions.Add(val);
                total += val;
            }
            else
            {
                return null;
            }
        }

        return total == 10 ? partitions.ToArray() : null;
    }

    private static string[] SplitIntoBlocks(string clean, int[] partitions)
    {
        var blocks = new List<string>(partitions.Length + 1);
        int offset = 0;
        foreach (int len in partitions)
        {
            if (offset + len <= clean.Length)
            {
                blocks.Add(clean.Substring(offset, len));
                offset += len;
            }
        }
        if (offset < clean.Length)
        {
            blocks.Add(clean.Substring(offset));
        }
        return blocks.ToArray();
    }

    private static void ExtractFengShuiModifiers(string clean, SimExtractedFeatures result)
    {
        if (clean.EndsWith("49", StringComparison.Ordinal) ||
            clean.EndsWith("53", StringComparison.Ordinal) ||
            clean.Contains("4953", StringComparison.Ordinal) ||
            clean.Contains("5349", StringComparison.Ordinal))
        {
            result.HasAvoidNumbers = true;
            result.FengShuiNotes = "Đuôi dính số hạn 49/53 theo quan niệm dân gian, cần chiết khấu giá.";
        }

        if (clean.EndsWith("8", StringComparison.Ordinal) ||
            clean.EndsWith("9", StringComparison.Ordinal) ||
            clean.EndsWith("68", StringComparison.Ordinal) ||
            clean.EndsWith("86", StringComparison.Ordinal) ||
            clean.EndsWith("79", StringComparison.Ordinal) ||
            clean.EndsWith("39", StringComparison.Ordinal))
        {
            result.HasLuckyEnd = true;
            if (string.IsNullOrEmpty(result.FengShuiNotes))
            {
                result.FengShuiNotes = "Đuôi kết thúc bằng số vượng khí tài lộc (8 - Phát, 9 - Cửu đỉnh, 68/86 - Lộc phát, 39/79 - Thần tài).";
            }
        }
    }

    private static float CalculatePrefixScoreFallback(string prefix)
    {
        return prefix switch
        {
            "098" or "090" => 1.50f,
            "097" or "091" or "093" => 1.45f,
            "096" or "094" => 1.40f,
            "088" => 1.30f,
            "086" or "089" => 1.25f,
            "079" => 1.20f,
            "070" or "076" or "077" or "078" or "099" => 1.15f,
            "032" or "033" or "034" or "035" or "036" or "037" or "038" or "039" => 1.10f,
            "081" or "082" or "083" or "084" or "085" => 1.10f,
            "092" => 1.00f,
            "052" or "054" or "055" or "056" or "058" or "059" or "087" => 0.95f,
            _ => 1.00f
        };
    }

    private static string DetectCarrierFallback(string clean)
    {
        if (clean.Length < 3) return "Viễn thông Việt Nam";
        var p = clean.Substring(0, 3);
        if (p is "096" or "097" or "098" or "086" || p.StartsWith("03", StringComparison.Ordinal)) return "Viettel Telecom";
        if (p is "090" or "093" or "089" || p.StartsWith("07", StringComparison.Ordinal)) return "MobiFone";
        if (p is "091" or "094" or "088" || (p.StartsWith("08", StringComparison.Ordinal) && p != "086" && p != "089" && p != "087")) return "VinaPhone";
        if (p is "092" or "052" or "054" or "056" or "058") return "Vietnamobile";
        if (p is "099" or "059") return "Gmobile";
        if (p is "087") return "Indochina Telecom (ITelecom)";
        if (p is "055") return "Wintel (Reddi)";
        return "Viễn thông Việt Nam";
    }
}
