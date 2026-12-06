using TrustSimBackend.Application.Common.Interfaces;

namespace TrustSimBackend.ApiTests;

public sealed class TestVision : IAwsRekognitionService, IGoogleVisionService
{
    public bool Fail { get; set; }
    public Task<OcrExtractionResult> ExtractDocumentTextAsync(byte[] imageBytes, CancellationToken cancellationToken = default) => Task.FromResult(new OcrExtractionResult { IsSuccess = !Fail, IdentityNumber = "123456789012", FullName = "NGUYEN VAN TEST", DateOfBirth = new DateTime(1990, 1, 1, 0, 0, 0, DateTimeKind.Utc), Address = "Synthetic residence", OverallConfidence = 99, RawJson = "{\"source\":\"isolated-ocr-adapter\"}" });
    public Task<FaceDetectionResult> ValidateSelfieFaceAsync(byte[] imageBytes, CancellationToken cancellationToken = default) => Task.FromResult(new FaceDetectionResult { IsValid = !Fail, FaceCount = 1, Brightness = 95, Sharpness = 95, EyesOpen = true });
    public Task<FaceMatchResult> CompareFacesAsync(byte[] sourceImageBytes, byte[] targetImageBytes, float similarityThreshold = 70, CancellationToken cancellationToken = default) => Task.FromResult(new FaceMatchResult { IsMatched = !Fail, SimilarityScore = Fail ? 0 : 99, ConfidenceScore = 99 });
    public Task<GoogleVisionOcrResult> DetectAllTextAsync(byte[] imageBytes, CancellationToken cancellationToken = default) => Task.FromResult(new GoogleVisionOcrResult { IsSuccess = !Fail, FullText = "Synthetic OCR text", RawJson = "{}", ErrorMessage = Fail ? "Injected OCR refusal" : null });
    public Task<GoogleVisionOcrResult> DetectAllTextFromStreamAsync(Stream imageStream, CancellationToken cancellationToken = default) => DetectAllTextAsync([], cancellationToken);
}
