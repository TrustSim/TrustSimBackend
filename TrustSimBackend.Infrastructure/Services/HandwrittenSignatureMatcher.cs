using System.Text.Json;
using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.Infrastructure.Services;

/// <summary>
/// Đối chiếu chữ ký vẽ tay dựa trên chuẩn hóa hộp bao [0..1, 0..1], resample đồng đều và Dynamic Time Warping (DTW).
/// </summary>
public sealed class HandwrittenSignatureMatcher : IHandwrittenSignatureMatcher
{
    private const int ResamplePointCount = 32;
    private const int MaxStrokeCountDiff = 2;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private const double MinSpatialScore = 70.0;
    private const double MinVelocityScore = 60.0;
    private const double MinDurationRatio = 0.45;

    public string SerializeStrokes(IReadOnlyList<IReadOnlyList<SignaturePointDto>> strokes)
    {
        var normalized = NormalizeStrokes(strokes);
        return JsonSerializer.Serialize(normalized, JsonOptions);
    }

    public HandwrittenMatchResult Match(
        string? baselineStrokesJson,
        IReadOnlyList<IReadOnlyList<SignaturePointDto>>? candidateStrokes,
        double thresholdPercent = 70.0)
    {
        if (string.IsNullOrWhiteSpace(baselineStrokesJson))
        {
            return new HandwrittenMatchResult(false, 0, "Tài khoản chưa có dữ liệu nét vẽ chữ ký mẫu ban đầu.");
        }

        if (candidateStrokes == null || candidateStrokes.Count == 0)
        {
            return new HandwrittenMatchResult(false, 0, "Dữ liệu chữ ký vẽ tay mới bị rỗng.");
        }

        List<List<SignaturePointDto>>? baselineRaw;
        try
        {
            baselineRaw = JsonSerializer.Deserialize<List<List<SignaturePointDto>>>(baselineStrokesJson, JsonOptions);
        }
        catch
        {
            return new HandwrittenMatchResult(false, 0, "Dữ liệu chữ ký mẫu ban đầu không hợp lệ.");
        }

        if (baselineRaw == null || baselineRaw.Count == 0)
        {
            return new HandwrittenMatchResult(false, 0, "Dữ liệu chữ ký mẫu ban đầu bị rỗng.");
        }

        if (!AreValidStrokes(candidateStrokes))
        {
            return new HandwrittenMatchResult(false, 0, "Dữ liệu tọa độ chữ ký vẽ tay không hợp lệ.");
        }

        var baseNorm = NormalizeStrokes(baselineRaw);
        var candNorm = NormalizeStrokes(candidateStrokes);

        if (baseNorm.Count == 0 || candNorm.Count == 0)
        {
            return new HandwrittenMatchResult(false, 0, "Chữ ký cần có ít nhất một nét vẽ hợp lệ.");
        }

        if (Math.Abs(baseNorm.Count - candNorm.Count) > MaxStrokeCountDiff)
        {
            return new HandwrittenMatchResult(
                false,
                0,
                $"Số lượng nét vẽ chênh lệch quá lớn (mẫu: {baseNorm.Count} nét, chữ ký mới: {candNorm.Count} nét).");
        }

        var baseResampled = baseNorm.Select(s => ResampleStroke(s, ResamplePointCount)).ToList();
        var candResampled = candNorm.Select(s => ResampleStroke(s, ResamplePointCount)).ToList();

        // 1. Lớp không gian: Spatial DTW
        var pairCount = Math.Min(baseResampled.Count, candResampled.Count);
        double totalSpatialDist = 0;
        for (var i = 0; i < pairCount; i++)
        {
            totalSpatialDist += ComputeDtwDistance(baseResampled[i], candResampled[i]);
        }

        var strokeDiffPenalty = Math.Abs(baseResampled.Count - candResampled.Count) * 0.08;
        var avgPointDistance = (totalSpatialDist / pairCount) + strokeDiffPenalty;
        var spatialScore = Math.Clamp((1.0 - (avgPointDistance / 0.45)) * 100.0, 0.0, 100.0);

        if (spatialScore < MinSpatialScore)
        {
            return new HandwrittenMatchResult(
                false,
                Math.Round(spatialScore, 2),
                $"Hình dáng chữ ký vẽ tay chưa khớp với mẫu ({spatialScore:F1}% < {MinSpatialScore:F0}%). Vui lòng vẽ lại đúng chữ ký ban đầu.");
        }

        // 2. Lớp hành vi: Tốc độ & Nhịp điệu ký (nếu cả mẫu và chữ ký mới có dữ liệu thời gian t > 0)
        var hasBaseTiming = HasTimingData(baselineRaw);
        var hasCandTiming = HasTimingData(candidateStrokes);

        if (hasBaseTiming && hasCandTiming)
        {
            var baseDurationMs = ComputeActiveDrawDurationMs(baselineRaw);
            var candDurationMs = ComputeActiveDrawDurationMs(candidateStrokes);

            if (baseDurationMs > 20 && candDurationMs > 20)
            {
                var durationRatio = Math.Min(baseDurationMs, candDurationMs) / Math.Max(baseDurationMs, candDurationMs);
                var durationScore = durationRatio * 100.0;

                if (durationRatio < MinDurationRatio)
                {
                    return new HandwrittenMatchResult(
                        false,
                        Math.Round(spatialScore * 0.5, 2),
                        $"Tốc độ ký không khớp với thói quen chữ ký mẫu (tỷ lệ thời gian {durationRatio:P0} < {MinDurationRatio:P0}). Vui lòng ký theo đúng nhịp tự nhiên của bạn.");
                }

                // Lớp 3: Biểu đồ vận tốc tức thời (Velocity Profile DTW)
                var baseVelProfiles = baseResampled.Select(ComputeNormalizedVelocityProfile).ToList();
                var candVelProfiles = candResampled.Select(ComputeNormalizedVelocityProfile).ToList();

                double totalVelDist = 0;
                for (var i = 0; i < pairCount; i++)
                {
                    var dtwVel = Compute1DDtwDistance(baseVelProfiles[i], candVelProfiles[i]);
                    var alignedVel = ComputeAlignedL1Distance(baseVelProfiles[i], candVelProfiles[i]);
                    totalVelDist += 0.4 * dtwVel + 0.6 * alignedVel;
                }

                var avgVelDist = totalVelDist / pairCount;
                var velocityScore = Math.Clamp((1.0 - (avgVelDist / 0.75)) * 100.0, 0.0, 100.0);

                if (velocityScore < MinVelocityScore)
                {
                    return new HandwrittenMatchResult(
                        false,
                        Math.Round(velocityScore, 2),
                        $"Nhịp điệu nhanh/chậm khi ký chưa khớp với chữ ký mẫu ({velocityScore:F1}% < {MinVelocityScore:F0}%). Vui lòng ký tự nhiên theo đúng thói quen.");
                }

                var combinedScore = Math.Round(0.45 * spatialScore + 0.35 * velocityScore + 0.20 * durationScore, 2);
                var isMatched = combinedScore >= thresholdPercent;
                var msg = isMatched
                    ? $"Chữ ký & nhịp điệu ký khớp với mẫu ({combinedScore:F1}% >= {thresholdPercent:F0}%)."
                    : $"Tổng điểm chữ ký & tốc độ chưa đạt ngưỡng ({combinedScore:F1}% < {thresholdPercent:F0}%).";

                return new HandwrittenMatchResult(isMatched, combinedScore, msg);
            }
        }

        var fallbackScore = Math.Round(spatialScore, 2);
        var fallbackMatched = fallbackScore >= thresholdPercent;
        return new HandwrittenMatchResult(
            fallbackMatched,
            fallbackScore,
            fallbackMatched
                ? $"Chữ ký vẽ tay khớp với mẫu ({fallbackScore:F1}% >= {thresholdPercent:F0}%)."
                : $"Chữ ký vẽ tay chưa khớp với mẫu ({fallbackScore:F1}% < {thresholdPercent:F0}%).");
    }

