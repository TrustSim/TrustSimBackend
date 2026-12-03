using TrustSimBackend.Application.Common.Models;

namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Dịch vụ khảo sát và tham chiếu giá giao dịch/niêm yết SIM thực tế bên ngoài Internet (Tầng 3B).
/// </summary>
public interface IExternalSimMarketSearchService
{
    Task<ExternalMarketReferenceResult> SearchMarketPricesAsync(
        SimExtractedFeatures features,
        SimMathValuationResult mathResult,
        CancellationToken cancellationToken = default);

    Task<WebSearchResponseDto> SearchWebAsync(
        string query,
        int maxResults = 5,
        CancellationToken cancellationToken = default);
}
