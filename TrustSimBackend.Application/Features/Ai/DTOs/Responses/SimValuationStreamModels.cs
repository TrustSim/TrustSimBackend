using System.Text.Json.Serialization;

namespace TrustSimBackend.Application.Features.Ai.DTOs.Responses;

/// <summary>
/// Sự kiện tiến trình định giá SIM truyền qua Server-Sent Events (SSE).
/// </summary>
public class SimValuationProgressEvent
{
    [JsonPropertyName("eventType")]
    public string EventType { get; set; } = "stage"; // job, stage, completed, error

    [JsonPropertyName("jobId")]
    public Guid JobId { get; set; }

    [JsonPropertyName("stage")]
    public string Stage { get; set; } = "QUEUED"; // QUEUED, EXTRACT, MATH, KNOWLEDGE_AND_MARKET, AI_SYNTHESIS, COMPLETED, FAILED

    [JsonPropertyName("step")]
    public int Step { get; set; }

    [JsonPropertyName("totalSteps")]
    public int TotalSteps { get; set; } = 5;

    [JsonPropertyName("message")]
    public string Message { get; set; } = string.Empty;

    [JsonPropertyName("timestampUtc")]
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;

    [JsonPropertyName("partialData")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? PartialData { get; set; }

    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SimValuationResponseDto? Result { get; set; }

    [JsonPropertyName("errorMessage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Trạng thái và kết quả lưu trữ của tác vụ định giá SIM chạy nền (tra cứu lại sau khi nhận thông báo).
/// </summary>
public class SimValuationJobStatusDto
{
    public Guid JobId { get; set; }
    public Guid? SimNumberId { get; set; }
    public string? PhoneNumber { get; set; }
    public string Status { get; set; } = "PROCESSING"; // PROCESSING, COMPLETED, FAILED
    public int CurrentStep { get; set; }
    public int TotalSteps { get; set; } = 5;
    public string CurrentStage { get; set; } = "QUEUED";
    public string StatusMessage { get; set; } = "Đang khởi tạo tác vụ định giá...";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAtUtc { get; set; }
    public SimValuationResponseDto? Result { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Phản hồi khi khởi tạo tác vụ định giá SIM chạy nền (202 Accepted).
/// </summary>
public class StartAsyncValuationResponseDto
{
    public Guid JobId { get; set; }
    public string Status { get; set; } = "PROCESSING";
    public string StreamUrl { get; set; } = string.Empty;
    public string ResultUrl { get; set; } = string.Empty;
}