    private static bool AreValidStrokes(IReadOnlyList<IReadOnlyList<SignaturePointDto>> strokes)
    {
        var hasValidPoint = false;
        foreach (var stroke in strokes)
        {
            foreach (var pt in stroke)
            {
                if (double.IsNaN(pt.X) || double.IsInfinity(pt.X) || double.IsNaN(pt.Y) || double.IsInfinity(pt.Y))
                {
                    return false;
                }
                hasValidPoint = true;
            }
        }
        return hasValidPoint;
    }

    private static List<List<SignaturePointDto>> NormalizeStrokes(IReadOnlyList<IReadOnlyList<SignaturePointDto>> strokes)
    {
        var nonEmpty = strokes.Where(s => s.Count > 0).ToList();
        if (nonEmpty.Count == 0)
        {
            return new List<List<SignaturePointDto>>();
        }

        var minX = nonEmpty.SelectMany(s => s).Min(p => p.X);
        var maxX = nonEmpty.SelectMany(s => s).Max(p => p.X);
        var minY = nonEmpty.SelectMany(s => s).Min(p => p.Y);
        var maxY = nonEmpty.SelectMany(s => s).Max(p => p.Y);

        var span = Math.Max(maxX - minX, maxY - minY);
        if (span < 1e-6)
        {
            span = 1.0;
        }

        return nonEmpty
            .Select(stroke => stroke.Select(p => new SignaturePointDto(
                (p.X - minX) / span,
                (p.Y - minY) / span,
                p.T)).ToList())
            .ToList();
    }

