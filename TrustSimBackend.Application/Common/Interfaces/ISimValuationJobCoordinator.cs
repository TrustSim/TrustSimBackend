using TrustSimBackend.Application.Features.Ai.DTOs.Responses;

namespace TrustSimBackend.Application.Common.Interfaces;

/// <summary>
/// Kênh tiếp nhận các sự kiện tiến trình từng giai đoạn từ <c>EvaluateSimPriceCommandHandler</c>.
/// </summary>
public interface ISimValuationProgressSink
{
    Task ReportAsync(SimValuationProgressEvent progressEvent, CancellationToken cancellationToken = default);
}

/// <summary>
/// Bộ điều phối tác vụ định giá SIM chạy nền kèm SSE streaming và thông báo hoàn tất.
/// Tách vòng đời xử lý khỏi HTTP request để tác vụ vẫn hoàn tất và gửi thông báo khi người dùng rời trang.
/// </summary>
public interface ISimValuationJobCoordinator
{
    Task<SimValuationJobStatusDto> StartJobAsync(
        Guid? simNumberId,
        string? phoneNumber,
        Guid? currentUserId,
        CancellationToken cancellationToken = default);

    Task EnsureJobAccessAsync(
        Guid jobId,
        Guid? callerUserId,
        bool isAdmin,
        CancellationToken cancellationToken = default);

    IAsyncEnumerable<SimValuationProgressEvent> StreamJobEventsAsync(
        Guid jobId,
        CancellationToken cancellationToken = default);

    Task<SimValuationJobStatusDto?> GetJobStatusAsync(
        Guid jobId,
        CancellationToken cancellationToken = default);
}
