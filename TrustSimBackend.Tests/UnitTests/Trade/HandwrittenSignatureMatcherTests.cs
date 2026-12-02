using FluentAssertions;
using TrustSimBackend.Application.Common.Interfaces;
using TrustSimBackend.Infrastructure.Services;
using Xunit;

namespace TrustSimBackend.Tests.UnitTests.Trade;

public class HandwrittenSignatureMatcherTests
{
    private readonly HandwrittenSignatureMatcher _matcher = new();

    private static List<List<SignaturePointDto>> CreateSampleSignature() =>
    [
        [
            new(10, 50), new(30, 20), new(60, 20), new(80, 50), new(100, 30)
        ],
        [
            new(20, 70), new(60, 70), new(110, 68)
        ]
    ];

    [Fact]
    public void DTW_01_ShouldMatch_WhenSignatureIsTranslatedAndScaled()
    {
        var baseline = CreateSampleSignature();
        var serialized = _matcher.SerializeStrokes(baseline);

        // Dịch chuyển + phóng to 1.5x
        var candidate = baseline
            .Select(stroke => (IReadOnlyList<SignaturePointDto>)stroke
                .Select(p => new SignaturePointDto(p.X * 1.5 + 40, p.Y * 1.5 + 25))
                .ToList())
            .ToList();

        var result = _matcher.Match(serialized, candidate);

        result.IsMatched.Should().BeTrue();
        result.SimilarityScore.Should().BeGreaterThanOrEqualTo(70.0);
    }

    [Fact]
    public void DTW_02_ShouldReject_WhenSignatureShapeIsCompletelyDifferent()
    {
        var baseline = CreateSampleSignature();
        var serialized = _matcher.SerializeStrokes(baseline);

        // Chữ ký khác hoàn toàn (1 nét thẳng đi xuống)
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> candidate =
        [
            new List<SignaturePointDto> { new(0, 0), new(0, 100), new(100, 100) }
        ];

        var result = _matcher.Match(serialized, candidate);

        result.IsMatched.Should().BeFalse();
        result.SimilarityScore.Should().BeLessThan(70.0);
    }

    [Fact]
    public void DTW_03_ShouldReject_WhenStrokeCountDifferenceExceedsLimit()
    {
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> baseline =
        [
            new List<SignaturePointDto> { new(0, 0), new(10, 10) },
            new List<SignaturePointDto> { new(20, 0), new(30, 10) },
            new List<SignaturePointDto> { new(40, 0), new(50, 10) },
            new List<SignaturePointDto> { new(60, 0), new(70, 10) },
            new List<SignaturePointDto> { new(80, 0), new(90, 10) }
        ];
        var serialized = _matcher.SerializeStrokes(baseline);

        IReadOnlyList<IReadOnlyList<SignaturePointDto>> candidate =
        [
            new List<SignaturePointDto> { new(0, 0), new(10, 10) }
        ];

        var result = _matcher.Match(serialized, candidate);

        result.IsMatched.Should().BeFalse();
    }

    [Fact]
    public void DTW_04_ShouldRejectGracefully_WhenCandidateIsEmptyOrContainsNaN()
    {
        var serialized = _matcher.SerializeStrokes(CreateSampleSignature());

        var emptyResult = _matcher.Match(serialized, Array.Empty<IReadOnlyList<SignaturePointDto>>());
        emptyResult.IsMatched.Should().BeFalse();

        IReadOnlyList<IReadOnlyList<SignaturePointDto>> nanStrokes =
        [
            new List<SignaturePointDto> { new(double.NaN, 10), new(20, 20) }
        ];
        var nanResult = _matcher.Match(serialized, nanStrokes);
        nanResult.IsMatched.Should().BeFalse();
    }

    [Fact]
    public void DTW_05_ShouldReject_WhenShapeMatchesButDrawnTooSlowly()
    {
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> baseline =
        [
            new List<SignaturePointDto>
            {
                new(10, 50, 0), new(30, 20, 40), new(60, 20, 80), new(80, 50, 120), new(100, 30, 160)
            }
        ];
        var serialized = _matcher.SerializeStrokes(baseline);

        // Người khác nhìn mẫu vẽ lại chậm hơn 3.5 lần (560ms thay vì 160ms)
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> slowCopy =
        [
            new List<SignaturePointDto>
            {
                new(10, 50, 0), new(30, 20, 140), new(60, 20, 280), new(80, 50, 420), new(100, 30, 560)
            }
        ];

        var result = _matcher.Match(serialized, slowCopy);
        result.IsMatched.Should().BeFalse();
    }

    [Fact]
    public void DTW_06_ShouldReject_WhenVelocityRhythmDiffersSignificantly()
    {
        // Chủ nhân: đoạn đầu rất nhanh, đoạn cuối chậm dần
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> baseline =
        [
            new List<SignaturePointDto>
            {
                new(0, 0, 0), new(40, 20, 10), new(80, 0, 20), new(90, 10, 140), new(100, 20, 300)
            }
        ];
        var serialized = _matcher.SerializeStrokes(baseline);

        // Người bắt chước: cùng tổng thời gian 300ms nhưng đoạn đầu chậm, đoạn cuối nhanh ngược lại
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> wrongRhythm =
        [
            new List<SignaturePointDto>
            {
                new(0, 0, 0), new(40, 20, 140), new(80, 0, 270), new(90, 10, 285), new(100, 20, 300)
            }
        ];

        var result = _matcher.Match(serialized, wrongRhythm);
        result.IsMatched.Should().BeFalse();
    }

    [Fact]
    public void DTW_07_ShouldMatch_WhenShapeDurationAndVelocityRhythmAlign()
    {
        IReadOnlyList<IReadOnlyList<SignaturePointDto>> baseline =
        [
            new List<SignaturePointDto>
            {
                new(10, 50, 0), new(30, 20, 40), new(60, 20, 80), new(80, 50, 120), new(100, 30, 160)
            }
        ];
        var serialized = _matcher.SerializeStrokes(baseline);

        IReadOnlyList<IReadOnlyList<SignaturePointDto>> naturalCandidate =
        [
            new List<SignaturePointDto>
            {
                new(15, 55, 0), new(36, 24, 42), new(65, 25, 85), new(86, 54, 126), new(105, 34, 168)
            }
        ];

        var result = _matcher.Match(serialized, naturalCandidate);
        result.IsMatched.Should().BeTrue();
        result.SimilarityScore.Should().BeGreaterThanOrEqualTo(70.0);
    }
}