    private static List<SignaturePointDto> ResampleStroke(IReadOnlyList<SignaturePointDto> stroke, int targetCount)
    {
        if (stroke.Count == 1)
        {
            return Enumerable.Repeat(stroke[0], targetCount).ToList();
        }

        var totalLength = 0.0;
        for (var i = 1; i < stroke.Count; i++)
        {
            totalLength += Distance(stroke[i - 1], stroke[i]);
        }

        if (totalLength < 1e-6)
        {
            return Enumerable.Repeat(stroke[0], targetCount).ToList();
        }

        var step = totalLength / (targetCount - 1);
        var result = new List<SignaturePointDto>(targetCount) { stroke[0] };
        var accumulated = 0.0;
        var prev = stroke[0];

        for (var i = 1; i < stroke.Count; i++)
        {
            var curr = stroke[i];
            var segLen = Distance(prev, curr);

            while (accumulated + segLen >= step && result.Count < targetCount)
            {
                var ratio = (step - accumulated) / segLen;
                var nx = prev.X + ratio * (curr.X - prev.X);
                var ny = prev.Y + ratio * (curr.Y - prev.Y);
                var nt = prev.T + ratio * (curr.T - prev.T);
                var nextPt = new SignaturePointDto(nx, ny, nt);
                result.Add(nextPt);
                prev = nextPt;
                segLen = Distance(prev, curr);
                accumulated = 0.0;
            }

            accumulated += segLen;
            prev = curr;
        }

        while (result.Count < targetCount)
        {
            result.Add(stroke[^1]);
        }

        return result;
    }

    private static double ComputeDtwDistance(IReadOnlyList<SignaturePointDto> a, IReadOnlyList<SignaturePointDto> b)
    {
        var n = a.Count;
        var m = b.Count;
        var dp = new double[n + 1, m + 1];

        for (var i = 0; i <= n; i++)
            for (var j = 0; j <= m; j++)
                dp[i, j] = double.PositiveInfinity;

        dp[0, 0] = 0;

        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var cost = Distance(a[i - 1], b[j - 1]);
                dp[i, j] = cost + Math.Min(dp[i - 1, j], Math.Min(dp[i, j - 1], dp[i - 1, j - 1]));
            }
        }

        return dp[n, m] / (n + m);
    }

    private static double Distance(SignaturePointDto p1, SignaturePointDto p2)
    {
        var dx = p1.X - p2.X;
        var dy = p1.Y - p2.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static bool HasTimingData(IReadOnlyList<IReadOnlyList<SignaturePointDto>> strokes)
        => strokes.SelectMany(s => s).Any(p => p.T > 0);

    private static double ComputeActiveDrawDurationMs(IReadOnlyList<IReadOnlyList<SignaturePointDto>> strokes)
    {
        double total = 0;
        foreach (var s in strokes)
        {
            if (s.Count >= 2)
            {
                total += Math.Max(0, s[^1].T - s[0].T);
            }
        }
        return total;
    }

    private static double[] ComputeNormalizedVelocityProfile(IReadOnlyList<SignaturePointDto> stroke)
    {
        if (stroke.Count < 2)
        {
            return new[] { 1.0 };
        }

        var velocities = new double[stroke.Count - 1];
        for (var i = 1; i < stroke.Count; i++)
        {
            var dt = Math.Max(1.0, stroke[i].T - stroke[i - 1].T);
            velocities[i - 1] = Distance(stroke[i], stroke[i - 1]) / dt;
        }

        var mean = velocities.Average();
        if (mean < 1e-9)
        {
            return Enumerable.Repeat(1.0, velocities.Length).ToArray();
        }

        for (var i = 0; i < velocities.Length; i++)
        {
            velocities[i] /= mean;
        }

        return velocities;
    }

    private static double Compute1DDtwDistance(double[] a, double[] b)
    {
        var n = a.Length;
        var m = b.Length;
        var dp = new double[n + 1, m + 1];

        for (var i = 0; i <= n; i++)
            for (var j = 0; j <= m; j++)
                dp[i, j] = double.PositiveInfinity;

        dp[0, 0] = 0;
        for (var i = 1; i <= n; i++)
        {
            for (var j = 1; j <= m; j++)
            {
                var cost = Math.Abs(a[i - 1] - b[j - 1]);
                dp[i, j] = cost + Math.Min(dp[i - 1, j], Math.Min(dp[i, j - 1], dp[i - 1, j - 1]));
            }
        }

        return dp[n, m] / (n + m);
    }

    private static double ComputeAlignedL1Distance(double[] a, double[] b)
    {
        var len = Math.Min(a.Length, b.Length);
        if (len == 0) return 0;

        double sum = 0;
        for (var i = 0; i < len; i++)
        {
            sum += Math.Abs(a[i] - b[i]);
        }
        return sum / len;
    }
}
