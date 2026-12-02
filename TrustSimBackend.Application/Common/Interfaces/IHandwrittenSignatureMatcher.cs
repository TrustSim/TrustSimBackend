namespace TrustSimBackend.Application.Common.Interfaces;

public sealed record SignaturePointDto(double X, double Y, double T = 0);

public sealed record HandwrittenMatchResult(bool IsMatched, double SimilarityScore, string Reason);

/// <summary>
/// Bộ đối chiếu chữ ký vẽ tay dựa trên chuẩn hóa nét vẽ và thuật toán Dynamic Time Warping (DTW).
/// </summary>
public interface IHandwrittenSignatureMatcher
{
    HandwrittenMatchResult Match(
        string? baselineStrokesJson,
        IReadOnlyList<IReadOnlyList<SignaturePointDto>>? candidateStrokes,
        double thresholdPercent = 70.0);

    string SerializeStrokes(IReadOnlyList<IReadOnlyList<SignaturePointDto>> strokes);
}
